using Riparr.Core.Metadata;

namespace Riparr.Tests;

// Covers DiscDbImageUrlResolver: relative-path resolution and absolute-URL passthrough.
public class DiscDbImageUrlResolverTests
{
    [Fact]
    public void ResolvesRelativePath()
    {
        Assert.Equal(
            "https://thediscdb.com/images/Movie/x-2019/cover.jpg",
            DiscDbImageUrlResolver.Resolve("Movie/x-2019/cover.jpg"));
    }

    [Fact]
    public void TrimsLeadingSlash()
    {
        Assert.Equal(
            "https://thediscdb.com/images/Movie/x/cover.jpg",
            DiscDbImageUrlResolver.Resolve("/Movie/x/cover.jpg"));
    }

    [Fact]
    public void LeavesAbsoluteUrlUnchanged()
    {
        Assert.Equal(
            "https://m.media-amazon.com/i.jpg",
            DiscDbImageUrlResolver.Resolve("https://m.media-amazon.com/i.jpg"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ReturnsNullForEmpty(string? input)
    {
        Assert.Null(DiscDbImageUrlResolver.Resolve(input));
    }
}
