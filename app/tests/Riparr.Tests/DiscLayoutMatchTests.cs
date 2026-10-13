using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Parsing;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Releases;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

/// <summary>
/// War Dogs (2016) 4K UHD + Blu-ray: the Blu-ray matched by its hash, but the 4K disc's hash differs from
/// TheDiscDB's (another pressing) and the catalogue's UPC has a typo (8839295563791 for 883929563791).
/// Its titles line up exactly, though.
/// </summary>
public sealed class DiscLayoutMatchTests : IDisposable
{
    private const string BluRayHash = "BB87AC341EE5D655401FC2DDA215C347";
    private readonly string _dir = Directory.CreateTempSubdirectory("riparr-layout-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static DiscDbMediaItem WarDogs() => JsonSerializer.Deserialize<DiscDbMediaItem>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "DiscDb", "war-dogs.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static ReleaseResult Catalogue()
    {
        var item = WarDogs();
        return new ReleaseResult { Source = ReleaseSource.DiscDb, MediaItem = item, MediaItems = [item], Release = item.Releases[0] };
    }

    private static DiscInfo UhdDisc()
    {
        var info = MakeMkvRobotParser.Parse(ReferenceDiscFixtureTests.Robot("war-dogs-uhd.min20"));
        info.ContentHash = "6C016EC19E283AB91A2E5CE7B8282531";
        return info;
    }

    [Fact]
    public void The_4K_disc_lines_up_with_the_catalogued_4K_disc_and_not_the_BluRay()
    {
        var discs = Catalogue().Release!.Discs;

        var uhd = DiscLayoutMatcher.Score(UhdDisc().Titles, discs.Single(d => d.Index == 1));
        var bluRay = DiscLayoutMatcher.Score(UhdDisc().Titles, discs.Single(d => d.Index == 2));

        Assert.Equal((8, 8, true), (uhd.Matched, uhd.Total, uhd.IsStrong));
        Assert.False(bluRay.IsStrong);
        Assert.Equal(1, DiscLayoutMatcher.BestStrongMatch(UhdDisc().Titles, discs)!.Disc.Index);
    }

    [Fact]
    public void Title_mapping_picks_the_catalogued_disc_by_layout_when_the_hash_differs()
    {
        var mapping = TitleMapper.GetDiscTitleMapping(UhdDisc(), Catalogue(), discIndex: 0);

        Assert.Equal(1, mapping.MatchedDiscIndex);
        Assert.Contains(mapping.Warnings, w => w.Contains("by its titles (8 of 8 titles match)"));
        Assert.Contains(mapping.Titles, t => t.DiscDbTitle?.ItemType == "MainMovie");
    }

    [Theory]
    [InlineData("883929563791", "0883929563791", true)]   // UPC-A and the same code as an EAN-13
    [InlineData("883929563791", "8839295563791", false)]  // TheDiscDB's typo: pointed out, never matched
    [InlineData("085391200246", "85391200246", true)]
    public void Upc_codes_compare_across_12_and_13_digit_forms(string a, string b, bool same)
    {
        Assert.Equal(same, UpcCode.Same(a, b));
        Assert.Contains("0883929563791", UpcCode.Variants("883929563791"));
    }

    [Fact]
    public void The_scan_says_how_it_was_matched()
    {
        var unmatched = new ScanResult("WAR_DOGS", null, null, null, null, null, null, 0, "", [], [], UhdDisc(), "");
        var options = new RiparrOptions();

        Assert.Equal("Matched by its titles (8 of 8 titles match)", ScanService.Recompose(unmatched, Catalogue(), options).MatchedBy);
        Assert.Equal("Matched by UPC 8839295563791", ScanService.Recompose(unmatched, Catalogue(), options, upc: "8839295563791").MatchedBy);

        var byHash = unmatched with { DiscInfo = UhdDisc() };
        byHash.DiscInfo.ContentHash = "368E202A6CBFCD51A5CA8EC87B2CECE1"; // TheDiscDB's own 4K disc hash
        Assert.Equal("Matched by its disc fingerprint", ScanService.Recompose(byHash, Catalogue(), options).MatchedBy);
    }

    [Theory]
    [InlineData(1, new[] { 1, 2 }, 1)] // TheDiscDB counts a release's discs from 1 (War Dogs, Project X, …)
    [InlineData(2, new[] { 1, 2 }, 2)]
    [InlineData(0, new[] { 0, 1 }, 1)] // older 0-based entries and fixtures
    public void Catalogue_disc_indexes_become_disc_numbers(int index, int[] indexes, int number)
    {
        Assert.Equal(number, CatalogDiscNumber.For(index, indexes));
    }

    [Theory]
    [InlineData("WAR_DOGS", null, new[] { "WAR DOGS", "WARDOGS" })]
    [InlineData("MOUSE_HUNT_DISC_1", null, new[] { "MOUSE HUNT", "MOUSEHUNT" })]
    [InlineData("TGS_BD_4K", "The Greatest Showman", new[] { "The Greatest Showman", "TGS" })]
    public void Search_terms_come_from_the_disc_title_and_a_cleaned_volume_label(string volume, string? metadata, string[] expected)
    {
        Assert.Equal(expected, DiscMatchFinder.SearchTerms(volume, metadata));
    }

    /// <summary>Knows War Dogs by the Blu-ray's hash and by a title search.</summary>
    private sealed class WarDogsDiscDb : IDiscDbClient
    {
        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
            Task.FromResult(contentHash == BluRayHash ? Catalogue() : null);
        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);
        public Task<IReadOnlyList<ReleaseResult>> SearchByTitleAsync(string title, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReleaseResult>>(title.Contains("war", StringComparison.OrdinalIgnoreCase) ? [Catalogue()] : []);
    }

    private (DiscMatchFinder Finder, SqliteReleaseStore Store, IOptionsMonitor<RiparrOptions> Options) Setup()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions
        {
            DataPath = _dir,
            Output = new OutputOptions { IdentifyPath = Path.Combine(_dir, "_identify") },
        });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        return (new DiscMatchFinder(new WarDogsDiscDb(), store, NullLogger<DiscMatchFinder>.Instance), store, options);
    }

    [Fact]
    public async Task A_missing_disc_of_a_started_set_is_found_by_its_titles()
    {
        var (finder, store, _) = Setup();
        var release = new Release
        {
            MediaTitle = "War Dogs", Year = 2016, Identified = true, Source = ReleaseSource.DiscDb, CatalogDiscCount = 2,
            Upc = "8839295563791", Discs = [new ReleaseDisc { DiscNumber = 1, Format = "Blu-ray", ContentHash = BluRayHash }],
        };
        await store.UpsertAsync(release);

        var found = await finder.FindMissingSetDiscAsync(UhdDisc());

        Assert.Equal("War Dogs", found?.MediaItem?.Title);

        // Once the set is complete there's nothing missing to find.
        await store.UpdateAsync(release.Id, r => r.CatalogDiscCount = 1);
        Assert.Null(await finder.FindMissingSetDiscAsync(UhdDisc()));
    }

    [Fact]
    public async Task A_disc_already_attached_by_its_layout_keeps_the_match_on_a_rescan()
    {
        var (finder, store, _) = Setup();
        await store.UpsertAsync(new Release
        {
            MediaTitle = "War Dogs", Year = 2016, Identified = true, Source = ReleaseSource.DiscDb, CatalogDiscCount = 2,
            Discs =
            [
                new ReleaseDisc { DiscNumber = 1, Format = "UHD", ContentHash = UhdDisc().ContentHash }, // listed first: its hash misses
                new ReleaseDisc { DiscNumber = 2, Format = "Blu-ray", ContentHash = BluRayHash },
            ],
        });

        Assert.Equal("War Dogs", (await finder.FindMissingSetDiscAsync(UhdDisc()))?.MediaItem?.Title);
    }

    [Fact]
    public async Task An_unknown_disc_gets_a_suggestion_from_a_title_search()
    {
        var (finder, _, _) = Setup();

        var suggestion = await finder.SuggestByTitleAsync(UhdDisc(), metadataTitle: null);

        Assert.NotNull(suggestion);
        Assert.Equal((1, 8, 8), (suggestion.DiscIndex, suggestion.Matched, suggestion.Total));
        Assert.StartsWith("War Dogs (2016)", suggestion.Label);
        Assert.EndsWith("disc 1 (UHD)", suggestion.Label);
    }

    [Fact]
    public async Task A_disc_moves_with_its_files_and_sheets_and_an_emptied_release_goes()
    {
        var (_, store, options) = Setup();
        var sheets = new ContactSheetService(store, new NoFrames(), options, NullLogger<ContactSheetService>.Instance);
        var mover = new ReleaseDiscMover(store, new InMemoryRipJobStore(), sheets, options, NullLogger<ReleaseDiscMover>.Instance);

        var setFolder = Path.Combine(_dir, "_identify", "Daddy's Home 2 Movie Collection", "Disc 01");
        Directory.CreateDirectory(setFolder);
        var target = new Release
        {
            MediaTitle = "Daddy's Home 2-Movie Collection",
            Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "D1", OutputDirectory = setFolder }],
        };
        var strayFolder = Path.Combine(_dir, "_identify", "DADDYS_HOME_2");
        Directory.CreateDirectory(strayFolder);
        var ripped = Path.Combine(strayFolder, "title00 (1_40_00, 1 seg).mkv");
        await File.WriteAllTextAsync(ripped, "movie");
        var stray = new Release
        {
            MediaTitle = "DADDYS_HOME_2",
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1, ContentHash = "D2", OutputDirectory = strayFolder,
                    Titles = [new ReleaseTitle { Index = 0, RipStatus = RipJobStatus.Completed, OutputPath = ripped }],
                },
            ],
        };
        await store.UpsertAsync(target);
        await store.UpsertAsync(stray);
        var sheet = sheets.SheetPath(stray.Id, 1, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(sheet)!);
        await File.WriteAllTextAsync(sheet, "jpg");

        var error = await mover.MoveDiscAsync(stray.Id, "D2", target.Id);

        Assert.Null(error);
        var moved = (await store.GetAsync(target.Id))!.FindDisc("D2")!;
        var expected = Path.Combine(_dir, "_identify", "Daddy's Home 2 Movie Collection", "Disc 02", "title00 (1_40_00, 1 seg).mkv");
        Assert.Equal((2, expected), (moved.DiscNumber, moved.Titles[0].OutputPath));
        Assert.True(File.Exists(expected));
        Assert.False(Directory.Exists(strayFolder));
        Assert.True(File.Exists(sheets.SheetPath(target.Id, 2, 0)));
        Assert.Null(await store.GetAsync(stray.Id));
    }

    [Fact]
    public async Task Only_discs_of_releases_not_in_TheDiscDB_move()
    {
        var (_, store, options) = Setup();
        var sheets = new ContactSheetService(store, new NoFrames(), options, NullLogger<ContactSheetService>.Instance);
        var mover = new ReleaseDiscMover(store, new InMemoryRipJobStore(), sheets, options, NullLogger<ReleaseDiscMover>.Instance);
        var matched = new Release { MediaTitle = "War Dogs", Identified = true, Discs = [new ReleaseDisc { ContentHash = BluRayHash }] };
        var other = new Release { MediaTitle = "Other", Discs = [new ReleaseDisc { ContentHash = "X" }] };
        await store.UpsertAsync(matched);
        await store.UpsertAsync(other);

        Assert.NotNull(await mover.MoveDiscAsync(matched.Id, BluRayHash, other.Id));
    }

    private sealed class NoFrames : IFrameExtractor
    {
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default) => Task.FromResult(false);
        public Task<SubtitleSample?> SampleSubtitlesAsync(string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default) =>
            Task.FromResult<SubtitleSample?>(null);
    }
}
