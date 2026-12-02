using Riparr.Core.Abstractions;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Tracks whether submitted TheDiscDB contributions have been imported into the public catalogue.
/// Polls the authenticated <c>myContributions</c> query (one round-trip for all contributions) and
/// writes the latest review status onto each disc's <see cref="ReleaseDisc.ContributionStatus"/>.
/// IMPORTED is terminal, so discs already imported are never re-checked; everything else (PENDING,
/// APPROVED, REJECTED, …) is re-polled since a maintainer can still move it. Throttled so page loads
/// don't hammer the server; best-effort - a failed poll just leaves the last-known statuses in place.
/// </summary>
public sealed class ContributionImportChecker(IReleaseStore store, IDiscDbContributionClient client)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastCheck = DateTimeOffset.MinValue;

    /// <summary>Poll and persist contribution statuses. Returns true when any disc's status changed
    /// (the caller should reload its view). No-op inside the throttle window unless <paramref name="force"/>.</summary>
    public async Task<bool> RefreshAsync(bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && DateTimeOffset.UtcNow - _lastCheck < MinInterval) return false;

            var candidates = (await store.GetAllAsync(ct)).Where(r => r.Discs.Any(NeedsCheck)).ToList();
            if (candidates.Count == 0) return false;

            var result = await client.GetMyContributionStatusesAsync(ct);
            _lastCheck = DateTimeOffset.UtcNow;
            if (!result.Success || result.Statuses is null) return false;

            var changed = false;
            foreach (var release in candidates)
            {
                if (!release.Discs.Any(d => NeedsCheck(d) && HasNewStatus(d, result.Statuses))) continue;
                await store.UpdateAsync(release.Id, fresh =>
                {
                    foreach (var d in fresh.Discs.Where(NeedsCheck))
                        if (result.Statuses.TryGetValue(d.ContributionId!, out var status))
                            d.ContributionStatus = status;
                }, ct);
                changed = true;
            }
            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    // A disc is worth polling once it was submitted with a known contribution id and isn't imported yet.
    private static bool NeedsCheck(ReleaseDisc d) =>
        d.ContributeSubmitted && !string.IsNullOrEmpty(d.ContributionId) && !d.ContributionImported;

    private static bool HasNewStatus(ReleaseDisc d, IReadOnlyDictionary<string, string> statuses) =>
        statuses.TryGetValue(d.ContributionId!, out var s) && !string.Equals(s, d.ContributionStatus, StringComparison.Ordinal);
}
