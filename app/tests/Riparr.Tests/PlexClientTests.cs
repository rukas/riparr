using System.Net;
using Riparr.Core.Configuration;
using Riparr.Core.Library;
using Riparr.Infrastructure.Plex;

namespace Riparr.Tests;

public class PlexClientTests
{
    private const string Sections = """
    { "MediaContainer": { "Directory": [
        { "key": "1", "type": "movie", "title": "Movies" },
        { "key": "2", "type": "show", "title": "TV Shows" },
        { "key": "3", "type": "artist", "title": "Music" }
    ] } }
    """;

    private const string Movies = """
    { "MediaContainer": { "totalSize": 2, "Metadata": [
        { "ratingKey": "101", "type": "movie", "title": "Heat", "year": 1995,
          "Guid": [ { "id": "imdb://tt0113277" }, { "id": "tmdb://949" } ],
          "Media": [ { "videoResolution": "1080" }, { "videoResolution": "4k" } ] },
        { "ratingKey": "102", "type": "movie", "title": "Blade Runner", "year": 1982, "editionTitle": "Final Cut",
          "Media": [ { "videoResolution": "sd" } ] }
    ] } }
    """;

    private const string Shows = """
    { "MediaContainer": { "Metadata": [
        { "ratingKey": "201", "type": "show", "title": "The Wire", "year": 2002, "childCount": 2, "leafCount": 25,
          "Guid": [ { "id": "tvdb://79126" }, { "id": "tmdb://1438" } ] }
    ] } }
    """;

    private const string Leaves = """
    { "MediaContainer": { "Metadata": [
        { "parentIndex": 1, "index": 1, "Media": [ { "videoResolution": "1080" } ] },
        { "parentIndex": 1, "index": 2, "Media": [ { "videoResolution": "1080" } ] },
        { "parentIndex": 2, "index": 1, "Media": [ { "videoResolution": "720" } ] }
    ] } }
    """;

    private static (PlexClient Client, RoutingHandler Handler) Client(string token = "secret", string baseUrl = "http://plex.test:32400/")
    {
        var handler = new RoutingHandler();
        handler.Routes["/library/sections"] = Sections;
        handler.Routes["/library/sections/1/all"] = Movies;
        handler.Routes["/library/sections/2/all"] = Shows;
        handler.Routes["/library/metadata/201/allLeaves"] = Leaves;
        var opts = TestOptionsMonitor.Of(new RiparrOptions { Plex = new PlexOptions { BaseUrl = baseUrl, Token = token } });
        return (new PlexClient(new HttpClient(handler), opts), handler);
    }

    [Fact]
    public async Task Reads_movie_and_tv_libraries_with_their_ids_and_resolutions()
    {
        var (client, handler) = Client();

        var result = await client.GetLibraryAsync();

        Assert.True(result.Ok, result.Error);
        var items = result.Value!;
        Assert.Equal(3, items.Count); // the music library is skipped

        var heat = items.Single(i => i.Title == "Heat");
        Assert.Equal(PlexItemKind.Movie, heat.Kind);
        Assert.Equal(1995, heat.Year);
        Assert.Equal("949", heat.TmdbId);
        Assert.Equal("tt0113277", heat.ImdbId);
        Assert.Equal(["1080", "4k"], heat.Versions.Select(v => v.Resolution));
        Assert.Equal("Movies", heat.Library);

        Assert.Equal("Final Cut", items.Single(i => i.Title == "Blade Runner").Edition);

        var wire = items.Single(i => i.Kind == PlexItemKind.Show);
        Assert.Equal("1438", wire.TmdbId);
        Assert.Equal("79126", wire.TvdbId);
        Assert.Equal(2, wire.SeasonCount);
        Assert.Equal(25, wire.EpisodeCount);

        // The token goes in a header (never the URL), and JSON is asked for.
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("secret", r.Headers.GetValues("X-Plex-Token").Single());
            Assert.DoesNotContain("secret", r.RequestUri!.ToString());
        });
        Assert.Contains(handler.Requests, r => r.RequestUri!.Query.Contains("includeGuids=1"));
    }

    [Fact]
    public async Task Reads_a_shows_seasons_and_resolutions()
    {
        var (client, _) = Client();

        var detail = await client.GetShowDetailAsync("201");

        Assert.NotNull(detail);
        Assert.Equal([new PlexSeason(1, 2), new PlexSeason(2, 1)], detail.Seasons);
        Assert.Equal(["1080", "720"], detail.Versions.Select(v => v.Resolution));
    }

    [Fact]
    public async Task A_rejected_token_asks_to_sign_in_again()
    {
        var (client, handler) = Client();
        handler.Status = HttpStatusCode.Unauthorized;

        var result = await client.GetLibraryAsync();

        Assert.False(result.Ok);
        Assert.Contains("Sign in with Plex", result.Error);
    }

    [Fact]
    public async Task Without_an_address_or_token_nothing_is_sent()
    {
        var (client, handler) = Client(token: "");

        var result = await client.GetLibraryAsync();

        Assert.False(client.IsConfigured);
        Assert.False(result.Ok);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_unreachable_server_is_an_error_not_an_exception()
    {
        var (client, handler) = Client();
        handler.Throw = true;

        var result = await client.GetLibraryAsync();

        Assert.False(result.Ok);
        Assert.Contains("Couldn't reach Plex", result.Error);
    }

    [Fact]
    public async Task The_index_finds_by_tmdb_id_and_by_title()
    {
        var (client, _) = Client();
        var index = new PlexLibraryIndex(client, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlexLibraryIndex>.Instance);

        Assert.Null(await index.RefreshAsync());

        Assert.Equal("Heat", Assert.Single(index.FindByTmdb("949")).Title);
        Assert.Equal(2, index.MovieCount);
        Assert.Equal(1, index.ShowCount);
        Assert.Equal("The Wire", Assert.Single(index.Search("wire", null)).Title);
        Assert.Empty(index.Search("heat", 2010)); // the year has to agree
        Assert.Single(index.Search("heat", 1996)); // …within one
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_last_good_copy()
    {
        var (client, handler) = Client();
        var index = new PlexLibraryIndex(client, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlexLibraryIndex>.Instance);
        await index.RefreshAsync();

        handler.Throw = true;
        var error = await index.RefreshAsync();

        Assert.NotNull(error);
        Assert.Equal(error, index.LastError);
        Assert.Single(index.FindByTmdb("949"));
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Routes { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Throw) throw new HttpRequestException("connection refused");
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            return Task.FromResult(Routes.TryGetValue(request.RequestUri!.AbsolutePath, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
