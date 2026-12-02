using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Parsing;
using Riparr.Core.Tracks;

namespace Riparr.Tests;

public class RipBatchPlannerTests
{
    private static List<LocalTitle> Disc(string fixture) =>
        MakeMkvRobotParser.Parse(ReferenceDiscFixtureTests.Robot(fixture)).Titles;

    /// <summary>Each title's rule exactly as the app builds it from the default language settings.</summary>
    private static Dictionary<int, string?> DefaultRules(IEnumerable<LocalTitle> titles) => titles.ToDictionary(
        t => t.Index,
        t =>
        {
            var sel = TrackSelector.SelectDefault(t.Tracks, new TrackSelectionOptions());
            return SelectionStringBuilder.Build(t.Tracks, sel.AudioLanguages, sel.SubtitleLanguages);
        });

    [Fact]
    public void Dennis_dvd_with_every_title_selected_rips_in_one_pass()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();

        var plan = RipBatchPlanner.Plan(titles, all, DefaultRules(titles), scanSeconds: 92, freeBytes: null);

        Assert.Equal(RipMode.OnePass, plan.Mode);
        Assert.InRange(plan.PerTitleSeconds - plan.OnePassSeconds, 640, 650); // 7 scans of 92s
    }

    [Fact]
    public void Greatest_showman_keep_all_merges_its_differing_default_rules_into_one_pass()
    {
        // Galleries have no subtitles, so their rule strings differ from the feature's - same settings though.
        var titles = Disc("greatest-showman-bd.min20");
        var rules = DefaultRules(titles);
        Assert.True(rules.Values.Distinct().Count() > 1);

        var plan = RipBatchPlanner.Plan(titles, titles.Select(t => t.Index).ToList(), rules, scanSeconds: 52, freeBytes: null);

        Assert.Equal(RipMode.OnePass, plan.Mode);
        Assert.NotNull(plan.SelectionRule);
    }

    [Fact]
    public void Greatest_showman_identify_selection_stays_per_title()
    {
        // The 30 distinct titles the playlist graph keeps; the 19 skipped play-alls/duplicates are ~30 GB.
        var titles = Disc("greatest-showman-bd.min20");
        var redundant = new HashSet<int>([14, 24, 30, 33, 34, .. Enumerable.Range(35, 14)]);
        var selected = titles.Select(t => t.Index).Where(i => !redundant.Contains(i)).ToList();

        var plan = RipBatchPlanner.Plan(titles, selected, DefaultRules(titles), scanSeconds: 52, freeBytes: null);

        Assert.Equal(RipMode.PerTitle, plan.Mode);
        Assert.True(plan.OnePassSeconds > plan.PerTitleSeconds);
    }

    [Fact]
    public void Guards_single_title_and_free_space()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();
        var rules = DefaultRules(titles);

        Assert.Equal(RipMode.PerTitle, RipBatchPlanner.Plan(titles, [0], rules, 92, null).Mode);
        Assert.Equal(RipMode.PerTitle, RipBatchPlanner.Plan(titles, all, rules, 92, freeBytes: 1_000_000).Mode);
    }

    [Fact]
    public void Untimed_scans_fall_back_to_format_defaults()
    {
        var titles = Disc("dennis-strikes-again-dvd.min20");
        var all = titles.Select(t => t.Index).ToList();

        var plan = RipBatchPlanner.Plan(titles, all, DefaultRules(titles), scanSeconds: null, freeBytes: null);

        Assert.Equal(RipMode.OnePass, plan.Mode);
        Assert.InRange(plan.PerTitleSeconds - plan.OnePassSeconds, 7 * RipBatchPlanner.DvdScanSeconds - 1, 7 * RipBatchPlanner.DvdScanSeconds + 1);
    }

    // ---- Rule merging ----

    private static LocalTrack Audio(string lang) => new() { Type = TrackType.Audio, LangCode = lang };
    private static LocalTrack Sub(string lang) => new() { Type = TrackType.Subtitles, LangCode = lang };

    [Fact]
    public void Rules_that_differ_only_by_what_each_title_has_merge()
    {
        IReadOnlyList<LocalTrack> feature = [new LocalTrack { Type = TrackType.Video }, Audio("eng"), Audio("fra"), Sub("eng"), Sub("fra")];
        IReadOnlyList<LocalTrack> gallery = [new LocalTrack { Type = TrackType.Video }, Audio("eng")];

        var merged = SelectionStringBuilder.Merge(
        [
            (SelectionStringBuilder.Build(feature, ["eng"], ["eng"]), feature),
            (SelectionStringBuilder.Build(gallery, ["eng"], []), gallery),
        ], out var ok);

        Assert.True(ok);
        Assert.Equal("-sel:all,+sel:video,+sel:attachment,+sel:(audio&(eng)),+sel:(subtitle&(eng))", merged);
    }

    [Fact]
    public void A_title_kept_with_different_languages_blocks_the_merge()
    {
        // The user kept French audio on the feature only; the extra has French too but dropped it.
        IReadOnlyList<LocalTrack> feature = [Audio("eng"), Audio("fra")];
        IReadOnlyList<LocalTrack> extra = [Audio("eng"), Audio("fra")];

        SelectionStringBuilder.Merge(
        [
            (SelectionStringBuilder.Build(feature, ["eng", "fra"], []), feature),
            (SelectionStringBuilder.Build(extra, ["eng"], []), extra),
        ], out var ok);

        Assert.False(ok);
    }

    [Fact]
    public void Untagged_audio_round_trips_through_nolang()
    {
        IReadOnlyList<LocalTrack> a = [Audio(""), Sub("eng")];
        IReadOnlyList<LocalTrack> b = [Audio("eng")];

        var merged = SelectionStringBuilder.Merge(
        [
            (SelectionStringBuilder.Build(a, [TrackSelector.UnknownLanguage], ["eng"]), a),
            (SelectionStringBuilder.Build(b, ["eng"], []), b),
        ], out var ok);

        Assert.True(ok);
        Assert.Contains("+sel:(audio&(eng|nolang))", merged);
    }
}
