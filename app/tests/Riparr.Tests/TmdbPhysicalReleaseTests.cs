using System.Net;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Tmdb;

namespace Riparr.Tests;

public class TmdbPhysicalReleaseTests
{
    // Trimmed from /movie/41513/release_dates (The Smurfs, 2011): theatrical, digital and physical entries.
    private const string Json = """
    {
      "id": 41513,
      "results": [
        { "iso_3166_1": "US", "release_dates": [
            { "certification": "PG", "note": "", "release_date": "2011-07-29T00:00:00.000Z", "type": 3 },
            { "certification": "PG", "note": "Holiday Edition", "release_date": "2011-12-02T00:00:00.000Z", "type": 5 },
            { "certification": "PG", "note": "", "release_date": "2011-11-22T00:00:00.000Z", "type": 4 } ] },
        { "iso_3166_1": "GB", "release_dates": [
            { "certification": "U", "note": "", "release_date": "2011-12-05T00:00:00.000Z", "type": 5 },
            { "certification": "U", "note": "", "release_date": "bad", "type": 5 } ] },
        { "iso_3166_1": "DE", "release_dates": [
            { "certification": "0", "note": "", "release_date": "2011-08-04T00:00:00.000Z", "type": 3 } ] }
      ]
    }
    """;

    private static TmdbClient Client(HttpStatusCode status, string body, string token = "tok") =>
        new(new HttpClient(new StubHandler(status, body)),
            TestOptionsMonitor.Of(new RiparrOptions { Tmdb = new TmdbOptions { ApiReadAccessToken = token } }));

    [Fact]
    public async Task Keeps_only_physical_releases_with_dates()
    {
        var releases = await Client(HttpStatusCode.OK, Json).GetPhysicalReleasesAsync("41513");

        Assert.NotNull(releases);
        Assert.Equal(
            [new TmdbPhysicalRelease("US", new DateOnly(2011, 12, 2), "Holiday Edition"), new TmdbPhysicalRelease("GB", new DateOnly(2011, 12, 5), null)],
            releases);
    }

    [Fact]
    public async Task Null_without_token_bad_id_or_failure()
    {
        Assert.Null(await Client(HttpStatusCode.OK, Json, token: "").GetPhysicalReleasesAsync("41513"));
        Assert.Null(await Client(HttpStatusCode.OK, Json).GetPhysicalReleasesAsync("abc"));
        Assert.Null(await Client(HttpStatusCode.NotFound, "{}").GetPhysicalReleasesAsync("41513"));
    }

    [Fact]
    public async Task Empty_when_tmdb_lists_none()
    {
        var releases = await Client(HttpStatusCode.OK, """{ "id": 1, "results": [] }""").GetPhysicalReleasesAsync("1");
        Assert.NotNull(releases);
        Assert.Empty(releases);
    }

    private static readonly TmdbPhysicalRelease Us1 = new("US", new DateOnly(2011, 12, 2), null);
    private static readonly TmdbPhysicalRelease Us2 = new("US", new DateOnly(2021, 6, 1), "10th Anniversary");
    private static readonly TmdbPhysicalRelease Gb = new("GB", new DateOnly(2011, 12, 5), null);
    private static readonly TmdbPhysicalRelease Fr = new("FR", new DateOnly(2011, 11, 30), null);

    [Theory]
    [InlineData("en-gb", "GB")]   // the locale's country
    [InlineData("en_GB", "GB")]
    [InlineData("de-de", "US")]   // no German entry: the US
    [InlineData(null, "US")]
    [InlineData("en", "US")]
    public void Picks_the_locale_country_then_the_us(string? locale, string country) =>
        Assert.Equal(country, TmdbPhysicalReleases.Pick([Us2, Fr, Gb, Us1], locale)!.Country);

    [Fact]
    public void Picks_the_earliest_in_a_country() =>
        Assert.Equal(Us1, TmdbPhysicalReleases.Pick([Us2, Us1], "en-us"));

    [Fact]
    public void Falls_back_to_the_earliest_anywhere()
    {
        Assert.Equal(Fr, TmdbPhysicalReleases.Pick([Gb, Fr], "de-de"));
        Assert.Null(TmdbPhysicalReleases.Pick([], "en-us"));
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
