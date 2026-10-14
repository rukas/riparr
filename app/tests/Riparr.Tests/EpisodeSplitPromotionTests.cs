using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;
using Riparr.Core.Splitting;

namespace Riparr.Tests;

// A title split into episodes: promoted part by part, contributed as one title.
public class EpisodeSplitPromotionTests
{
    private static readonly string LibraryRoot = Path.Combine(Path.GetTempPath(), "riparr-split-lib");
    private static readonly string IdentifyRoot = Path.Combine(Path.GetTempPath(), "riparr-split-staging");
    private static readonly string Whole = Path.Combine(IdentifyRoot, "SMALLVILLE", "SMALLVILLE_t00.mkv");

    private static ReleaseTitle SplitTitle(params (string? Name, int? Episode)[] episodes)
    {
        var title = new ReleaseTitle
        {
            Index = 0,
            Duration = "1:29:14",
            RipStatus = RipJobStatus.Completed,
            OutputPath = Whole,
            Season = 1,
            Episode = 2,
        };
        var parts = EpisodeSplitPlanner.FromStarts([1, 7], [0, 483, 1228, 1828, 2240, 2661, 2703.8], 5353.6)!;
        title.Parts = TitleSplit.CreateParts(title, parts);
        for (var i = 0; i < title.Parts.Count; i++)
        {
            title.Parts[i].OutputPath = TitleSplit.PartPath(Whole, i + 1);
            title.Parts[i].Name = episodes[i].Name;
            title.Parts[i].Episode = episodes[i].Episode;
        }
        TitleSplit.SyncTitle(title);
        return title;
    }

    private static Release Series(ReleaseTitle title) => new()
    {
        MediaTitle = "Smallville",
        Year = 2001,
        MediaType = "Series",
        Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "H", OutputDirectory = Path.GetDirectoryName(Whole), Titles = [title] }],
    };

    private static PromotionPlan Build(Release release) =>
        PromotionPlanner.Build(release, new NamingOptions(), LibraryRoot, IdentifyRoot, _ => true);

    [Fact]
    public void Parts_are_promoted_as_episodes_and_the_whole_file_is_cleaned_up()
    {
        var plan = Build(Series(SplitTitle(("Metamorphosis", 2), ("Hothead", 3))));

        Assert.True(plan.CanPromote, string.Join("; ", plan.Problems));
        Assert.Equal(2, plan.Moves.Count);
        Assert.Equal("Season 01/Smallville - S01E02 - Metamorphosis.mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Season 01/Smallville - S01E03 - Hothead.mkv", plan.Moves[1].RelativePath);
        Assert.Equal([1, 2], plan.Moves.Select(m => m.PartNumber));
        Assert.Equal(TitleSplit.PartPath(Whole, 1), plan.Moves[0].SourcePath);
        Assert.Contains(Whole, plan.CleanupFiles);
    }

    [Fact]
    public void An_unnamed_part_blocks_the_promote()
    {
        var plan = Build(Series(SplitTitle(("Metamorphosis", 2), (null, 3))));

        Assert.False(plan.CanPromote);
        Assert.Contains("1 title isn't named yet — name it to promote.", plan.Problems);
    }

    [Fact]
    public void A_part_left_out_of_the_library_is_cleaned_up()
    {
        var title = SplitTitle(("Metamorphosis", 2), ("Hothead", 3));
        title.Parts[1].PromoteToLibrary = false;

        var plan = Build(Series(title));

        Assert.Single(plan.Moves);
        Assert.Contains(TitleSplit.PartPath(Whole, 2), plan.CleanupFiles);
    }

    [Fact]
    public void An_excluded_split_title_cleans_up_its_episode_files_too()
    {
        var title = SplitTitle(("Metamorphosis", 2), ("Hothead", 3));
        title.Included = false;

        var plan = Build(Series(title));

        Assert.Empty(plan.Moves);
        Assert.Equal([Whole, TitleSplit.PartPath(Whole, 1), TitleSplit.PartPath(Whole, 2)], plan.CleanupFiles);
    }

    [Fact]
    public void A_split_titles_own_library_box_does_not_hold_its_episodes_back()
    {
        // Unticked before the split; once split, the box is hidden and each episode has its own.
        var title = SplitTitle(("Metamorphosis", 2), ("Hothead", 3));
        title.PromoteToLibrary = false;

        Assert.Equal(2, Build(Series(title)).Moves.Count);
    }

    [Fact]
    public void The_title_is_contributed_as_one_item_named_after_its_episodes()
    {
        var title = SplitTitle(("Metamorphosis", 2), ("Hothead", 3));

        Assert.Equal("Metamorphosis / Hothead", title.DiscDbName);
        Assert.Equal("Episode", title.Type);
        Assert.Equal(1, title.Season);
        Assert.Equal(2, title.Episode);

        title.Parts[1].Name = "";
        TitleSplit.SyncTitle(title);
        Assert.Null(title.DiscDbName);
    }

    [Fact]
    public void Parts_number_their_episodes_up_from_the_title()
    {
        var title = new ReleaseTitle { Season = 3, Episode = 5 };
        var parts = TitleSplit.CreateParts(title, EpisodeSplitPlanner.FromStarts([1, 3, 5], [0, 600, 1300, 1900, 2600, 3200], 3900)!);

        Assert.Equal([5, 6, 7], parts.Select(p => p.Episode));
        Assert.All(parts, p => Assert.Equal(3, p.Season));
        Assert.Equal([1, 3, 5], parts.Select(p => p.FirstChapter));
        Assert.Equal([2, 4, 6], parts.Select(p => p.LastChapter));
    }

    [Fact]
    public void A_split_titles_files_are_the_whole_file_and_its_parts()
    {
        var title = SplitTitle(("Metamorphosis", 2), ("Hothead", 3));
        Assert.Equal(TitleSplit.PartPath(Whole, 2), title.RippedFiles.Last());
        Assert.Equal(3, title.RippedFiles.Count());
    }
}
