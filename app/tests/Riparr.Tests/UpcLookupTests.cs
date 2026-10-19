using System.Net;
using Microsoft.Data.Sqlite;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;
using Riparr.Infrastructure.Library;

namespace Riparr.Tests;

// Shop-listing titles and wish-list lines taken apart.
public class TitleHintsTests
{
    [Theory]
    [InlineData("Dune: Part Two (4K Ultra HD + Blu-ray + Digital)", "Dune: Part Two", "4K UHD + Blu-ray")]
    [InlineData("Blade Blade Ii & Blade Trinity Blu-ray + Slipcover Trilogy (3 Movies)", "Blade Blade Ii & Blade Trinity", "Blu-ray")]
    [InlineData("NEW SEALED Heat Blu-ray Widescreen", "Heat", "Blu-ray")]
    [InlineData("The Matrix [DVD] Widescreen Special Edition", "The Matrix", "DVD")]
    [InlineData("Oppenheimer 4K Ultra HD Blu-ray", "Oppenheimer", "4K UHD")]
    [InlineData("Interstellar (Blu-ray + DVD + Digital Copy) BRAND NEW", "Interstellar", "Blu-ray + DVD")]
    [InlineData("The New World (DVD, 2006)", "The New World", "DVD")]
    public void Listing_titles_lose_their_noise(string listing, string title, string releaseTitle)
    {
        var hints = TitleHints.Parse(listing);

        Assert.Equal(title, hints.Title);
        Assert.Equal(releaseTitle, hints.ReleaseTitle);
    }

    [Fact]
    public void A_bracketed_year_is_read_and_a_title_number_is_kept()
    {
        Assert.Equal(2006, TitleHints.Parse("The New World (2006) DVD").Year);
        var heat = TitleHints.Parse("Heat (1995) Blu-ray");
        Assert.Equal("Heat", heat.Title);
        Assert.Equal(1995, heat.Year);

        var runner = TitleHints.Parse("Blade Runner 2049 Blu-ray");
        Assert.Equal("Blade Runner 2049", runner.Title);
        Assert.Null(runner.Year);

        var trailing = TitleHints.Parse("Heat 1995");
        Assert.Equal("Heat", trailing.Title);
        Assert.Equal(1995, trailing.Year);
    }

    [Theory]
    [InlineData("Breaking Bad S3", "Breaking Bad", new[] { 3 })]
    [InlineData("Breaking Bad: The Complete Third Season (Blu-ray)", "Breaking Bad", new[] { 3 })]
    [InlineData("The Sopranos Seasons 1-3", "The Sopranos", new[] { 1, 2, 3 })]
    [InlineData("Lost S2-S4", "Lost", new[] { 2, 3, 4 })]
    [InlineData("Fargo Season One DVD", "Fargo", new[] { 1 })]
    [InlineData("Seinfeld Seasons 1 & 2", "Seinfeld", new[] { 1, 2 })]
    public void Seasons_are_read(string text, string title, int[] seasons)
    {
        var hints = TitleHints.Parse(text);

        Assert.Equal(title, hints.Title);
        Assert.Equal(seasons, hints.Seasons);
        Assert.False(hints.AllSeasons);
    }

    [Theory]
    [InlineData("The Wire all seasons")]
    [InlineData("The Wire: The Complete Series (Blu-ray)")]
    public void Whole_series_is_read(string text)
    {
        var hints = TitleHints.Parse(text);

        Assert.Equal("The Wire", hints.Title);
        Assert.True(hints.AllSeasons);
        Assert.Equal("The Complete Series", hints.ReleaseTitle);
    }

    [Fact]
    public void A_season_with_a_format_reads_like_TheDiscDB()
    {
        Assert.Equal("Season 3 Blu-ray", TitleHints.Parse("Breaking Bad Season 3 Blu-ray").ReleaseTitle);
        Assert.Null(TitleHints.Parse("Breaking Bad Season 3").ReleaseTitle);
    }

    [Fact]
    public void Format_first_still_finds_the_title()
    {
        var hints = TitleHints.Parse("4K Dune");

        Assert.Equal("Dune", hints.Title);
        Assert.Equal(MediaFormats.Uhd, hints.BestRank);
    }
}

// UPCitemdb over recorded responses (see Fixtures/UpcItemDb/README.md), with its SQLite cache.
public class UpcItemDbClientTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 19, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "UpcItemDb", name));

    private (UpcItemDbClient Client, Handler Handler) Client(string apiKey = "")
    {
        var handler = new Handler();
        var opts = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir, UpcItemDb = new UpcItemDbOptions { ApiKey = apiKey } });
        return (new UpcItemDbClient(new HttpClient(handler), opts, null, _clock), handler);
    }

    [Fact]
    public async Task A_hit_gives_the_listing_title_brand_and_cleaned_hints()
    {
        var (client, handler) = Client();
        handler.Reply(HttpStatusCode.OK, Fixture("found.json"));

        var result = await client.LookupAsync("883929521821");

        Assert.Equal(UpcLookupStatus.Found, result.Status);
        Assert.Equal("Blade Blade Ii & Blade Trinity Blu-ray + Slipcover Trilogy (3 Movies)", result.Title);
        Assert.Equal("Marvel", result.Brand);
        Assert.Null(result.ImageUrl);
        Assert.Equal("Blade Blade Ii & Blade Trinity", result.Hints!.Title);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.upcitemdb.com/prod/trial/lookup?upc=883929521821", request.RequestUri!.ToString());
        Assert.False(request.Headers.Contains("user_key"));
    }

    [Fact]
    public async Task Hits_and_misses_are_cached_per_upc_in_any_form()
    {
        var (client, handler) = Client();
        handler.Reply(HttpStatusCode.OK, Fixture("found.json"));
        handler.Reply(HttpStatusCode.OK, Fixture("empty.json"));

        Assert.Equal(UpcLookupStatus.Found, (await client.LookupAsync("883929521821")).Status);
        Assert.Equal(UpcLookupStatus.Found, (await client.LookupAsync("0883929521821")).Status); // EAN form of the same UPC
        Assert.Equal(UpcLookupStatus.NotFound, (await client.LookupAsync("025192073021")).Status);
        Assert.Equal(UpcLookupStatus.NotFound, (await client.LookupAsync("025192073021")).Status);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task The_cache_survives_a_restart_and_misses_expire()
    {
        var (first, handler) = Client();
        handler.Reply(HttpStatusCode.OK, Fixture("empty.json"));
        await first.LookupAsync("025192073021");

        var (second, again) = Client();
        Assert.Equal(UpcLookupStatus.NotFound, (await second.LookupAsync("025192073021")).Status);
        Assert.Empty(again.Requests);

        _clock.Advance(UpcItemDbClient.MissLifetime + TimeSpan.FromDays(1));
        again.Reply(HttpStatusCode.OK, Fixture("found.json"));
        Assert.Equal(UpcLookupStatus.Found, (await second.LookupAsync("025192073021")).Status);
    }

    [Fact]
    public async Task An_invalid_upc_is_a_cached_miss()
    {
        var (client, handler) = Client();
        handler.Reply(HttpStatusCode.BadRequest, Fixture("invalid.json"));

        Assert.Equal(UpcLookupStatus.NotFound, (await client.LookupAsync("883929521827")).Status);
        Assert.Equal(UpcLookupStatus.NotFound, (await client.LookupAsync("883929521827")).Status);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("too_fast.json", "slow down")]
    [InlineData("exceed_limit.json", "daily lookup limit")]
    public async Task A_rate_limit_is_unavailable_uncached_and_holds_further_calls(string fixture, string message)
    {
        var (client, handler) = Client();
        handler.Reply(HttpStatusCode.TooManyRequests, Fixture(fixture), resetAt: _clock.GetUtcNow().AddMinutes(30));

        var result = await client.LookupAsync("883929521821");
        Assert.Equal(UpcLookupStatus.Unavailable, result.Status);
        Assert.Contains(message, result.Error);

        // Held until the reset: no request goes out, and nothing was cached.
        Assert.Equal(UpcLookupStatus.Unavailable, (await client.LookupAsync("025192073021")).Status);
        Assert.Single(handler.Requests);

        _clock.Advance(TimeSpan.FromMinutes(31));
        handler.Reply(HttpStatusCode.OK, Fixture("found.json"));
        Assert.Equal(UpcLookupStatus.Found, (await client.LookupAsync("883929521821")).Status);
    }

    [Fact]
    public async Task A_network_failure_is_unavailable_and_not_cached()
    {
        var (client, handler) = Client();
        handler.Throw = true;

        Assert.Equal(UpcLookupStatus.Unavailable, (await client.LookupAsync("883929521821")).Status);

        handler.Throw = false;
        handler.Reply(HttpStatusCode.OK, Fixture("found.json"));
        Assert.Equal(UpcLookupStatus.Found, (await client.LookupAsync("883929521821")).Status);
    }

    [Fact]
    public async Task A_key_switches_to_the_paid_endpoint_with_its_headers()
    {
        var (client, handler) = Client(apiKey: "abc123");
        handler.Reply(HttpStatusCode.OK, Fixture("found.json"));

        await client.LookupAsync("883929521821");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.upcitemdb.com/prod/v1/lookup?upc=883929521821", request.RequestUri!.ToString());
        Assert.Equal("abc123", request.Headers.GetValues("user_key").Single());
        Assert.Equal("3scale", request.Headers.GetValues("key_type").Single());
    }

    [Fact]
    public async Task A_rejected_key_is_unavailable()
    {
        var (client, handler) = Client(apiKey: "bad");
        handler.Reply(HttpStatusCode.Unauthorized, """{"code":"INVALID_KEY"}""");

        var result = await client.LookupAsync("883929521821");

        Assert.Equal(UpcLookupStatus.Unavailable, result.Status);
        Assert.Contains("API key", result.Error);
    }

    [Fact]
    public void Garbage_is_unavailable_not_a_crash() =>
        Assert.Equal(UpcLookupStatus.Unavailable, UpcItemDbClient.Parse("<html>").Status);

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _replies = new();
        public List<HttpRequestMessage> Requests { get; } = [];
        public bool Throw { get; set; }

        public void Reply(HttpStatusCode status, string body, DateTimeOffset? resetAt = null)
        {
            var resp = new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (resetAt is { } at) resp.Headers.Add("X-RateLimit-Reset", at.ToUnixTimeSeconds().ToString());
            _replies.Enqueue(resp);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Throw) throw new HttpRequestException("connection refused");
            return Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
