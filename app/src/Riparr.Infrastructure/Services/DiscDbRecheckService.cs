using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Re-checks unidentified releases against TheDiscDB by their stored disc content hashes, so a disc
/// somebody contributes upstream after we ripped it still gets its catalogue names. On a hit the
/// DiscDB identity + per-title names are folded onto the release (<see cref="ScanMergeMode.DiscDbRecheck"/>:
/// catalogue naming is authoritative, rip outcomes/inclusion are preserved) and
/// <see cref="Release.ReidentifiedAt"/> is stamped so /contributions keeps showing it with an
/// "Identified - ready to promote" badge. Promotion stays manual. Throttled like
/// <see cref="ContributionImportChecker"/> so page loads don't hammer the server; driven on an
/// interval by <see cref="DiscDbRecheckWorker"/> and opportunistically by the Contributions page.
/// </summary>
public sealed class DiscDbRecheckService(
    IReleaseStore store,
    IRipJobStore jobs,
    IDiscDbClient discDb,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<DiscDbRecheckService> logger)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastCheck = DateTimeOffset.MinValue;

    /// <summary>Raised after one or more releases were re-identified, so open pages / the nav badge refresh.</summary>
    public event Action? Changed;

    /// <summary>Re-query DiscDB for every unidentified, unpromoted release with a real content hash and
    /// fold in any hits. Returns true when anything changed. No-op inside the throttle window unless
    /// <paramref name="force"/>, and when re-checking is disabled in settings.</summary>
    public async Task<bool> RefreshAsync(bool force = false, CancellationToken ct = default)
    {
        if (!options.CurrentValue.DiscDb.RecheckEnabled) return false;

        await _gate.WaitAsync(ct);
        try
        {
            if (!force && DateTimeOffset.UtcNow - _lastCheck < MinInterval) return false;

            var candidates = (await store.GetAllAsync(ct)).Where(IsCandidate).ToList();
            if (candidates.Count == 0) return false;
            _lastCheck = DateTimeOffset.UtcNow;

            var changed = false;
            foreach (var release in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    changed |= await RecheckReleaseAsync(release, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Best-effort per release: a DiscDB hiccup on one lookup must not abort the batch.
                    logger.LogWarning(ex, "DiscDB re-check failed for release {Release}", release.DisplayName);
                }
            }

            if (changed) Changed?.Invoke();
            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Worth re-checking: never identified, not yet promoted (a promoted release is already laid out in
    // the library - nothing actionable), has at least one genuine catalogue hash (mkv: pseudo-hashes can
    // never be in DiscDB), and isn't mid-rip (identity churn under a running job). Releases the user
    // submitted upstream themselves are deliberately included: their own contribution being imported is
    // exactly when the hash lookup starts succeeding.
    private bool IsCandidate(Release r) =>
        !r.Identified
        && r.PromotedAt is null
        && r.Discs.Any(d => DiscContentHasher.IsRealHash(d.ContentHash))
        && !HasActiveRip(r.Id);

    private bool HasActiveRip(Guid releaseId) =>
        jobs.GetAll().Any(j => j.ReleaseId == releaseId
            && j.Status is RipJobStatus.Queued or RipJobStatus.Running);

    private async Task<bool> RecheckReleaseAsync(Release release, CancellationToken ct)
    {
        // One lookup per hashable disc; the first hit identifies the release, further hits name their discs.
        var hits = new List<(string ContentHash, ReleaseResult Result)>();
        foreach (var disc in release.Discs.Where(d => DiscContentHasher.IsRealHash(d.ContentHash)))
        {
            var result = await discDb.GetByContentHashAsync(disc.ContentHash, ct);
            if (result is not null) hits.Add((disc.ContentHash, result));
        }
        if (hits.Count == 0) return false;

        await store.UpdateAsync(release.Id, fresh =>
        {
            foreach (var (hash, result) in hits)
            {
                var disc = fresh.FindDisc(hash);
                if (disc is null) continue;
                ReleaseScanMerger.Merge(fresh, ComposeScanResult(disc, result), ScanMergeMode.DiscDbRecheck);
            }
            fresh.ReidentifiedAt = DateTimeOffset.UtcNow;
        }, ct);

        logger.LogInformation("Release {Release} was found in TheDiscDB and re-identified", release.DisplayName);
        return true;
    }

    // Rebuild the ScanResult the merger expects from the stored disc structure + the fresh DiscDB
    // payload - the physical disc is long gone, so there's no structure probe, MakeMKV scan or library
    // probe; the title mapping and release identity come from the same builder a live scan uses.
    private ScanResult ComposeScanResult(ReleaseDisc storedDisc, ReleaseResult release) =>
        ScanResultComposer.Compose(
            storedDisc.DiscInfo, release, storedDisc.RawLog, discIndex: 0, options.CurrentValue.Naming,
            preferredLanguages: options.CurrentValue.Tracks.PreferredAudioLanguages);
}
