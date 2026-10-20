using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Library;
using Riparr.Infrastructure.Plex;
using Riparr.Infrastructure.Releases;
using static Riparr.Tests.LibrarySearchServiceTests;

namespace Riparr.Tests;

// The Plex Watchlist client over Discover-shaped answers (see Fixtures/PlexWatchlist/README.md).
public class PlexWatchlistClientTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PlexWatchlist", name));

    internal static (PlexWatchlistClient Client, Routes Handler) Client(string account = "acct", string server = "srv")
    {
        var handler = new Routes();
        handler.Map["/library/sections/watchlist/all"] = Fixture("watchlist.json");
        handler.Map["/library/metadata/60a5f3b2c1e0a4002c4f7d11"] = Fixture("metadata-short.json");
        var opts = TestOptionsMonitor.Of(new RiparrOptions { Plex = new PlexOptions { AccountToken = account, Token = server } });
        return (new PlexWatchlistClient(new HttpClient(handler), opts), handler);
    }

    [Fact]
    public async Task Reads_movies_and_shows_with_their_tmdb_ids()
    {
        var (client, handler) = Client();

        var result = await client.GetWatchlistAsync();

        Assert.True(result.Ok);
        Assert.Equal(3, result.Value!.Count);
        var dune = result.Value[0];
        Assert.Equal(("Dune", 2021, "438631", PlexItemKind.Movie), (dune.Title, dune.Year, dune.TmdbId, dune.Kind));
        Assert.Equal("https://metadata-static.plex.tv/4/gracenote/dune.jpg", dune.PosterUrl);
        Assert.Equal(PlexItemKind.Show, result.Value[1].Kind);
        Assert.Equal("1438", result.Value[1].TmdbId);
        // No Guid list on the third: its own page was asked, and it has no TMDB id either.
        Assert.Null(result.Value[2].TmdbId);
        Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath == "/library/metadata/60a5f3b2c1e0a4002c4f7d11");

        var first = handler.Requests[0];
        Assert.Equal("acct", first.Headers.GetValues("X-Plex-Token").Single());
        Assert.StartsWith("https://discover.provider.plex.tv/library/sections/watchlist/all?includeGuids=1", first.RequestUri!.ToString());
    }

    [Fact]
    public async Task Falls_back_to_the_server_token_for_older_sign_ins()
    {
        var (client, handler) = Client(account: "");

        await client.GetWatchlistAsync();

        Assert.Equal("srv", handler.Requests[0].Headers.GetValues("X-Plex-Token").Single());
    }

    [Fact]
    public async Task A_lapsed_sign_in_or_a_changed_shape_is_a_message()
    {
        var (client, handler) = Client();
        handler.Status = HttpStatusCode.Unauthorized;
        var lapsed = await client.GetWatchlistAsync();
        Assert.False(lapsed.Ok);
        Assert.Contains("Sign in with Plex again", lapsed.Error);

        handler.Status = HttpStatusCode.OK;
        handler.Map["/library/sections/watchlist/all"] = """{ "items": [] }""";
        var changed = await client.GetWatchlistAsync();
        Assert.False(changed.Ok);
        Assert.Contains("changed shape", changed.Error);

        handler.Throw = true;
        Assert.False((await client.GetWatchlistAsync()).Ok);
    }

    [Fact]
    public async Task Removal_puts_to_the_discover_action()
    {
        var (client, handler) = Client();

        Assert.Null(await client.RemoveAsync("5d776be17a53e9001e732ab9"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("https://discover.provider.plex.tv/actions/removeFromWatchlist?ratingKey=5d776be17a53e9001e732ab9", request.RequestUri!.ToString());
    }

    internal sealed class Routes : HttpMessageHandler
    {
        public Dictionary<string, string> Map { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Throw) throw new HttpRequestException("plex.tv unreachable");
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            if (request.Method == HttpMethod.Put) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            return Task.FromResult(Map.TryGetValue(request.RequestUri!.AbsolutePath, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}

// The wish list end to end: a real release store and wish-list store, a fake Plex library, the Watchlist over fixtures,
// and the library search on top.
public class WishListServiceTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
    private readonly FakePlex _plex = new();
    private readonly FakeDiscDb _discDb = new();
    private readonly FakeTmdb _tmdb = new();
    private readonly FakeUpc _upc = new();
    private readonly RiparrOptions _options;
    private readonly SqliteReleaseStore _releases;
    private readonly PlexLibraryIndex _index;
    private readonly PlexWatchlist _watchlist;
    private readonly PlexWatchlistClientTests.Routes _plexTv;
    private readonly WishListService _wishes;
    private readonly LibrarySearchService _search;

    public WishListServiceTests()
    {
        _options = new RiparrOptions { DataPath = _dataDir, Plex = new PlexOptions { AccountToken = "acct" } };
        var opts = TestOptionsMonitor.Of(_options);
        _releases = new SqliteReleaseStore(opts, NullLogger<SqliteReleaseStore>.Instance);
        _index = new PlexLibraryIndex(_plex, NullLogger<PlexLibraryIndex>.Instance);
        var (client, routes) = PlexWatchlistClientTests.Client();
        _plexTv = routes;
        var watchClient = new PlexWatchlistClient(new HttpClient(routes), opts);
        _watchlist = new PlexWatchlist(watchClient, _tmdb, opts, NullLogger<PlexWatchlist>.Instance);
        _wishes = new WishListService(new SqliteWishListStore(opts), _releases, _index, _watchlist, watchClient, _tmdb, opts,
            NullLogger<WishListService>.Instance);
        _search = new LibrarySearchService(_releases, _discDb, _index, NullLogger<LibrarySearchService>.Instance, _upc, _wishes);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private static Release Ripped(string title, int year, string tmdb, string format, string mediaType = "Movie", params int[] seasons) => new()
    {
        MediaTitle = title,
        Year = year,
        TmdbId = tmdb,
        MediaType = mediaType,
        MediaFolder = title,
        Discs =
        [
            new ReleaseDisc
            {
                DiscNumber = 1,
                Format = format,
                RipState = RipDiscState.Ripped,
                ContentHash = Guid.NewGuid().ToString("N"),
                Titles = seasons.Select((s, i) => new ReleaseTitle { Index = i, Type = "Episode", Season = s, Episode = 1 }).ToList(),
            },
        ],
    };

    private static PlexItem PlexMovie(string title, int year, string tmdb, string resolution) =>
        new("k-" + tmdb, PlexItemKind.Movie, title, year, tmdb, null, null, null, [new PlexVersion(resolution)], null, null, "Movies");

    [Fact]
    public async Task Whole_series_is_expanded_from_tmdb_minus_owned_seasons()
    {
        _tmdb.Seasons["1438"] = [0, 1, 2, 3, 4, 5];
        await _releases.UpsertAsync(Ripped("The Wire", 2002, "1438", "Blu-ray", "Series", 1, 2));

        var item = await _wishes.AddAsync(new WishItem { MediaType = "Series", TmdbId = "1438", Title = "The Wire", WholeSeries = true });

        Assert.Equal([3, 4, 5], item.Seasons);
    }

    [Fact]
    public async Task Adding_a_listed_title_again_merges_seasons()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Series", TmdbId = "1396", Title = "Breaking Bad", Seasons = [3] });
        await _wishes.AddAsync(new WishItem { MediaType = "Series", TmdbId = "1396", Title = "Breaking Bad", Seasons = [4], Note = "Steelbook" });

        var entry = Assert.Single(await _wishes.GetEntriesAsync());
        Assert.Equal([3, 4], entry.Item.Seasons);
        Assert.Equal("Steelbook", entry.Item.Note);
    }

    [Fact]
    public async Task Entries_tick_off_when_the_item_shows_up_in_plex_or_riparr()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Movie", TmdbId = "949", Title = "Heat", Year = 1995 });
        await _wishes.AddAsync(new WishItem { MediaType = "Movie", TmdbId = "438631", Title = "Dune", Year = 2021, Format = WishFormat.UhdOnly });
        await _wishes.AddAsync(new WishItem { MediaType = "Series", TmdbId = "1438", Title = "The Wire", Seasons = [2, 3] });
        Assert.Equal(0, await _wishes.TickAsync());

        _plex.Items = [PlexMovie("Heat", 1995, "949", "1080"), PlexMovie("Dune", 2021, "438631", "1080")];
        await _index.RefreshAsync();
        await _releases.UpsertAsync(Ripped("The Wire", 2002, "1438", "Blu-ray", "Series", 2));

        Assert.Equal(2, await _wishes.TickAsync());
        var entries = await _wishes.GetEntriesAsync();
        Assert.False(entries.Single(e => e.Item.Title == "Heat").Item.IsOpen);
        Assert.True(entries.Single(e => e.Item.Title == "Dune").Item.IsOpen); // 1080p in Plex, 4K wanted
        var wire = entries.Single(e => e.Item.Title == "The Wire").Item;
        Assert.True(wire.IsOpen);
        Assert.Equal([2], wire.SeasonsGot.Keys);
    }

    [Fact]
    public async Task A_scanned_but_unripped_release_doesnt_tick_anything_off()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Movie", TmdbId = "949", Title = "Heat", Year = 1995 });
        var scanned = Ripped("Heat", 1995, "949", "Blu-ray");
        scanned.Discs[0].RipState = RipDiscState.NotRipped;
        await _releases.UpsertAsync(scanned);

        Assert.Equal(0, await _wishes.TickAsync());
    }

    [Fact]
    public async Task Plex_watchlist_items_show_with_overrides_that_survive_a_refresh()
    {
        _options.WishList.UsePlexWatchlist = true;
        _tmdb.Seasons["1438"] = [1, 2, 3, 4, 5];
        Assert.Null(await _watchlist.RefreshAsync());

        var entries = await _wishes.GetEntriesAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(WishOrigin.Plex, e.Origin));
        Assert.Single(_watchlist.Unmatched);

        var wire = entries.Single(e => e.Item.IsSeries);
        Assert.Equal([1, 2, 3, 4, 5], wire.Item.Seasons);
        await _wishes.UpdateAsync(wire, i => { i.Seasons = [4, 5]; i.Note = "Want the slipcover"; });

        Assert.Null(await _watchlist.RefreshAsync());
        var after = (await _wishes.GetEntriesAsync()).Single(e => e.Item.IsSeries);
        Assert.Equal(WishOrigin.PlexEdited, after.Origin);
        Assert.Equal([4, 5], after.Item.Seasons);
        Assert.Equal("Want the slipcover", after.Item.Note);
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_cached_watchlist_even_after_a_restart()
    {
        _options.WishList.UsePlexWatchlist = true;
        Assert.Null(await _watchlist.RefreshAsync());

        _plexTv.Throw = true;
        var restarted = new PlexWatchlist(new PlexWatchlistClient(new HttpClient(_plexTv), TestOptionsMonitor.Of(_options)), _tmdb,
            TestOptionsMonitor.Of(_options), NullLogger<PlexWatchlist>.Instance);
        Assert.NotNull(await restarted.RefreshAsync());

        Assert.NotNull(restarted.LastError);
        Assert.NotNull(restarted.RefreshedAt);
        Assert.Equal(2, restarted.Items.Count);
    }

    [Fact]
    public async Task The_watchlist_is_ignored_while_the_setting_is_off()
    {
        Assert.Null(await _watchlist.RefreshAsync());

        Assert.Empty(_plexTv.Requests);
        Assert.Empty(await _wishes.GetEntriesAsync());
    }

    [Fact]
    public async Task Got_plex_items_are_removed_from_the_watchlist_only_when_asked()
    {
        _options.WishList.UsePlexWatchlist = true;
        await _watchlist.RefreshAsync();
        _plex.Items = [PlexMovie("Dune", 2021, "438631", "4k")];
        await _index.RefreshAsync();

        Assert.Equal(1, await _wishes.TickAsync());
        Assert.DoesNotContain(_plexTv.Requests, r => r.Method == HttpMethod.Put);
        var dune = (await _wishes.GetEntriesAsync()).Single(e => !e.Item.IsSeries);
        Assert.False(dune.Item.IsOpen);
        Assert.Equal(WishOrigin.PlexEdited, dune.Origin); // the tick is a local override

        // With removal on, the next one to tick off goes.
        _options.WishList.RemoveFromPlexWatchlistWhenOwned = true;
        await _wishes.UndoGotAsync(dune);
        await _wishes.UpdateAsync((await _wishes.GetEntriesAsync()).Single(e => !e.Item.IsSeries), i => i.NoAutoTick = false);
        Assert.Equal(1, await _wishes.TickAsync());
        var put = Assert.Single(_plexTv.Requests, r => r.Method == HttpMethod.Put);
        Assert.Contains("ratingKey=5d776be17a53e9001e732ab9", put.RequestUri!.Query);
        Assert.DoesNotContain(_watchlist.All, w => w.TmdbId == "438631");
    }

    // ---- Search verdicts ----

    [Fact]
    public async Task A_title_search_finds_a_wanted_title_that_isnt_owned()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Movie", TmdbId = "438631", Title = "Dune", Year = 2021, Note = "Steelbook", MaxPrice = 15 });

        var result = await _search.SearchAsync("dune");

        var hit = Assert.Single(result.Hits);
        Assert.Equal(LibraryVerdict.OnWishList, hit.Verdict);
        Assert.Equal("Steelbook", hit.Wish!.Entry.Item.Note);
    }

    [Fact]
    public async Task A_scanned_dvd_of_a_4k_wish_says_the_format_is_wrong()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Movie", TmdbId = "949", Title = "Heat", Year = 1995, Format = WishFormat.UhdOnly });
        _discDb.ByUpc["012345678905"] = DiscDbReleaseFor("Heat", 1995, "949", "DVD");

        var result = await _search.SearchAsync("012345678905");

        var hit = Assert.Single(result.Hits);
        Assert.Equal(LibraryVerdict.OnWishList, hit.Verdict);
        Assert.Equal("On your list, but you wanted 4K", hit.Wish!.Summary);
    }

    [Fact]
    public async Task A_season_set_says_which_wanted_seasons_it_has()
    {
        await _wishes.AddAsync(new WishItem { MediaType = "Series", TmdbId = "1438", Title = "The Wire", Year = 2002, Seasons = [2, 3, 4] });
        var set = DiscDbReleaseFor("The Wire", 2002, "1438", "Blu-ray");
        set.MediaItem!.Type = "Series";
        set.Release!.Title = "Seasons 1-3 Blu-ray";
        _discDb.ByUpc["012345678905"] = set;

        var result = await _search.SearchAsync("012345678905");

        Assert.Equal("Has S2–S3 from your list", Assert.Single(result.Hits).Wish!.Summary);
    }

    [Fact]
    public async Task An_unknown_barcode_is_named_by_upcitemdb_and_searched_by_title()
    {
        await _releases.UpsertAsync(Ripped("Heat", 1995, "949", "DVD"));
        _upc.Results["012345678905"] = new UpcLookupResult(UpcLookupStatus.Found, "Heat (Blu-ray, 1995) NEW", "Warner", null);

        var result = await _search.SearchAsync("012345678905");

        Assert.Equal("UPCitemdb", result.Product!.Source);
        Assert.Equal("Heat", result.Product.Title);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(LibraryVerdict.Upgrade, hit.Verdict); // the Blu-ray beats the DVD that's owned
        Assert.Contains(result.Notes, n => n.Contains("UPCitemdb lists it as"));
    }

    [Fact]
    public async Task An_unavailable_upc_lookup_is_noted_and_doesnt_block_the_search()
    {
        _upc.Results["012345678905"] = UpcLookupResult.Unavailable("UPCitemdb's daily lookup limit was reached — try again tomorrow.");

        var result = await _search.SearchAsync("012345678905");

        Assert.Empty(result.Hits);
        Assert.Contains(result.Notes, n => n.StartsWith("UPC lookup unavailable"));
    }

    // ---- Import matching ----

    [Fact]
    public async Task Import_lines_say_what_the_library_already_has_and_leave_covered_ones_out()
    {
        _plex.Items = [PlexMovie("Heat", 1995, "949", "1080")];
        await _index.RefreshAsync();
        await _releases.UpsertAsync(Ripped("The Wire", 2002, "1438", "Blu-ray", "Series", 1, 2));
        _tmdb.Hits["Heat"] = [new TmdbHit("949", "Heat", 1995, "Movie", null)];
        _tmdb.Hits["The Wire"] = [new TmdbHit("1438", "The Wire", 2002, "Series", null)];
        _tmdb.Hits["Alien"] = [new TmdbHit("348", "Alien", 1979, "Movie", null)];

        var matches = await _wishes.MatchImportAsync(WishListImport.ParseText("Heat\nHeat 4K\nThe Wire S1-S2\nThe Wire S2-S3\nAlien"));

        Assert.Equal(("Already in your library (HD)", true), (matches[0].Library!.Note, matches[0].Library!.Satisfied));
        Assert.Equal(("In your library (HD), but you asked for 4K", false), (matches[1].Library!.Note, matches[1].Library!.Satisfied));
        Assert.Equal(("Already in your library: S1–S2 (HD)", true), (matches[2].Library!.Note, matches[2].Library!.Satisfied));
        Assert.Equal(("You have S1–S2 (HD), missing S3", false), (matches[3].Library!.Note, matches[3].Library!.Satisfied));
        Assert.Null(matches[4].Library!.Note);
        Assert.False(matches[4].Library!.Satisfied);
    }

    [Fact]
    public async Task Picking_another_match_asks_the_library_again()
    {
        _plex.Items = [PlexMovie("Dune", 1984, "841", "480")];
        await _index.RefreshAsync();
        var line = WishListImport.ParseLine("Dune");

        var newer = await _wishes.LibraryStatusAsync(line, new TmdbHit("438631", "Dune", 2021, "Movie", null));
        var older = await _wishes.LibraryStatusAsync(line, new TmdbHit("841", "Dune", 1984, "Movie", null));

        Assert.False(newer.Owned.Owned);
        Assert.Equal("Already in your library (SD)", older.Note);
    }

    [Fact]
    public void All_seasons_is_never_covered_and_says_the_rest_will_be_wanted()
    {
        var item = WishListService.ItemFor(WishListImport.ParseLine("The Wire all seasons"), new TmdbHit("1438", "The Wire", 2002, "Series", null));

        var status = WishListService.Describe(item, new Ownership(true, MediaFormats.Hd, [1, 2]));

        Assert.False(status.Satisfied);
        Assert.Equal("You have S1–S2 (HD); adding it wants the rest", status.Note);
    }

    [Fact]
    public void A_unique_exact_match_is_certain_and_look_alikes_are_asked()
    {
        var dune = WishListImport.ParseLine("Dune 4K");
        TmdbHit[] two = [new("438631", "Dune", 2021, "Movie", null), new("841", "Dune", 1984, "Movie", null)];
        var (pick, certain) = WishListService.Choose(dune, two);
        Assert.Equal("438631", pick!.Id);
        Assert.False(certain);

        var (pick84, certain84) = WishListService.Choose(WishListImport.ParseLine("Dune 1984"), two);
        Assert.Equal("841", pick84!.Id);
        Assert.True(certain84);

        var (fuzzy, sure) = WishListService.Choose(WishListImport.ParseLine("Dun"), two);
        Assert.NotNull(fuzzy);
        Assert.False(sure);
    }

    [Fact]
    public void An_import_line_becomes_an_entry_with_its_seasons_and_format()
    {
        var item = WishListService.ItemFor(WishListImport.ParseLine("Breaking Bad S3 4K $20"), new TmdbHit("1396", "Breaking Bad", 2008, "Series", null));

        Assert.Equal([3], item.Seasons);
        Assert.False(item.WholeSeries);
        Assert.Equal(WishFormat.UhdOnly, item.Format);
        Assert.Equal(20m, item.MaxPrice);

        var wire = WishListService.ItemFor(WishListImport.ParseLine("The Wire all seasons"), new TmdbHit("1438", "The Wire", 2002, "Series", null));
        Assert.True(wire.WholeSeries);
    }

    private static Riparr.Core.Models.ReleaseResult DiscDbReleaseFor(string title, int year, string tmdb, string format)
    {
        var item = new Riparr.Core.Models.DiscDbMediaItem { Title = title, Year = year, Type = "Movie", Externalids = new Riparr.Core.Models.DiscDbExternalIds { Tmdb = tmdb } };
        return new Riparr.Core.Models.ReleaseResult
        {
            Source = Riparr.Core.Models.ReleaseSource.DiscDb,
            MediaItem = item,
            MediaItems = [item],
            Release = new Riparr.Core.Models.DiscDbRelease
            {
                Title = $"{title} ({format})",
                Discs = [new Riparr.Core.Models.DiscDbDisc { Index = 1, Format = format }],
            },
        };
    }

    private sealed class FakeTmdb : ITmdbClient
    {
        public Dictionary<string, IReadOnlyList<int>> Seasons { get; } = [];
        public Dictionary<string, IReadOnlyList<TmdbHit>> Hits { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsConfigured => true;
        public Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default) =>
            Task.FromResult(TmdbSearchResult.Success(Hits.GetValueOrDefault(query) ?? []));
        public Task<IReadOnlyList<int>?> GetSeasonNumbersAsync(string tvId, CancellationToken ct = default) =>
            Task.FromResult(Seasons.TryGetValue(tvId, out var s) ? s : null);
    }

    private sealed class FakeUpc : IUpcLookupClient
    {
        public Dictionary<string, UpcLookupResult> Results { get; } = [];
        public Task<UpcLookupResult> LookupAsync(string upc, CancellationToken ct = default) =>
            Task.FromResult(Results.GetValueOrDefault(upc) ?? UpcLookupResult.NotFound());
    }
}
