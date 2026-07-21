using System.Text;
using Riparr.Core.Metadata;

namespace Riparr.Tests;

// Covers DataUri.TryDecodeBase64: the inline-cover path the rip worker uses to write front.jpg from a
// user-uploaded image, and its rejection of the http(s)/plain-text cases that fall back to a download.
public class DataUriTests
{
    [Fact]
    public void DecodesBase64ImageDataUri()
    {
        var payload = Encoding.ASCII.GetBytes("hello-cover"); // stand-in for JPEG bytes
        var uri = $"data:image/jpeg;base64,{Convert.ToBase64String(payload)}";

        Assert.True(DataUri.TryDecodeBase64(uri, out var bytes));
        Assert.Equal(payload, bytes);
    }

    [Theory]
    [InlineData("data:image/jpeg;base64,{0}", "image/jpeg")]
    [InlineData("data:image/png;base64,{0}", "image/png")]
    [InlineData("data:;base64,{0}", "application/octet-stream")]   // no declared type → default
    public void SurfacesDeclaredMediaType(string template, string expected)
    {
        var uri = string.Format(template, Convert.ToBase64String(Encoding.ASCII.GetBytes("x")));

        Assert.True(DataUri.TryDecodeBase64(uri, out _, out var mediaType));
        Assert.Equal(expected, mediaType);
    }

    [Theory]
    [InlineData("https://m.media-amazon.com/images/I/abc.jpg")]   // normal URL → download instead
    [InlineData("http://thediscdb.com/images/Movie/x/cover.jpg")]
    [InlineData("data:image/png,not-base64-plain-text")]          // data URI but not base64
    [InlineData("")]
    [InlineData(null)]
    public void ReturnsFalseForNonInlineCovers(string? uri)
    {
        Assert.False(DataUri.TryDecodeBase64(uri, out var bytes));
        Assert.Empty(bytes);
    }

    [Fact]
    public void ReturnsFalseForMalformedBase64()
    {
        // Declares base64 but the payload isn't valid base64 — treat as a miss rather than throwing.
        Assert.False(DataUri.TryDecodeBase64("data:image/jpeg;base64,@@not-base64@@", out var bytes));
        Assert.Empty(bytes);
    }
}
