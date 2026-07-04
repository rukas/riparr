using Riparr.Core.Contribution;

namespace Riparr.Tests;

// ContributionLogTarget.TryParse: accept the various things a user might paste back from TheDiscDB
// (the logs URL, the contribution/identify page URL, or bare ids) and reject junk.
public class ContributionLogTargetTests
{
    [Theory]
    [InlineData("https://thediscdb.com/api/contribute/abc123/discs/def456/logs", "abc123", "def456")]
    [InlineData("/api/contribute/abc123/discs/def456/logs", "abc123", "def456")]
    [InlineData("https://thediscdb.com/contribution/abc123/discs/def456/identify", "abc123", "def456")]
    [InlineData("https://thediscdb.com/contribution/abc123/discs/def456/logs/error", "abc123", "def456")]
    [InlineData("abc123 def456", "abc123", "def456")]
    [InlineData("  abc123,def456  ", "abc123", "def456")]
    public void ParsesUrlsAndBareIds(string input, string cid, string did)
    {
        Assert.True(ContributionLogTarget.TryParse(input, out var target));
        Assert.Equal(cid, target.ContributionId);
        Assert.Equal(did, target.DiscId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("https://thediscdb.com/contribute")]      // no disc segment
    [InlineData("just-one-token")]
    [InlineData("a b c")]                                  // ambiguous: not exactly two ids
    [InlineData("/some/other/path")]
    public void RejectsUnparseableInput(string? input)
    {
        Assert.False(ContributionLogTarget.TryParse(input, out _));
    }

    [Fact]
    public void BuildsAbsoluteLogsAndErrorUrlsTrimmingBaseSlash()
    {
        var target = new ContributionLogTarget("c1", "d1");
        Assert.Equal("https://thediscdb.com/api/contribute/c1/discs/d1/logs", target.LogsUrl("https://thediscdb.com/"));
        Assert.Equal("https://thediscdb.com/api/contribute/c1/discs/d1/logs/error", target.LogsErrorUrl("https://thediscdb.com"));
    }
}
