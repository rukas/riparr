using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Web.Services;

/// <summary>
/// How the Rips list splits releases into Active / Contributions / Library. A release is "active" while any of
/// its discs is ripping or queued, or one failed within <see cref="RecentWindow"/>: its card shows under Active.
/// An unidentified active release that already has ripped discs also keeps its editor in its resting section,
/// so a set ripped a few discs at a time can be named, split and submitted while the rest rip (the editor gets
/// <see cref="ReleaseRipActivity"/> to keep the ripping discs read-only and hold Promote back). Any other active
/// release shows only under Active.
/// </summary>
public sealed record RipsSections(
    IReadOnlyList<RipJob> AreaJobs,
    IReadOnlySet<Guid> ActiveIds,
    IReadOnlyList<Release> Contributions,
    IReadOnlyList<Release> Library,
    IReadOnlyDictionary<Guid, ReleaseRipActivity?> Activity)
{
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(15);

    /// <summary>The rips still queued or running for this release, or null.</summary>
    public ReleaseRipActivity? ActivityOf(Release release) => Activity.GetValueOrDefault(release.Id);

    /// <summary>Whether this release's editor shows in Contributions or Library (not only its Active card).</summary>
    public bool ShowsEditor(Release release) => Contributions.Contains(release) || Library.Contains(release);

    public static RipsSections Build(IReadOnlyList<Release> releases, IReadOnlyList<RipJob> jobs, DateTimeOffset now)
    {
        var areaJobs = ActiveAreaJobs(jobs, now);
        var releasesById = releases.ToDictionary(r => r.Id);
        var activeIds = areaJobs
            .Where(j => j.ReleaseId is { } id && releasesById.ContainsKey(id))
            .Select(j => j.ReleaseId!.Value)
            .ToHashSet();
        var activity = activeIds.ToDictionary(id => id, id => ReleaseRipActivity.For(releasesById[id], jobs));
        bool Resting(Release r) => !activeIds.Contains(r.Id) || ReleaseRipActivity.HasFinishedDiscs(r, activity[r.Id]);

        // Contributions holds releases that still need work here: unmatched ones (naming / submit / promote),
        // plus ones the background re-check found in TheDiscDB whose files are still waiting in staging.
        var contributions = releases
            .Where(r => ((!r.Identified && !IsCompleted(r)) || AwaitingPromotion(r)) && Resting(r))
            .OrderByDescending(r => r.UpdatedAt)
            .ToList();
        // Library holds everything that's done: identified releases (ripped straight to the library)
        // plus completed contributions (promoted and/or submitted upstream).
        var library = releases
            .Where(r => (r.Identified || IsCompleted(r)) && !AwaitingPromotion(r) && Resting(r))
            .OrderByDescending(r => r.PromotedAt ?? r.UpdatedAt)
            .ToList();

        return new RipsSections(areaJobs, activeIds, contributions, library, activity);
    }

    // Jobs the Active section renders: everything in flight, plus anything that failed recently enough
    // to still warrant a Retry. Completed/canceled jobs fall through to the release's resting section.
    private static List<RipJob> ActiveAreaJobs(IEnumerable<RipJob> jobs, DateTimeOffset now) => jobs
        .Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running
                    || (j.Status == RipJobStatus.Failed
                        && j.CompletedAt is { } done && now - done < RecentWindow))
        .ToList();

    // A candidate is "completed" once there's nothing left to do with it in the Contributions section:
    // its ripped files were promoted, every disc has been submitted to TheDiscDB, or the user opted out of
    // contributing it entirely.
    public static bool IsCompleted(Release r) => r.PromotedAt is not null || r.AllSubmitted || r.ContributionSkipped;

    // The background re-check found this release in TheDiscDB after it was ripped to staging: it reads as
    // identified, but its files haven't moved - promoting it is the one thing left to do.
    public static bool AwaitingPromotion(Release r) => r.ReidentifiedAt is not null && r.PromotedAt is null;
}
