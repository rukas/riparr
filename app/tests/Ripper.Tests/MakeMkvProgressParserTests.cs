using Ripper.Core.Parsing;

namespace Ripper.Tests;

// MakeMKV --robot --progress=-same stream parsing (PRGC/PRGV) into RipProgress snapshots.
public class MakeMkvProgressParserTests
{
    [Fact]
    public void PrgvComputesPercentagesFromMax()
    {
        var parser = new MakeMkvProgressParser();

        var p = parser.ProcessLine("PRGV:16384,32768,65536");

        Assert.NotNull(p);
        Assert.Equal(25, p.CurrentTitlePercent); // 16384 / 65536
        Assert.Equal(50, p.OverallPercent);      // 32768 / 65536
    }

    [Fact]
    public void PrgcSetsCurrentOperationName()
    {
        var parser = new MakeMkvProgressParser();

        var p = parser.ProcessLine("PRGC:5018,0,\"Saving to MKV file\"");

        Assert.NotNull(p);
        Assert.Equal("Saving to MKV file", p.CurrentOp);
    }

    [Fact]
    public void RetainsOperationNameAcrossSubsequentPrgvLines()
    {
        var parser = new MakeMkvProgressParser();
        parser.ProcessLine("PRGC:5018,0,\"Saving to MKV file\"");

        var p = parser.ProcessLine("PRGV:65536,65536,65536");

        Assert.NotNull(p);
        Assert.Equal(100, p.CurrentTitlePercent);
        Assert.Equal(100, p.OverallPercent);
        Assert.Equal("Saving to MKV file", p.CurrentOp);
    }

    [Fact]
    public void GuardsAgainstZeroMax()
    {
        var parser = new MakeMkvProgressParser();

        var p = parser.ProcessLine("PRGV:0,0,0");

        Assert.NotNull(p);
        Assert.Equal(0, p.CurrentTitlePercent);
        Assert.Equal(0, p.OverallPercent);
    }

    [Theory]
    [InlineData("MSG:5018,0,1,\"x\",\"y\",\"z\"")]
    [InlineData("some unrelated line")]
    [InlineData("")]
    [InlineData(null)]
    public void IgnoresNonProgressLines(string? line)
    {
        var parser = new MakeMkvProgressParser();
        Assert.Null(parser.ProcessLine(line));
    }

    [Fact]
    public void ParsesARepresentativeRipStream()
    {
        var parser = new MakeMkvProgressParser();
        string[] lines =
        [
            "PRGT:5018,0,\"Saving all titles to MKV files\"",
            "PRGC:5018,0,\"Saving to MKV file\"",
            "PRGV:0,0,65536",
            "PRGV:32768,16384,65536",
            "PRGV:65536,65536,65536",
        ];

        Ripper.Core.Models.RipProgress? last = null;
        foreach (var l in lines)
        {
            var p = parser.ProcessLine(l);
            if (p is not null) last = p;
        }

        Assert.NotNull(last);
        Assert.Equal(100, last.CurrentTitlePercent);
        Assert.Equal(100, last.OverallPercent);
        Assert.Equal("Saving to MKV file", last.CurrentOp);
    }
}
