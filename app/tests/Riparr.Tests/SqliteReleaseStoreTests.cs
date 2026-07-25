using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

// SqliteReleaseStore round-trip + lookups, plus the Release aggregate's status/rip helpers.
public class SqliteReleaseStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private SqliteReleaseStore NewStore()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir });
        return new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
    }

    private static Release SampleRelease(string upc = "000000000001", string contentHash = "AABBCCDD") =>
        new()
        {
            MediaTitle = "Test Movie",
            Year = 2020,
            Upc = upc,
            Asin = "B000TEST01",
            Source = ReleaseSource.DiscDb,
            MediaType = "Movie",
            TmdbId = "68734",
            Identified = true,
            MediaFolder = "Test Movie (2020)",
            CatalogDiscCount = 2,
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1,
                    DiscName = "TEST_BD",
                    Format = "Blu-ray",
                    ContentHash = contentHash,
                    RawLog = "raw log data",
                    ContributionId = "cid123",
                    ContributionDiscId = "did456",
                    DiscInfo = new DiscInfo
                    {
                        Name = "TEST_BD",
                        ContentHash = contentHash,
                        Titles = [new LocalTitle { Index = 0, Name = "title00.mkv", Duration = "1:30:00", Size = 25_000_000_000 }],
                    },
                    Titles =
                    [
                        new ReleaseTitle { Index = 0, DiscDbName = "Feature", Type = "MainMovie", Included = true, Size = 25_000_000_000 },
                        new ReleaseTitle { Index = 1, DiscDbName = "Trailer", Type = "Trailer", Included = true },
                    ],
                },
            ],
        };

    [Fact]
    public async Task UpsertAndGetRoundTrip()
    {
        var store = NewStore();
        var release = SampleRelease();

        await store.UpsertAsync(release);
        var loaded = await store.GetAsync(release.Id);

        Assert.NotNull(loaded);
        Assert.Equal(release.Id, loaded.Id);
        Assert.Equal("Test Movie", loaded.MediaTitle);
        Assert.Equal(2020, loaded.Year);
        Assert.True(loaded.Identified);
        Assert.Equal(ReleaseSource.DiscDb, loaded.Source);
        Assert.Equal("Movie", loaded.MediaType);
        Assert.Equal("68734", loaded.TmdbId); // TMDB id column round-trips
        Assert.Equal("Test Movie (2020)", loaded.MediaFolder);
        Assert.Equal(2, loaded.CatalogDiscCount);
        Assert.Single(loaded.Discs);
        Assert.Equal("raw log data", loaded.Discs[0].RawLog);
        // Contribution resume ids ride in the discs JSON.
        Assert.Equal("cid123", loaded.Discs[0].ContributionId);
        Assert.Equal("did456", loaded.Discs[0].ContributionDiscId);
        Assert.Equal(2, loaded.Discs[0].Titles.Count);
        // Nested DiscInfo (with its LocalTitles) survives the JSON round-trip.
        Assert.Single(loaded.Discs[0].DiscInfo.Titles);
        Assert.Equal("title00.mkv", loaded.Discs[0].DiscInfo.Titles[0].Name);
    }

    [Fact]
    public async Task OpensDbCreatedBeforeMediaTypeColumnExisted()
    {
        // Hand-build a DB with the pre-MediaType schema; EnsureSchema must ALTER it, not choke.
        Directory.CreateDirectory(_dataDir);
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_dataDir, "riparr-releases.db"),
        }.ToString();
        using (var conn = new SqliteConnection(connString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE releases (
                    Id TEXT PRIMARY KEY, MediaTitle TEXT, Year INTEGER, Upc TEXT, Asin TEXT,
                    RegionCode TEXT, Locale TEXT, ReleaseTitle TEXT, ReleaseSlug TEXT, ReleaseDate TEXT,
                    CoverUrl TEXT, Source TEXT, Identified INTEGER NOT NULL, MediaFolder TEXT NOT NULL,
                    CatalogDiscCount INTEGER, Status TEXT NOT NULL, CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL, DiscsJson TEXT NOT NULL
                );
                INSERT INTO releases (Id, MediaTitle, Identified, MediaFolder, Status, CreatedAt, UpdatedAt, DiscsJson)
                VALUES ('11111111-1111-1111-1111-111111111111', 'Old Row', 0, 'Old Row', 'Scanned',
                        '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00', '[]');
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools(); // release the file so the store can reopen it

        var store = NewStore();
        var loaded = await store.GetAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        Assert.NotNull(loaded);
        Assert.Equal("Old Row", loaded.MediaTitle);
        Assert.Null(loaded.MediaType); // migrated column reads as null for pre-existing rows
    }

    [Fact]
    public async Task GetAllReturnsMostRecentFirst()
    {
        var store = NewStore();
        var r1 = SampleRelease("111", "HASH1");
        var r2 = SampleRelease("222", "HASH2");

        await store.UpsertAsync(r1);
        await Task.Delay(10);
        await store.UpsertAsync(r2);

        var all = await store.GetAllAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal(r2.Id, all[0].Id);
    }

    [Fact]
    public async Task FindByReleaseMatchesUpcOrAsin()
    {
        var store = NewStore();
        var release = SampleRelease(upc: "123456789012");
        await store.UpsertAsync(release);

        var byUpc = await store.FindByReleaseAsync("123456789012", null);
        Assert.Equal(release.Id, byUpc?.Id);

        var byAsin = await store.FindByReleaseAsync(null, "B000TEST01");
        Assert.Equal(release.Id, byAsin?.Id);
    }

    [Fact]
    public async Task FindByContentHashLocatesRelease()
    {
        var store = NewStore();
        var release = SampleRelease(contentHash: "DEADBEEF");
        await store.UpsertAsync(release);

        var found = await store.FindByContentHashAsync("deadbeef"); // case-insensitive
        Assert.Equal(release.Id, found?.Id);
        Assert.Null(await store.FindByContentHashAsync("NOTHERE"));
    }

    [Fact]
    public async Task AppendDiscAndPersist()
    {
        var store = NewStore();
        var release = SampleRelease(contentHash: "DISC1HASH");
        await store.UpsertAsync(release);

        release.Discs.Add(new ReleaseDisc { DiscNumber = 2, DiscName = "DISC2", ContentHash = "DISC2HASH" });
        await store.UpsertAsync(release);

        var loaded = await store.GetAsync(release.Id);
        Assert.Equal(2, loaded!.Discs.Count);
        Assert.Equal("DISC2HASH", loaded.Discs.Last().ContentHash);
    }

    [Fact]
    public async Task DeleteRemovesRelease()
    {
        var store = NewStore();
        var release = SampleRelease();
        await store.UpsertAsync(release);

        await store.DeleteAsync(release.Id);
        Assert.Null(await store.GetAsync(release.Id));
    }

    [Fact]
    public async Task PersistsAcrossStoreInstances()
    {
        await NewStore().UpsertAsync(SampleRelease());

        var all = await NewStore().GetAllAsync();
        Assert.Single(all);
        Assert.Equal("Test Movie", all[0].MediaTitle);
    }

    [Fact]
    public void DiscCountPrefersCatalogCountElseDiscsSeen()
    {
        var identified = SampleRelease(); // CatalogDiscCount = 2, one disc seen
        Assert.Equal(2, identified.DiscCount);

        var unmatched = new Release { CatalogDiscCount = null, Discs = [new ReleaseDisc(), new ReleaseDisc(), new ReleaseDisc()] };
        Assert.Equal(3, unmatched.DiscCount);
    }

    [Fact]
    public void ApplyRipResultsMarksDiscRippedAndStatus()
    {
        var release = SampleRelease(contentHash: "H1");
        release.ApplyRipResults("H1", @"C:\out\Test Movie (2020)",
        [
            new RipJobTitle { TitleIndex = 0, OutputFileName = "Test Movie (2020)", Status = RipJobStatus.Completed },
            new RipJobTitle { TitleIndex = 1, OutputFileName = "Trailer-trailer", Status = RipJobStatus.Completed },
        ]);

        var disc = release.Discs[0];
        Assert.Equal(RipDiscState.Ripped, disc.RipState);
        Assert.Equal(@"C:\out\Test Movie (2020)", disc.OutputDirectory);
        Assert.All(disc.Titles, t => Assert.Equal(RipJobStatus.Completed, t.RipStatus));
        Assert.EndsWith("Trailer-trailer.mkv", disc.Titles[1].OutputPath);
        // One disc of a 2-disc catalog ripped, nothing in flight → partial, not a stuck "Ripping".
        Assert.Equal(ReleaseStatus.Partial, release.Status);
    }

    [Fact]
    public void RecomputeStatusRippingOnlyWhileADiscIsActivelyRipping()
    {
        var release = SampleRelease(); // CatalogDiscCount = 2, one disc present
        release.Discs[0].RipState = RipDiscState.Ripping;
        release.RecomputeStatus();
        Assert.Equal(ReleaseStatus.Ripping, release.Status);

        // Once that disc finishes and nothing else is in flight, a still-incomplete set reads Partial —
        // not a stuck "Ripping…".
        release.Discs[0].RipState = RipDiscState.Ripped;
        release.RecomputeStatus();
        Assert.Equal(ReleaseStatus.Partial, release.Status);
    }

    [Fact]
    public void MarkingRipCompleteCountsOnlyPresentDiscsAndSettlesRipped()
    {
        var release = SampleRelease(); // CatalogDiscCount = 2, one disc present
        release.Discs[0].RipState = RipDiscState.Ripped;
        release.RecomputeStatus();
        Assert.Equal(ReleaseStatus.Partial, release.Status); // 1 of 2 catalogued discs

        release.RipComplete = true;
        release.RecomputeStatus();
        Assert.Equal(ReleaseStatus.Ripped, release.Status); // the skipped disc no longer counts
    }

    [Fact]
    public void MarkingRipCompleteStaysPartialWhenAPresentDiscFailed()
    {
        var release = SampleRelease();
        release.Discs[0].RipState = RipDiscState.Failed;
        release.RipComplete = true;
        release.RecomputeStatus();

        // Marking complete doesn't paper over a disc that actually failed to rip.
        Assert.Equal(ReleaseStatus.Partial, release.Status);
    }

    [Fact]
    public async Task RipCompleteRoundTripsAndHealsStoredStatusOnRead()
    {
        var store = NewStore();
        var release = SampleRelease(contentHash: "H1");
        release.Discs[0].RipState = RipDiscState.Ripped;
        release.RipComplete = true;
        release.Status = ReleaseStatus.Ripping; // deliberately stale, as an older DB would have stored
        await store.UpsertAsync(release);

        var loaded = await store.GetAsync(release.Id);
        Assert.NotNull(loaded);
        Assert.True(loaded!.RipComplete);
        // Read recomputes: the stale "Ripping" heals to "Ripped" now that the present disc counts as all.
        Assert.Equal(ReleaseStatus.Ripped, loaded.Status);
    }

    [Fact]
    public void ApplyRipResultsFallsBackToDiscNumberWhenHashIsEmpty()
    {
        // An unreadable disc structure yields an empty content hash; results must still land on the disc
        // (located by disc number) instead of being silently dropped.
        var release = SampleRelease(contentHash: "");
        release.Discs[0].DiscNumber = 1;
        release.ApplyRipResults("", "out",
        [
            new RipJobTitle { TitleIndex = 0, OutputFileName = "Feature", Status = RipJobStatus.Completed },
            new RipJobTitle { TitleIndex = 1, OutputFileName = "Trailer", Status = RipJobStatus.Completed },
        ], discNumber: 1);

        Assert.Equal(RipDiscState.Ripped, release.Discs[0].RipState);
    }

    [Fact]
    public void ApplyRipResultsNoOpsWhenNeitherHashNorDiscNumberMatches()
    {
        var release = SampleRelease(contentHash: "H1");
        release.ApplyRipResults("NOPE", "out",
            [new RipJobTitle { TitleIndex = 0, OutputFileName = "x", Status = RipJobStatus.Completed }],
            discNumber: 99);

        Assert.Equal(RipDiscState.NotRipped, release.Discs[0].RipState);
    }

    [Fact]
    public async Task UpdateAsyncAppliesMutationAtomicallyAndReturnsFreshCopy()
    {
        var store = NewStore();
        var release = SampleRelease(contentHash: "H1");
        await store.UpsertAsync(release);

        var updated = await store.UpdateAsync(release.Id, r =>
            r.ApplyRipResults("H1", "out",
                [new RipJobTitle { TitleIndex = 0, OutputFileName = "Feature", Status = RipJobStatus.Completed }]));

        Assert.NotNull(updated);
        Assert.Equal(RipJobStatus.Completed, updated!.Discs[0].Titles[0].RipStatus);
        // The mutation is persisted, not just applied in memory.
        var reloaded = await store.GetAsync(release.Id);
        Assert.Equal(RipJobStatus.Completed, reloaded!.Discs[0].Titles[0].RipStatus);
    }

    [Fact]
    public async Task UpdateAsyncReturnsNullForUnknownId()
    {
        var store = NewStore();
        Assert.Null(await store.UpdateAsync(Guid.NewGuid(), _ => { }));
    }

    [Fact]
    public void ApplyRipResultsPartialOnFailure()
    {
        var release = SampleRelease(contentHash: "H1");
        release.ApplyRipResults("H1", "out",
        [
            new RipJobTitle { TitleIndex = 0, OutputFileName = "Feature", Status = RipJobStatus.Completed },
            new RipJobTitle { TitleIndex = 1, OutputFileName = "Trailer", Status = RipJobStatus.Failed, Error = "boom" },
        ]);

        Assert.Equal(RipDiscState.Partial, release.Discs[0].RipState);
        Assert.Equal("boom", release.Discs[0].Titles[1].Error);
    }

    [Fact]
    public void RecomputeStatusRippedWhenAllDiscsRipped()
    {
        var release = SampleRelease();
        release.CatalogDiscCount = 1; // single-disc release, one disc present
        release.Discs[0].RipState = RipDiscState.Ripped;
        release.RecomputeStatus();

        Assert.Equal(ReleaseStatus.Ripped, release.Status);
        Assert.Equal(1, release.RippedDiscCount);
    }

    [Fact]
    public async Task ContributionSkippedRoundTrips()
    {
        var store = NewStore();
        var release = SampleRelease(contentHash: "H1");
        Assert.False(release.ContributionSkipped); // default

        release.ContributionSkipped = true;
        await store.UpsertAsync(release);

        Assert.True((await store.GetAsync(release.Id))!.ContributionSkipped);
    }

    [Fact]
    public async Task BoxsetMoviesRoundTripAndLegacyMigratesOnRead()
    {
        var store = NewStore();
        // Legacy shape: a box set with per-title movie fields but no stored Movies list (MoviesJson NULL).
        var release = new Release
        {
            MediaTitle = "Two-Movie Set",
            MediaType = "Movie",
            IsBoxset = true,
            MediaFolder = "SET",
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1, ContentHash = "H1",
                    Titles =
                    [
                        new ReleaseTitle { Index = 0, DiscDbName = "Movie A", Type = "MainMovie", MovieYear = 2001, MovieTmdbId = "11" },
                        new ReleaseTitle { Index = 1, DiscDbName = "Movie B", Type = "MainMovie", MovieYear = 2002 },
                        new ReleaseTitle { Index = 2, DiscDbName = "Gag Reel", Type = "Extra", MovieName = "Movie B" },
                    ],
                },
            ],
        };
        await store.UpsertAsync(release);

        var loaded = await store.GetAsync(release.Id);
        Assert.NotNull(loaded);
        // On read the legacy per-title fields fold into an explicit movie list.
        Assert.Equal(2, loaded!.Movies.Count);
        var movieA = loaded.Movies.Single(m => m.Name == "Movie A");
        var movieB = loaded.Movies.Single(m => m.Name == "Movie B");
        Assert.Equal(2001, movieA.Year);
        Assert.Equal("11", movieA.TmdbId);
        // Titles now reference their movie by id (extra by its old MovieName assignment).
        Assert.Equal(movieA.Id, loaded.Discs[0].Titles[0].MovieId);
        Assert.Equal(movieB.Id, loaded.Discs[0].Titles[1].MovieId);
        Assert.Equal(movieB.Id, loaded.Discs[0].Titles[2].MovieId);

        // Persisting the migrated release stores the list explicitly; a fresh read keeps the same ids
        // (no re-migration, so title→movie references stay valid).
        await store.UpsertAsync(loaded);
        var reloaded = await store.GetAsync(release.Id);
        Assert.Equal(movieA.Id, reloaded!.Movies.Single(m => m.Name == "Movie A").Id);
        Assert.Equal(movieA.Id, reloaded.Discs[0].Titles[0].MovieId);
    }

    [Fact]
    public void ContributionReadinessTracksUnnamedTitles()
    {
        var release = SampleRelease();
        Assert.True(release.AllTitlesNamed); // both sample titles have DiscDbName

        release.Discs[0].Titles[0].DiscDbName = "";
        Assert.Equal(1, release.UnnamedTitleCount);
        Assert.False(release.AllTitlesNamed);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
    }
}
