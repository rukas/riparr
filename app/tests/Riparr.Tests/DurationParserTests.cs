using Riparr.Core.Util;

namespace Riparr.Tests;

// Ports the Get-DurationSeconds cases from Tests/Test-UnitHelpers.ps1.
public class DurationParserTests
{
    [Theory]
    [InlineData("1:23:45", 5025)]   // H:MM:SS
    [InlineData("01:30:00", 5400)]  // HH:MM:SS
    [InlineData("45:30", 2730)]     // MM:SS
    [InlineData("5430", 5430)]      // plain seconds
    public void ParsesValidDurations(string input, int expected)
    {
        Assert.Equal(expected, DurationParser.ToSeconds(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("garbage")]
    public void ReturnsNullForEmptyOrInvalid(string? input)
    {
        Assert.Null(DurationParser.ToSeconds(input));
    }

    [Fact]
    public void TrimsWhitespaceAndAllowsFractionalSeconds()
    {
        Assert.Equal(5025, DurationParser.ToSeconds("  1:23:45  "));
        Assert.Equal(5025, DurationParser.ToSeconds("1:23:45.678"));
    }
}
