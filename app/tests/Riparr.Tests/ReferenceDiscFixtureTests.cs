using Riparr.Core.Parsing;

namespace Riparr.Tests;

/// <summary>
/// The two AI-identification reference discs, captured with <c>makemkvcon -r --minlength=N info</c> (drive
/// serials scrubbed). <c>min20</c> matches Riparr's default <c>MakeMkv:MinLengthSeconds</c>; <c>min0</c>
/// is every title MakeMKV keeps. <c>Fixtures/DiscFiles/*.tsv</c> lists each disc's files (path, bytes).
/// These pin the parser against real output; the phase-1 playlist graph builds on them.
/// </summary>
public class ReferenceDiscFixtureTests
{
    internal static string Robot(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Robot", name + ".txt"));

    [Theory]
    [InlineData("greatest-showman-bd.min20", "The Greatest Showman", 49)]
    [InlineData("greatest-showman-bd.min0", "The Greatest Showman", 118)]
    [InlineData("dennis-strikes-again-dvd.min20", "DENNIS THE MENACE STRIKES AGAIN", 8)]
    [InlineData("dennis-strikes-again-dvd.min0", "DENNIS THE MENACE STRIKES AGAIN", 12)]
    public void Parses_reference_disc(string fixture, string discName, int titleCount)
    {
        var info = MakeMkvRobotParser.Parse(Robot(fixture));

        Assert.Equal(discName, info.Name);
        Assert.Equal(titleCount, info.Titles.Count);
        var bluRay = fixture.Contains("-bd.");
        Assert.All(info.Titles, t =>
        {
            Assert.NotNull(t.DurationSeconds);
            Assert.True(t.Size > 0);
            // Blu-ray titles carry their playlist (TINFO 16); DVD titles have no source file at all.
            Assert.Equal(bluRay, t.SourceFile.Length > 0);
        });
        // #37: routine MSG 3xxx lines (title added/skipped, identical streams…) are not errors.
        Assert.Empty(info.Errors);
    }

    [Fact]
    public void Greatest_showman_main_feature_is_the_longest_title()
    {
        var info = MakeMkvRobotParser.Parse(Robot("greatest-showman-bd.min20"));

        var main = info.Titles.MaxBy(t => t.DurationSeconds)!;
        Assert.Equal("00080.mpls", main.SourceFile);
        Assert.Equal("1:44:49", main.Duration);
        Assert.Equal("662", main.SegmentMap);                 // TINFO 26
        Assert.Equal("SEG FPL_MainFeature", main.Comment);    // TINFO 49
    }

    [Fact]
    public void Dennis_dvd_titles_carry_their_dvd_title_number()
    {
        var info = MakeMkvRobotParser.Parse(Robot("dennis-strikes-again-dvd.min20"));

        Assert.Equal("01", info.Titles[0].OriginalTitleId);
        Assert.Equal("1-12", info.Titles[0].SegmentMap);
    }

    [Fact]
    public void Unknown_3xxx_messages_still_surface()
    {
        var info = MakeMkvRobotParser.Parse("MSG:3999,0,1,\"Something new went wrong\",\"%1\",\"x\"");

        Assert.Single(info.Errors);
    }
}
