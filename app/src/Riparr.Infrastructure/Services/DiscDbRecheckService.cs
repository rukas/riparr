using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Re-checks unidentified releases against TheDiscDB by their stored disc content hashes, so a disc
/// somebody contributes upstream after we ripped it still gets its catalogue names. On a hit the
/// DiscDB identity + per-title names are folded onto the release (<see cref="ScanMergeMode.DiscDbRecheck"/>:
/// catalogue naming is authoritative, rip outcomes/inclusion are preserved) and
/// <see cref="Release.ReidentifiedAt"/> is stamped so /contributions keeps showing it with an
/// "Identified — ready to promote" badge. Promotion stays manual. Throttled like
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
    // the library — nothing actionable), has at least one genuine catalogue hash (mkv: pseudo-hashes can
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
    // payload — the physical disc is long gone. Mirrors ScanService.ScanAsync minus the physical reads
    // (structure probe, MakeMKV scan, library probe) and the Review-grid extras (per-title tracks)
    // that the merger doesn't consume.
    private ScanResult ComposeScanResult(ReleaseDisc storedDisc, ReleaseResult release)
    {
        var discInfo = storedDisc.DiscInfo;
        var mapping = TitleMapper.GetDiscTitleMapping(
            discInfo, release, discIndex: 0, namingOptions: options.CurrentValue.Naming);
        var mappedByIndex = mapping.Titles.ToDictionary(t => t.Index);

        var identified = release.Source == ReleaseSource.DiscDb;
        var matchedDisc = release.Release?.Discs.FirstOrDefault(d => d.Index == mapping.MatchedDiscIndex);
        var releaseDiscs = release.Release?.Discs
            .Select(d => new ReleaseDiscSummary(d.Index, d.Name, d.Format))
            .ToList() ?? [];

        var titles = discInfo.Titles.Select(lt =>
        {
            mappedByIndex.TryGetValue(lt.Index, out var m);
            var isMapped = m?.DiscDbTitle is not null;
            return new ScanTitle(
                LocalIndex: lt.Index,
                Duration: lt.Duration,
                DisplaySize: lt.DisplaySize,
                Size: lt.Size,
                ResolvedName: m?.FileName,
                DiscDbName: m?.DiscDbTitle?.Item?.Title ?? m?.DiscDbTitle?.Description,
                ItemType: m?.DiscDbTitle?.ItemType,
                MatchTier: m?.MatchTier,
                IsMapped: isMapped,
                SuggestedKeep: isMapped,
                SourceFile: lt.SourceFile,
                Season: m?.DiscDbTitle?.Season ?? m?.DiscDbTitle?.Item?.Season,
                Episode: m?.DiscDbTitle?.Episode ?? m?.DiscDbTitle?.Item?.Episode,
                MovieFolder: m?.MovieFolder);
        }).ToList();

        var isBoxset = release.IsBoxset;

        return new ScanResult(
            DiscName: discInfo.Name,
            Source: release.Source,
            MediaTitle: isBoxset
                ? release.Release?.Boxset?.Title ?? release.Release?.Title
                : release.MediaItem?.Title,
            Year: isBoxset ? release.Release?.Year : release.MediaItem?.Year,
            ReleaseFullTitle: release.Release?.FullTitle,
            CoverUrl: release.ImageUrl,
            MatchedDiscIndex: mapping.MatchedDiscIndex,
            DiscCount: release.Release?.Discs.Count ?? 0,
            MediaFolder: mapping.MediaFolder,
            Titles: titles,
            Messages: [.. mapping.Warnings],
            DiscInfo: discInfo,
            RawMakeMkvOutput: storedDisc.RawLog,
            Upc: release.Release?.Upc,
            Asin: release.Release?.Asin,
            RegionCode: release.Release?.RegionCode,
            Locale: release.Release?.Locale,
            ReleaseTitle: release.Release?.Title ?? release.Release?.FullTitle,
            ReleaseSlug: release.Release?.Slug,
            DiscSlug: matchedDisc?.Slug,
            ReleaseDate: release.Release?.ReleaseDate,
            MediaType: release.MediaItem?.Type,
            TmdbId: isBoxset ? null : release.MediaItem?.Externalids?.Tmdb,
            Identified: identified,
            DiscFormat: matchedDisc?.Format,
            ReleaseDiscs: releaseDiscs,
            IsBoxset: isBoxset);
    }
}
