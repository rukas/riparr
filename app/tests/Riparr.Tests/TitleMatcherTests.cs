using Riparr.Core.Matching;
using Riparr.Core.Models;

namespace Riparr.Tests;

// Covers the four-tier matcher (TitleMatcher.FindMatch). The end-to-end mapping /
// naming cases are covered by PlexNamerTests.
public class TitleMatcherTests
{
    private static HashSet<int> Claimed(params int[] indices) => [.. indices];

    [Fact]
    public void Tier1_MatchesBySourceFileDespiteShuffledIndex()
    {
        // DB main feature is sourceFile 00800; locals are in reverse index order, so a
        // position-based match would grab the wrong title. SourceFile must win.
        var db = new DiscDbTitle { Index = 0, SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00" };
        var locals = new[]
        {
            new LocalTitle { Index = 0, SourceFile = "00801.mpls", SegmentMap = "9", Duration = "0:02:00" },
            new LocalTitle { Index = 1, SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00" },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(1, match.Title.Index);
        Assert.Equal(MatchTier.SourceFile, match.Tier);
    }

    [Fact]
    public void Tier1_MatchesByLeafNameWhenDbHasFullPath()
    {
        var db = new DiscDbTitle { Index = 5, SourceFile = "BDMV/STREAM/00800.m2ts" };
        var locals = new[] { new LocalTitle { Index = 0, SourceFile = "00800.m2ts" } };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(MatchTier.SourceFile, match.Tier);
    }

    [Fact]
    public void Tier2_MatchesBySegmentMapWhenSourceFileAbsent()
    {
        var db = new DiscDbTitle { Index = 9, SegmentMap = "1,2,3" };
        var locals = new[]
        {
            new LocalTitle { Index = 0, SegmentMap = "8,9" },
            new LocalTitle { Index = 1, SegmentMap = "1,2,3" },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(1, match.Title.Index);
        Assert.Equal(MatchTier.SegmentMap, match.Tier);
    }

    [Fact]
    public void Tier2_SkipsAmbiguousSegmentMap_FallsThroughToDuration()
    {
        // DVD: every short extra's segment map is cell "1". A DiscDB title with map "1" must not grab the
        // first local "1" — duration decides instead.
        var db = new DiscDbTitle { Index = 3, SegmentMap = "1", Duration = "0:01:06" };
        var locals = new[]
        {
            new LocalTitle { Index = 0, SegmentMap = "1-12", Duration = "1:14:37" },
            new LocalTitle { Index = 1, SegmentMap = "1", Duration = "0:00:32" },
            new LocalTitle { Index = 2, SegmentMap = "1", Duration = "0:01:06" },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(2, match.Title.Index);
        Assert.Equal(MatchTier.Duration, match.Tier);
    }

    [Fact]
    public void Tier1_MatchesDvdTitleNumberAgainstOriginalTitleId()
    {
        // TheDiscDB stores a DVD title's sourceFile as the DVD title number; MakeMKV reports it as TINFO 24.
        var db = new DiscDbTitle { Index = 7, SourceFile = "08", SegmentMap = "1", Duration = "0:01:11" };
        var locals = new[]
        {
            new LocalTitle { Index = 5, OriginalTitleId = "07", SegmentMap = "1", Duration = "0:01:11" },
            new LocalTitle { Index = 6, OriginalTitleId = "08", SegmentMap = "1", Duration = "0:01:11" },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(6, match.Title.Index);
        Assert.Equal(MatchTier.SourceFile, match.Tier);
    }

    [Fact]
    public void Tier1_TitleNumberFallbackIgnoresBluRayTitles()
    {
        // A numeric DiscDB sourceFile must not match a Blu-ray title just because its original id parses.
        var db = new DiscDbTitle { Index = 0, SourceFile = "2", Duration = "0:05:00" };
        var locals = new[] { new LocalTitle { Index = 0, SourceFile = "00002.mpls", OriginalTitleId = "2", Duration = "1:00:00" } };

        Assert.Null(TitleMatcher.FindMatch(db, locals, Claimed(), 2) is { Tier: MatchTier.SourceFile } m ? m : null);
    }

    [Fact]
    public void Tier3_PicksClosestDurationWithinTolerance()
    {
        var db = new DiscDbTitle { Index = 9, Duration = "1:00:00" }; // 3600s
        var locals = new[]
        {
            new LocalTitle { Index = 0, Duration = "3603" },
            new LocalTitle { Index = 1, Duration = "3601" },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 5);

        Assert.NotNull(match);
        Assert.Equal(1, match.Title.Index);
        Assert.Equal(MatchTier.Duration, match.Tier);
        Assert.Equal(1, match.DeltaSeconds);
        Assert.Equal("Duration (delta 1s)", match.Description);
    }

    [Fact]
    public void Tier3_RespectsTolerance_TightMissesButRelaxedHits()
    {
        var db = new DiscDbTitle { Index = 9, Duration = "1:00:00" }; // 3600s
        var locals = new[] { new LocalTitle { Index = 0, Duration = "3604" } }; // 4s off

        Assert.Null(TitleMatcher.FindMatch(db, locals, Claimed(), 2));

        var relaxed = TitleMatcher.FindMatch(db, locals, Claimed(), 5);
        Assert.NotNull(relaxed);
        Assert.Equal(MatchTier.Duration, relaxed.Tier);
        Assert.Equal(4, relaxed.DeltaSeconds);
    }

    [Fact]
    public void Tier4_MatchesByIndexWhenNoOtherSignal()
    {
        var db = new DiscDbTitle { Index = 1 };
        var locals = new[]
        {
            new LocalTitle { Index = 0 },
            new LocalTitle { Index = 1 },
        };

        var match = TitleMatcher.FindMatch(db, locals, Claimed(), 2);

        Assert.NotNull(match);
        Assert.Equal(1, match.Title.Index);
        Assert.Equal(MatchTier.Index, match.Tier);
    }

    [Fact]
    public void Tier4_RejectsIndexMatchWhenSourceFilesDisagree()
    {
        var db = new DiscDbTitle { Index = 0, SourceFile = "A.mpls" };
        var locals = new[] { new LocalTitle { Index = 0, SourceFile = "B.mpls" } };

        Assert.Null(TitleMatcher.FindMatch(db, locals, Claimed(), 2));
    }

    [Fact]
    public void SkipsClaimedLocalIndices()
    {
        var db = new DiscDbTitle { Index = 0, SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00" };
        var locals = new[]
        {
            new LocalTitle { Index = 0, SourceFile = "00801.mpls", SegmentMap = "9", Duration = "0:02:00" },
            new LocalTitle { Index = 1, SourceFile = "00800.mpls", SegmentMap = "1", Duration = "1:55:00" },
        };

        // Local index 1 (the real match) is already claimed; nothing else fits any tier.
        Assert.Null(TitleMatcher.FindMatch(db, locals, Claimed(1), 2));
    }

    [Fact]
    public void ReturnsNullWhenNothingMatches()
    {
        var db = new DiscDbTitle { Index = 7, SourceFile = "zzz.mpls", Duration = "9:00:00" };
        var locals = new[] { new LocalTitle { Index = 0, SourceFile = "aaa.mpls", Duration = "0:01:00" } };

        Assert.Null(TitleMatcher.FindMatch(db, locals, Claimed(), 2));
    }
}
