using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Core.Parsing;
using static Riparr.Core.Evidence.TitleRoleKind;

namespace Riparr.Tests;

public class PlaylistGraphTests
{
    private static IReadOnlyDictionary<int, TitleRole> ClassifyFixture(string name, params string[] preferred) =>
        PlaylistGraph.Classify(MakeMkvRobotParser.Parse(ReferenceDiscFixtureTests.Robot(name)).Titles, preferred);

    private static LocalTitle Bd(int index, string duration, string segments, string comment = "") => new()
    {
        Index = index,
        Duration = duration,
        Size = 1_000_000,
        SourceFile = $"{index:00000}.mpls",
        SegmentMap = segments,
        Comment = comment,
    };

    private static LocalTitle Dvd(int index, string duration, long size) => new()
    {
        Index = index,
        Duration = duration,
        Size = size,
        SegmentMap = "1",
    };

    // ---- The Greatest Showman (Blu-ray), at Riparr's default 20s minimum --------------------------

    [Fact]
    public void Greatest_showman_play_alls_chain_their_parts()
    {
        var roles = ClassifyFixture("greatest-showman-bd.min20");

        Assert.Equal(PlayAll, roles[24].Kind); // SF_SF_Songs_PlayAll
        Assert.Equal([15, 16, 17, 18, 19, 20, 21, 22, 23], roles[24].Related);
        Assert.Equal(PlayAll, roles[30].Kind); // SF_SPEC_PlayAll
        Assert.Equal([25, 26, 27, 28, 29], roles[30].Related);
        Assert.Equal(PlayAll, roles[33].Kind); // SF_SP_PlayAll: 400,684,686,687
        Assert.Equal([31, 32, 7, 8], roles[33].Related);
        Assert.Equal(PlayAll, roles[34].Kind); // SF_Trailer_PlayAll
        Assert.Equal([10, 11], roles[34].Related);
        Assert.Equal(PlayAll, roles[14].Kind); // TMPL Main Menu = splash + loop
        Assert.Equal([5, 1], roles[14].Related);
    }

    [Fact]
    public void Greatest_showman_bare_clips_duplicate_the_playlist_with_the_outro()
    {
        var roles = ClassifyFixture("greatest-showman-bd.min20");

        // 00667.m2ts (9:23) is SF_SF_Songs_01 (00190.mpls = 667 + a 4s outro clip 676, 9:27).
        Assert.Equal(Duplicate, roles[35].Kind);
        Assert.Equal([15], roles[35].Related);
        Assert.Equal(Duplicate, roles[44].Kind); // 00677.m2ts ↔ SF_SPEC_01
        Assert.Equal([25], roles[44].Related);
        Assert.Equal(14, roles.Values.Count(r => r.Kind == Duplicate));
    }

    [Fact]
    public void Greatest_showman_keeps_the_feature_and_every_extra_once()
    {
        var roles = ClassifyFixture("greatest-showman-bd.min20");

        Assert.Equal(Distinct, roles[4].Kind); // SEG FPL_MainFeature
        Assert.All(new[] { 6, 7, 8, 9, 10, 11, 15, 23, 25, 29, 31, 32 }, i => Assert.Equal(Distinct, roles[i].Kind));
        Assert.Equal(30, roles.Values.Count(r => !r.Redundant));
        Assert.DoesNotContain(roles.Values, r => r.Kind is Decoy or RegionVariant or BranchCut);
    }

    [Fact]
    public void Greatest_showman_every_title_at_min0_still_classifies()
    {
        var roles = ClassifyFixture("greatest-showman-bd.min0");

        Assert.Equal(118, roles.Count);
        Assert.Equal(Distinct, roles[67].Kind); // main feature
        Assert.Equal(PlayAll, roles[91].Kind);  // Songs play-all
    }

    // ---- Dennis the Menace Strikes Again (DVD) ---------------------------------------------------

    [Fact]
    public void Dennis_dvd_titles_are_all_distinct_despite_identical_cell_maps()
    {
        // Every extra's segment map is "1" — comparing maps would call them all duplicates.
        var roles = ClassifyFixture("dennis-strikes-again-dvd.min20");

        Assert.All(roles.Values, r => Assert.Equal(Distinct, r.Kind));
    }

    // ---- Synthetic Blu-ray cases -------------------------------------------------------------------

    [Fact]
    public void Region_variants_differ_only_in_lead_in_and_the_preferred_language_is_kept()
    {
        var titles = new[]
        {
            Bd(0, "0:00:12", "10", "int_FBI fra"),
            Bd(1, "0:00:12", "11", "int_FBI eng"),
            Bd(4, "1:50:12", "10,100,101", "Feature fra"),
            Bd(5, "1:50:12", "11,100,101", "Feature eng"),
        };

        var roles = PlaylistGraph.Classify(titles, ["eng"]);

        Assert.Equal(RegionVariant, roles[4].Kind);
        Assert.Equal([5], roles[4].Related);
        Assert.Equal(Distinct, roles[5].Kind);
        Assert.True(roles[4].Redundant);
    }

    [Fact]
    public void Alternate_cuts_are_both_kept()
    {
        var titles = new[]
        {
            Bd(4, "2:10:00", "1,2,4", "Theatrical"),
            Bd(5, "2:15:00", "1,2,3,4", "Extended"),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.Equal(BranchCut, roles[4].Kind);
        Assert.Equal([5], roles[4].Related);
        Assert.Equal(BranchCut, roles[5].Kind);
        Assert.False(roles[4].Redundant);
        Assert.False(roles[5].Redundant);
    }

    [Fact]
    public void Episodes_sharing_an_intro_and_credits_are_not_variants()
    {
        var titles = new[]
        {
            Bd(0, "0:00:40", "90"), Bd(1, "0:00:50", "99"),
            Bd(2, "0:21:00", "1"), Bd(3, "0:22:00", "2"),
            Bd(4, "0:22:30", "90,1,99"),
            Bd(5, "0:23:30", "90,2,99"),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.DoesNotContain(roles.Values, r => r.Kind is RegionVariant or BranchCut);
    }

    [Fact]
    public void Same_length_scrambled_playlists_are_flagged_as_decoys_not_skipped()
    {
        var titles = new[]
        {
            Bd(0, "1:58:31", "1,2,3,4,5,6"),
            Bd(1, "1:58:31", "2,1,3,4,6,5"),
            Bd(2, "1:58:32", "6,5,4,3,2,1"),
            Bd(3, "1:58:31", "1,3,2,5,4,6"),
            Bd(4, "0:02:00", "50"),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.All([0, 1, 2, 3], i => Assert.Equal(Decoy, roles[i].Kind));
        Assert.Equal([1, 2, 3], roles[0].Related);
        Assert.False(roles[0].Redundant);
        Assert.Equal(Distinct, roles[4].Kind);
    }

    [Fact]
    public void Tv_play_all_of_episodes()
    {
        var titles = new[]
        {
            Bd(0, "0:22:00", "1"), Bd(1, "0:22:00", "2"), Bd(2, "0:22:00", "3"),
            Bd(3, "1:06:00", "1,2,3"),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.Equal(PlayAll, roles[3].Kind);
        Assert.Equal([0, 1, 2], roles[3].Related);
        // Three same-length episodes with disjoint clips aren't decoys.
        Assert.All([0, 1, 2], i => Assert.Equal(Distinct, roles[i].Kind));
    }

    [Fact]
    public void Multi_clip_feature_is_not_a_play_all_of_its_bare_clip_titles()
    {
        // MakeMKV can list a playlist's clips as their own .m2ts titles; the feature must stay distinct.
        var titles = new[]
        {
            new LocalTitle { Index = 0, Duration = "1:00:00", Size = 1, SourceFile = "00001.m2ts", SegmentMap = "1" },
            new LocalTitle { Index = 1, Duration = "0:55:00", Size = 1, SourceFile = "00002.m2ts", SegmentMap = "2" },
            Bd(2, "1:55:00", "1,2", "Feature"),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.Equal(Distinct, roles[2].Kind);
    }

    [Fact]
    public void Unknown_length_lead_in_stays_an_alternate_cut()
    {
        // No standalone intro titles, so the differing lead-in's length is unknown: keep both.
        var titles = new[] { Bd(0, "1:50:12", "10,100,101"), Bd(1, "1:50:12", "11,100,101") };

        var roles = PlaylistGraph.Classify(titles, ["eng"]);

        Assert.All(roles.Values, r => Assert.Equal(BranchCut, r.Kind));
    }

    [Fact]
    public void Feature_reusing_a_couple_of_clips_from_extras_is_not_a_play_all()
    {
        var titles = new[]
        {
            Bd(0, "0:03:00", "5"), Bd(1, "0:03:00", "6"),
            Bd(2, "2:00:00", "1,2,3,4,5,6,7,8,9,10"),
        };

        Assert.Equal(Distinct, PlaylistGraph.Classify(titles)[2].Kind);
    }

    // ---- Synthetic DVD cases -----------------------------------------------------------------------

    [Fact]
    public void Dvd_play_all_matches_consecutive_titles_by_length_and_size()
    {
        var titles = new[]
        {
            Dvd(0, "1:30:00", 4_000_000_000),
            Dvd(1, "0:05:00", 200_000_000),
            Dvd(2, "0:07:00", 300_000_000),
            Dvd(3, "0:03:00", 100_000_000),
            Dvd(4, "0:15:01", 601_000_000),
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.Equal(PlayAll, roles[4].Kind);
        Assert.Equal([1, 2, 3], roles[4].Related);
        Assert.Equal(Distinct, roles[0].Kind);
    }

    [Fact]
    public void Dvd_duplicate_has_same_length_and_size()
    {
        var titles = new[]
        {
            Dvd(0, "1:30:00", 4_000_000_000),
            Dvd(1, "0:02:00", 70_000_000),
            Dvd(2, "0:02:00", 70_020_000),
            Dvd(3, "0:02:00", 90_000_000), // same length, different size: a different trailer
        };

        var roles = PlaylistGraph.Classify(titles);

        Assert.Equal(Duplicate, roles[2].Kind);
        Assert.Equal([1], roles[2].Related);
        Assert.Equal(Distinct, roles[3].Kind);
    }

    [Theory]
    [InlineData("667,676", new[] { 667, 676 })]
    [InlineData("1-4", new[] { 1, 2, 3, 4 })]
    [InlineData("1-2,7", new[] { 1, 2, 7 })]
    [InlineData("", new int[0])]
    [InlineData("0x1", new int[0])]
    public void Parses_segment_maps(string map, int[] expected) =>
        Assert.Equal(expected, PlaylistGraph.ParseSegments(map));
}
