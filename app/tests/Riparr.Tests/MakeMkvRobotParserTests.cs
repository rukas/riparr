using Riparr.Core.Parsing;

namespace Riparr.Tests;

// Parser coverage over a captured makemkvcon --robot info fixture with a disc
// name, two titles, a 2xxx warning MSG, and a malformed line that must be ignored.
public class MakeMkvRobotParserTests
{
    private const string Fixture =
        """
        MSG:1005,0,1,"MakeMKV v1.17.7 started","%1 started","MakeMKV"
        CINFO:1,6209,"Blu-ray disc"
        CINFO:2,0,"ROCKETMAN"
        TINFO:0,2,0,"Rocketman"
        TINFO:0,8,0,"20"
        TINFO:0,9,0,"1:55:00"
        TINFO:0,10,0,"39.1 GB"
        TINFO:0,11,0,"42000000000"
        TINFO:0,16,0,"00800.mpls"
        TINFO:0,30,0,"Rocketman - 20 chapters, 39.1 GB"
        TINFO:0,26,0,"1,2,3,4"
        TINFO:0,33,0,"0"
        TINFO:0,49,0,"SEG FPL_MainFeature"
        TINFO:1,9,0,"0:02:00"
        TINFO:1,16,0,"00801.mpls"
        TINFO:1,10,0,"476.8 MB"
        TINFO:1,11,0,"500000000"
        this is a malformed line with no colon prefix and should be ignored
        MSG:2024,0,2,"Hardware error reading disc","%1","x"
        """;

    [Fact]
    public void ParsesDiscNameTitlesAndError()
    {
        var info = MakeMkvRobotParser.Parse(Fixture);

        Assert.Equal("ROCKETMAN", info.Name);
        Assert.Equal("Blu-ray", info.Type);
        Assert.Equal(2, info.Titles.Count);

        Assert.Equal("1:55:00", info.Titles[0].Duration);
        Assert.Equal(42000000000L, info.Titles[0].Size);          // bytes from code 11
        Assert.Equal("39.1 GB", info.Titles[0].DisplaySize);      // code 10
        Assert.Equal("00800.mpls", info.Titles[0].SourceFile);
        Assert.Equal(20, info.Titles[0].Chapters);
        Assert.Equal("1,2,3,4", info.Titles[0].SegmentMap);      // code 26, not 33 (OrderWeight)
        Assert.Equal("SEG FPL_MainFeature", info.Titles[0].Comment); // code 49
        Assert.Equal("Rocketman", info.Titles[0].Name);
        Assert.Equal("Rocketman - 20 chapters, 39.1 GB", info.Titles[0].SourceDescription);

        Assert.Equal("00801.mpls", info.Titles[1].SourceFile);
        Assert.Equal(500000000L, info.Titles[1].Size);            // bytes from code 11

        Assert.Single(info.Errors);
        Assert.StartsWith("2024 - ", info.Errors[0]);
    }

    [Theory]
    [InlineData("CINFO:1,6206,\"DVD disc\"", "DVD")]
    [InlineData("CINFO:1,6209,\"Blu-ray disc\"", "Blu-ray")]
    [InlineData("CINFO:1,6206,\"DVD-Disc\"", "DVD")]        // localized text: the message code decides
    [InlineData("CINFO:1,9999,\"DVD disc\"", "DVD")]        // unknown code: the text decides
    public void ReadsTheDiscTypeAsAFormat(string line, string expected) =>
        Assert.Equal(expected, MakeMkvRobotParser.Parse(line).Type);

    [Fact]
    public void DeduplicatesRepeatedMessages()
    {
        var fixture =
            """
            MSG:2024,0,2,"Hardware error reading disc","%1","x"
            MSG:2024,0,2,"Hardware error reading disc","%1","x"
            """;

        var info = MakeMkvRobotParser.Parse(fixture);

        Assert.Single(info.Errors);
    }

    [Fact]
    public void IgnoresInformationalMessagesBelow2000()
    {
        var info = MakeMkvRobotParser.Parse("MSG:1005,0,1,\"MakeMKV started\",\"%1\",\"x\"");

        Assert.Empty(info.Errors);
    }

    [Fact]
    public void ReturnsEmptyDiscInfoForEmptyInput()
    {
        var info = MakeMkvRobotParser.Parse("");

        Assert.Equal("", info.Name);
        Assert.Empty(info.Titles);
        Assert.Empty(info.Errors);
    }
}
