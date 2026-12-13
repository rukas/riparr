using Riparr.Core.Releases;

namespace Riparr.Tests;

public class AmazonListingTests
{
    [Theory]
    [InlineData("B01FDW2SJE", "B01FDW2SJE")]
    [InlineData(" b01fdw2sje ", "B01FDW2SJE")]
    [InlineData("https://www.amazon.com/dp/B01FDW2SJE", "B01FDW2SJE")]
    [InlineData("https://www.amazon.com/10-Cloverfield-Lane-Blu-ray-Goodman/dp/B01FDW2SJE/ref=sr_1_1?keywords=032429244482", "B01FDW2SJE")]
    [InlineData("https://www.amazon.co.uk/gp/product/B01FDW2SJE?th=1", "B01FDW2SJE")]
    [InlineData("https://www.amazon.de/gp/aw/d/B01FDW2SJE", "B01FDW2SJE")]
    [InlineData("amazon.com/dp/B01FDW2SJE", "B01FDW2SJE")]
    [InlineData("https://smile.amazon.com/dp/B01FDW2SJE#customerReviews", "B01FDW2SJE")]
    public void ReadsTheAsinFromAnAsinOrAProductLink(string input, string expected)
    {
        Assert.True(AmazonListing.TryParseAsin(input, out var asin));
        Assert.Equal(expected, asin);
    }

    [Theory]
    [InlineData("")]
    [InlineData("B01FDW2SJ")]
    [InlineData("https://www.amazon.com/s?k=032429244482")]
    [InlineData("https://www.example.com/dp/B01FDW2SJE")]
    [InlineData("https://www.notamazon.com/dp/B01FDW2SJE")]
    [InlineData("not an asin")]
    public void RejectsWhatIsNotAnAsin(string input) => Assert.False(AmazonListing.TryParseAsin(input, out _));

    [Theory]
    [InlineData("https://www.amazon.com/dp/B01FDW2SJE?th=1", "B01FDW2SJE")]
    [InlineData("b01fdw2sje", "B01FDW2SJE")]
    [InlineData("  typed something else  ", "typed something else")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void TheAsinBoxKeepsJustTheAsin(string? input, string? expected) =>
        Assert.Equal(expected, AmazonListing.NormalizeAsinInput(input));

    [Theory]
    [InlineData("June 14, 2016")]
    [InlineData("Jun 14, 2016")]
    [InlineData("14 Jun. 2016")]
    [InlineData("14 June 2016")]
    [InlineData("14. Juni 2016")]
    [InlineData("14 juin 2016")]
    [InlineData("2016/6/14")]
    [InlineData("2016-06-14")]
    [InlineData("‎June 14, 2016‏")]
    public void ReadsAmazonsReleaseDates(string text)
    {
        Assert.True(AmazonListing.TryParseReleaseDate(text, out var date));
        Assert.Equal(new DateOnly(2016, 6, 14), date);
    }

    [Fact]
    public void ReadsSeptemberAbbreviatedTheBritishWay()
    {
        Assert.True(AmazonListing.TryParseReleaseDate("3 Sept. 2019", out var date));
        Assert.Equal(new DateOnly(2019, 9, 3), date);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Blu-ray")]
    [InlineData("sometime soon")]
    public void RejectsWhatIsNotADate(string text) => Assert.False(AmazonListing.TryParseReleaseDate(text, out _));

    [Theory]
    [InlineData("https://m.media-amazon.com/images/I/81abc123.jpg", true)]
    [InlineData("https://images-na.ssl-images-amazon.com/images/I/81abc123.jpg", true)]
    [InlineData("https://images-eu.ssl-images-amazon.com/images/I/81abc123.jpg", true)]
    [InlineData("http://m.media-amazon.com/images/I/81abc123.jpg", false)]
    [InlineData("https://m.media-amazon.com:8443/images/I/81abc123.jpg", false)]
    [InlineData("https://media-amazon.com.evil.example/images/I/81abc123.jpg", false)]
    [InlineData("https://192.168.1.1/admin", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData(null, false)]
    public void OnlyAmazonsImageServersCount(string? url, bool expected) =>
        Assert.Equal(expected, AmazonListing.IsAmazonImageUrl(url));
}
