using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Web.Services;

namespace Riparr.Tests;

// The Rips list's sections while a multi-disc set is part ripped: the finished discs of an unmatched release
// stay workable in Contributions (the ripping discs read-only, Promote held back), rather than the whole release
// disappearing under Active until its last disc ends.
public class RipsSectionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static ReleaseDisc Disc(int number, RipJobStatus titleStatus) => new()
    {
        DiscNumber = number,
        ContentHash = $"HASH{number}",
        RipState = titleStatus == RipJobStatus.Completed ? RipDiscState.Ripped : RipDiscState.NotRipped,
        Titles =
        [
            new ReleaseTitle { Index = 0, Included = true, RipStatus = titleStatus },
            new ReleaseTitle { Index = 1, Included = true, RipStatus = titleStatus },
        ],
    };

    // A season ripped two discs at a time: discs 1-2 done, disc 3 ripping, disc 4 queued.
    private static Release Season(bool identified = false) => new()
    {
        MediaTitle = "Pokémon",
        MediaType = "Series",
        Identified = identified,
        Discs =
        [
            Disc(1, RipJobStatus.Completed),
            Disc(2, RipJobStatus.Completed),
            Disc(3, RipJobStatus.Queued),
            Disc(4, RipJobStatus.Queued),
        ],
    };

    private static RipJob Job(Release release, int discNumber, RipJobStatus status, string? hash = null,
                              DateTimeOffset? completedAt = null) => new()
    {
        DriveIndex = discNumber, DiscName = $"DISC_{discNumber}", OutputDirectory = "staging", Titles = [],
        ReleaseId = release.Id, DiscNumber = discNumber, Status = status, CompletedAt = completedAt,
        DiscInfo = hash is null ? null : new DiscInfo { ContentHash = hash },
    };

    [Fact]
    public void UnmatchedSetWithARunningDiscKeepsItsEditorForTheRippedDiscs()
    {
        var release = Season();
        var jobs = new[]
        {
            Job(release, 3, RipJobStatus.Running, hash: "HASH3"),
            Job(release, 4, RipJobStatus.Queued),
        };

        var sections = RipsSections.Build([release], jobs, Now);

        Assert.Contains(release.Id, sections.ActiveIds);          // its card still shows the rips
        Assert.Same(release, Assert.Single(sections.Contributions)); // and its editor shows too
        Assert.True(sections.ShowsEditor(release));

        var activity = sections.ActivityOf(release);
        Assert.NotNull(activity);
        Assert.False(activity.IsRipping(release.Discs[0]));       // discs 1-2: editable
        Assert.False(activity.IsRipping(release.Discs[1]));
        Assert.True(activity.IsRipping(release.Discs[2]));        // discs 3-4: read-only
        Assert.True(activity.IsRipping(release.Discs[3]));
    }

    [Fact]
    public void PromoteIsHeldBackWhileAnyDiscOfTheReleaseIsInFlight()
    {
        var release = Season();
        var queuedOnly = RipsSections.Build([release], [Job(release, 4, RipJobStatus.Queued)], Now);

        var activity = queuedOnly.ActivityOf(release);
        Assert.NotNull(activity); // the editor disables Promote whenever this is non-null
        Assert.Equal("Promote once disc 4 has finished ripping: promoting moves this release's files, and that rip is still writing into it.",
            activity.PromoteBlockedReason);

        var both = ReleaseRipActivity.For(release, [Job(release, 3, RipJobStatus.Running), Job(release, 4, RipJobStatus.Queued)]);
        Assert.NotNull(both);
        Assert.StartsWith("Promote once discs 3 and 4 have finished ripping", both.PromoteBlockedReason);
    }

    [Fact]
    public void OnceTheLastRipEndsThereIsNothingHoldingPromoteBack()
    {
        var release = Season();
        var jobs = new[]
        {
            Job(release, 3, RipJobStatus.Completed, completedAt: Now.AddMinutes(-1)),
            Job(release, 4, RipJobStatus.Canceled, completedAt: Now.AddMinutes(-1)),
        };

        var sections = RipsSections.Build([release], jobs, Now);

        Assert.Empty(sections.ActiveIds);
        Assert.Same(release, Assert.Single(sections.Contributions));
        Assert.Null(sections.ActivityOf(release));
        Assert.Null(ReleaseRipActivity.For(release, jobs));
    }

    [Fact]
    public void FirstDiscStillRippingShowsOnlyUnderActive()
    {
        // Nothing ripped yet: there's nothing to name, so no editor until the first disc finishes.
        var release = Season();
        foreach (var t in release.Discs.SelectMany(d => d.Titles)) t.RipStatus = RipJobStatus.Queued;

        var sections = RipsSections.Build([release], [Job(release, 1, RipJobStatus.Running)], Now);

        Assert.Contains(release.Id, sections.ActiveIds);
        Assert.Empty(sections.Contributions);
        Assert.Empty(sections.Library);
        Assert.False(sections.ShowsEditor(release));
    }

    [Fact]
    public void RippedDiscWhoseRipIsRunningAgainIsReadOnly()
    {
        // Re-ripping disc 2 (its titles still say Completed from the first rip): it's still being written.
        var release = Season();
        var sections = RipsSections.Build([release], [Job(release, 2, RipJobStatus.Running, hash: "HASH2")], Now);

        var activity = sections.ActivityOf(release);
        Assert.NotNull(activity);
        Assert.True(activity.IsRipping(release.Discs[1]));
        Assert.True(sections.ShowsEditor(release)); // disc 1 is still workable
    }

    [Fact]
    public void RecentlyFailedDiscKeepsTheCardAndTheEditor()
    {
        var release = Season();
        var sections = RipsSections.Build([release], [Job(release, 3, RipJobStatus.Failed, completedAt: Now.AddMinutes(-2))], Now);

        Assert.Contains(release.Id, sections.ActiveIds); // Retry stays on the Active card
        Assert.Same(release, Assert.Single(sections.Contributions));
        Assert.Null(sections.ActivityOf(release));       // nothing in flight: Promote is free
    }

    [Fact]
    public void IdentifiedSetStaysOnlyUnderActiveWhileRipping()
    {
        var release = Season(identified: true);
        var sections = RipsSections.Build([release], [Job(release, 3, RipJobStatus.Running)], Now);

        Assert.Contains(release.Id, sections.ActiveIds);
        Assert.Empty(sections.Contributions);
        Assert.Empty(sections.Library);
    }

    [Fact]
    public void RipForADiscNotOnTheReleaseYetStillHoldsPromote()
    {
        var release = Season();
        var activity = ReleaseRipActivity.For(release, [Job(release, 9, RipJobStatus.Queued)]);

        Assert.NotNull(activity);
        Assert.True(activity.UnplacedJob);
        Assert.Empty(activity.Discs);
        Assert.StartsWith("Promote once a disc has finished ripping", activity.PromoteBlockedReason);
    }
}
