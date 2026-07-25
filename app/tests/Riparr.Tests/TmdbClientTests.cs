using System.Net;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Tmdb;

namespace Riparr.Tests;

public class TmdbClientTests
{
    // A canned /search/multi payload: a movie, a tv show, and a person (which must be filtered out).
    private const string MultiJson = """
    {
      "results": [
        { "id": 68734, "media_type": "movie", "title": "Argo", "release_date": "2012-10-11", "poster_path": "/argo.jpg" },
        { "id": 1399, "media_type": "tv", "name": "Game of Thrones", "first_air_date": "2011-04-17", "poster_path": "/got.jpg" },
        { "id": 500, "media_type": "person", "name": "Tom Cruise" }
      ]
    }
    """;

    private static TmdbClient ClientReturning(HttpStatusCode status, string body, string token = "tok")
    {
        var http = new HttpClient(new StubHandler(status, body));
        var opts = TestOptionsMonitor.Of(new RiparrOptions { Tmdb = new TmdbOptions { ApiReadAccessToken = token } });
        return new TmdbClient(http, opts);
    }

    [Fact]
    public async Task Maps_movie_and_tv_and_drops_person()
    {
        var client = ClientReturning(HttpStatusCode.OK, MultiJson);

        var result = await client.SearchAsync("something");

        Assert.True(result.Ok);
        Assert.Equal(2, result.Hits.Count); // person filtered out

        var movie = result.Hits[0];
        Assert.Equal("68734", movie.Id);
        Assert.Equal("Argo", movie.Title);
        Assert.Equal(2012, movie.Year);
        Assert.Equal("Movie", movie.MediaType);
        Assert.Equal("https://image.tmdb.org/t/p/w92/argo.jpg", movie.PosterUrl);

        var tv = result.Hits[1];
        Assert.Equal("1399", tv.Id);
        Assert.Equal("Game of Thrones", tv.Title);
        Assert.Equal(2011, tv.Year); // from first_air_date
        Assert.Equal("Series", tv.MediaType);
    }

    [Fact]
    public async Task Null_poster_yields_null_url()
    {
        const string json = """{ "results": [ { "id": 7, "media_type": "movie", "title": "No Poster" } ] }""";
        var client = ClientReturning(HttpStatusCode.OK, json);

        var result = await client.SearchAsync("q");

        Assert.True(result.Ok);
        var hit = Assert.Single(result.Hits);
        Assert.Null(hit.PosterUrl);
        Assert.Null(hit.Year);
    }

    [Fact]
    public async Task Not_configured_fails_without_calling_the_api()
    {
        var client = ClientReturning(HttpStatusCode.OK, MultiJson, token: "");

        Assert.False(client.IsConfigured);
        var result = await client.SearchAsync("Argo");

        Assert.False(result.Ok);
        Assert.Empty(result.Hits);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Unauthorized_returns_friendly_error()
    {
        var client = ClientReturning(HttpStatusCode.Unauthorized, "{}");

        var result = await client.SearchAsync("Argo");

        Assert.False(result.Ok);
        Assert.Contains("token", result.Error);
    }

    [Fact]
    public async Task Blank_query_returns_no_hits_without_error()
    {
        var client = ClientReturning(HttpStatusCode.OK, MultiJson);

        var result = await client.SearchAsync("   ");

        Assert.True(result.Ok);
        Assert.Empty(result.Hits);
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
