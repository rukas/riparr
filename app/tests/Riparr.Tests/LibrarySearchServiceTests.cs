using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Library;
using Riparr.Infrastructure.Plex;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

// The library search end to end over a real release store, a fake TheDiscDB and a fake Plex.
public class LibrarySearchServiceTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
    private readonly FakePlex _plex = new();
    private readonly FakeDiscDb _discDb = new();
    private readonly SqliteReleaseStore _store;
    private readonly PlexLibraryIndex _index;
    private readonly LibrarySearchService _search;

    public LibrarySearchServiceTests()
    {
        _store = new SqliteReleaseStore(TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir }), NullLogger<SqliteReleaseStore>.Instance);
        _index = new PlexLibraryIndex(_plex, NullLogger<PlexLibraryIndex>.Instance);
        _search = new LibrarySearchService(_store, _discDb, _index, NullLogger<LibrarySearchService>.Instance);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private static PlexItem Movie(string key, string title, int year, string? tmdb, params string[] resolutions) =>
        new(key, PlexItemKind.Movie, title, year, tmdb, null, null, null, resolutions.Select(r => new PlexVersion(r)).ToList(), null, null, "Movies");

    private static Release Ripped(string title, int year, string? tmdb, string format, string? upc = null) => new()
    {
        MediaTitle = title,
        Year = year,
        TmdbId = tmdb,
        Upc = upc,
        MediaType = "Movie",
        MediaFolder = $"{title} ({year})",
        Discs = [new ReleaseDisc { DiscNumber = 1, Format = format, RipState = RipDiscState.Ripped, ContentHash = Guid.NewGuid().ToString("N") }],
    };

    private async Task PlexHasAsync(params PlexItem[] items)
    {
        _plex.Items = items;
        Assert.Null(await _index.RefreshAsync());
    }

    [Fact]
    public async Task A_title_in_both_riparr_and_plex_is_one_hit()
    {
        await _store.UpsertAsync(Ripped("Heat", 1995, "949", "Blu-ray"));
        await PlexHasAsync(Movie("101", "Heat", 1995, "949", "1080", "4k"), Movie("102", "Heathers", 1988, "2640", "sd"));

        var result = await _search.SearchAsync("heat");

        Assert.Empty(result.Notes);
        var heat = result.Hits[0];
        Assert.Equal("Heat", heat.Title);
        Assert.Single(heat.Riparr);
        Assert.Equal(["Blu-ray"], heat.Riparr[0].Formats);
        Assert.Equal(["4K", "1080p"], Assert.Single(heat.Plex).Formats);
        Assert.Equal(LibraryVerdict.HaveIt, heat.Verdict);
        Assert.Equal(MediaFormats.Uhd, heat.OwnedRank);
        Assert.Equal("Heathers", result.Hits[1].Title); // a prefix match comes after the exact one
    }

    [Fact]
    public async Task Without_ids_titles_merge_on_name_and_year()
    {
        await _store.UpsertAsync(Ripped("Amélie", 2001, null, "DVD"));
        await PlexHasAsync(Movie("7", "Amelie", 2001, "194", "1080"));

        var hit = Assert.Single((await _search.SearchAsync("amelie")).Hits);

        Assert.Single(hit.Riparr);
        Assert.Single(hit.Plex);
        Assert.Equal("194", hit.TmdbId);
    }

    [Fact]
    public async Task A_number_at_the_end_is_retried_as_part_of_the_title()
    {
        await PlexHasAsync(Movie("9", "Blade Runner 2049", 2017, "335984", "4k"));

        var hit = Assert.Single((await _search.SearchAsync("Blade Runner 2049")).Hits);

        Assert.Equal("Blade Runner 2049", hit.Title);
    }

    [Fact]
    public async Task A_better_disc_than_plex_has_is_an_upgrade()
    {
        _discDb.ByUpc["012569828708"] = DiscDbRelease("Heat", 1995, "949", "4K", "Blu-ray");
        await PlexHasAsync(Movie("101", "Heat", 1995, "949", "1080"));

        var result = await _search.SearchAsync("012569828708");

        Assert.NotNull(result.Product);
        Assert.Equal("Heat", result.Product.Title);
        Assert.Equal(["4K", "Blu-ray"], result.Product.Formats);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(LibraryVerdict.Upgrade, hit.Verdict);
        Assert.Equal(MediaFormats.Uhd, hit.ProductRank);
        Assert.Equal(MediaFormats.Hd, hit.OwnedRank);
    }

    [Fact]
    public async Task A_barcode_for_something_not_owned_says_so()
    {
        _discDb.ByUpc["012569828708"] = DiscDbRelease("Ronin", 1998, "8195", "Blu-ray");
        await PlexHasAsync(Movie("101", "Heat", 1995, "949", "1080"));

        var hit = Assert.Single((await _search.SearchAsync("012569828708")).Hits);

        Assert.Equal("Ronin", hit.Title);
        Assert.Equal(LibraryVerdict.DontHave, hit.Verdict);
    }

    [Fact]
    public async Task An_ean_finds_the_release_stored_under_its_upc()
    {
        await _store.UpsertAsync(Ripped("Heat", 1995, "949", "Blu-ray", upc: "012569828708"));
        await PlexHasAsync();

        // TheDiscDB doesn't know it; Riparr has it under the 12-digit form.
        var result = await _search.SearchAsync("0012569828708");

        Assert.Equal("Riparr", result.Product!.Source);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(LibraryVerdict.HaveIt, hit.Verdict);
        Assert.Contains("0012569828708", _discDb.UpcLookups); // every form was tried upstream first
        Assert.Contains("012569828708", _discDb.UpcLookups);
    }

    [Fact]
    public async Task An_unknown_barcode_suggests_a_title_search()
    {
        await PlexHasAsync();

        var result = await _search.SearchAsync("999999999993");

        Assert.Null(result.Product);
        Assert.Empty(result.Hits);
        Assert.Contains(result.Notes, n => n.Contains("Try searching by title"));
    }

    [Fact]
    public async Task Without_plex_the_results_say_only_riparr_was_searched()
    {
        _plex.Configured = false;
        await _store.UpsertAsync(Ripped("Heat", 1995, "949", "Blu-ray"));

        var result = await _search.SearchAsync("heat");

        Assert.Single(result.Hits);
        Assert.Contains(result.Notes, n => n.Contains("Plex isn't set up"));
    }

    [Fact]
    public async Task A_box_set_answers_for_each_movie_in_it()
    {
        var set = Ripped("Indiana Jones Collection", 2012, null, "Blu-ray");
        set.IsBoxset = true;
        set.Movies =
        [
            new BoxsetMovie { Name = "Raiders of the Lost Ark", Year = 1981, TmdbId = "85" },
            new BoxsetMovie { Name = "Temple of Doom", Year = 1984, TmdbId = "87" },
        ];
        await _store.UpsertAsync(set);
        await PlexHasAsync(Movie("5", "Raiders of the Lost Ark", 1981, "85", "4k"));

        var hit = Assert.Single((await _search.SearchAsync("raiders")).Hits);

        Assert.Equal("Raiders of the Lost Ark", hit.Title);
        Assert.Equal("Indiana Jones Collection (2012)", Assert.Single(hit.Riparr).Name);
        Assert.Single(hit.Plex);
    }

    [Fact]
    public async Task Shows_list_their_seasons()
    {
        _plex.Show = new PlexShowDetail([new PlexSeason(1, 13), new PlexSeason(2, 12)], [new PlexVersion("1080")]);
        await PlexHasAsync(new PlexItem("201", PlexItemKind.Show, "The Wire", 2002, "1438", null, "79126", null, [], 2, 25, "TV Shows"));

        var plex = Assert.Single(Assert.Single((await _search.SearchAsync("the wire")).Hits).Plex);

        Assert.Equal([new PlexSeason(1, 13), new PlexSeason(2, 12)], plex.Seasons);
        Assert.Equal(["1080p"], plex.Formats);
    }

    private static ReleaseResult DiscDbRelease(string title, int year, string tmdb, params string[] formats)
    {
        var item = new DiscDbMediaItem { Title = title, Year = year, Type = "Movie", Externalids = new DiscDbExternalIds { Tmdb = tmdb } };
        return new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = item,
            MediaItems = [item],
            Release = new DiscDbRelease
            {
                Title = $"{title} ({formats[0]})",
                Discs = formats.Select((f, i) => new DiscDbDisc { Index = i + 1, Format = f }).ToList(),
            },
        };
    }

    internal sealed class FakePlex : IPlexClient
    {
        public IReadOnlyList<PlexItem> Items { get; set; } = [];
        public PlexShowDetail? Show { get; set; }
        public bool Configured { get; set; } = true;
        public bool IsConfigured => Configured;

        public Task<PlexResult<IReadOnlyList<PlexItem>>> GetLibraryAsync(CancellationToken ct = default) =>
            Task.FromResult(PlexResult<IReadOnlyList<PlexItem>>.Success(Items));

        public Task<PlexShowDetail?> GetShowDetailAsync(string ratingKey, CancellationToken ct = default) => Task.FromResult(Show);

        public Task<PlexImage?> GetThumbAsync(string ratingKey, CancellationToken ct = default) => Task.FromResult<PlexImage?>(null);
    }

    internal sealed class FakeDiscDb : IDiscDbClient
    {
        public Dictionary<string, ReleaseResult> ByUpc { get; } = [];
        public List<string> UpcLookups { get; } = [];

        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);

        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default)
        {
            UpcLookups.Add(upc);
            return Task.FromResult(ByUpc.GetValueOrDefault(upc));
        }

        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);
    }
}
