using Riparr.Core.Models;
using Riparr.Core.Parsing;

namespace Riparr.Tests;

public class RipBatchPlannerTests
{
    private static List<LocalTitle> Disc(string fixture) =>
        MakeMkvRobotParser.Parse(ReferenceDiscFixtureTests.Robot(fixture)).Titles;

    [Fact]
    public void Dennis_dvd_with_every_title_selected_rips_in_one_pass()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();

        var plan = RipBatchPlanner.Plan(titles, all, all.Select(_ => (string?)"eng").ToList(), scanSeconds: 92, freeBytes: null);

        Assert.Equal(RipMode.OnePass, plan.Mode);
        // 7 scans of 92s saved.
        Assert.InRange(plan.PerTitleSeconds - plan.OnePassSeconds, 640, 650);
    }

    [Fact]
    public void Greatest_showman_identify_selection_stays_per_title()
    {
        // The 30 distinct titles the playlist graph keeps; the 19 skipped play-alls/duplicates are ~30 GB.
        var titles = Disc("greatest-showman-bd.min20");
        var redundant = new HashSet<int>([14, 24, 30, 33, 34, .. Enumerable.Range(35, 14)]);
        var selected = titles.Select(t => t.Index).Where(i => !redundant.Contains(i)).ToList();

        var plan = RipBatchPlanner.Plan(titles, selected, [null], scanSeconds: 52, freeBytes: null);

        Assert.Equal(RipMode.PerTitle, plan.Mode);
        Assert.True(plan.OnePassSeconds > plan.PerTitleSeconds);
    }

    [Fact]
    public void Guards_single_title_mixed_track_rules_and_free_space()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();

        Assert.Equal(RipMode.PerTitle, RipBatchPlanner.Plan(titles, [0], ["eng"], 92, null).Mode);
        Assert.Equal(RipMode.PerTitle, RipBatchPlanner.Plan(titles, all, ["eng", "eng|fra"], 92, null).Mode);
        Assert.Equal(RipMode.PerTitle, RipBatchPlanner.Plan(titles, all, ["eng"], 92, freeBytes: 1_000_000).Mode);
    }

    [Fact]
    public void Untimed_scans_fall_back_to_format_defaults()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();

        var plan = RipBatchPlanner.Plan(titles, all, [null], scanSeconds: null, freeBytes: null);

        Assert.Equal(RipMode.OnePass, plan.Mode);
        Assert.InRange(plan.PerTitleSeconds - plan.OnePassSeconds, 7 * RipBatchPlanner.DvdScanSeconds - 1, 7 * RipBatchPlanner.DvdScanSeconds + 1);
    }
}
