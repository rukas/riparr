using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.History;

namespace Riparr.Tests;

public class SqliteRipHistoryStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private SqliteRipHistoryStore NewStore()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir });
        return new SqliteRipHistoryStore(options, NullLogger<SqliteRipHistoryStore>.Instance);
    }

    private static RipJob SampleJob(RipJobStatus status = RipJobStatus.Completed) => new()
    {
        DriveIndex = 0,
        DiscName = "WONKA",
        OutputDirectory = "/out/Willy Wonka (1971)",
        Status = status,
        Titles =
        [
            new RipJobTitle { TitleIndex = 1, OutputFileName = "Willy Wonka (1971)", Status = RipJobStatus.Completed },
            new RipJobTitle { TitleIndex = 2, OutputFileName = "Trailer-trailer", Status = RipJobStatus.Failed, Error = "boom" },
        ],
    };

    [Fact]
    public async Task RecordsAndReadsBackAJob()
    {
        var store = NewStore();
        var job = SampleJob();

        await store.RecordAsync(job);
        var all = await store.GetRecentAsync();

        var entry = Assert.Single(all);
        Assert.Equal(job.Id, entry.Id);
        Assert.Equal("WONKA", entry.DiscName);
        Assert.Equal(RipJobStatus.Completed, entry.Status);
        Assert.Equal(2, entry.TitleCount);
        Assert.Equal(1, entry.CompletedTitleCount);
        Assert.Equal("boom", entry.Titles.Single(t => t.TitleIndex == 2).Error);
    }

    [Fact]
    public async Task ReRecordingSameJobReplacesRow()
    {
        var store = NewStore();
        var job = SampleJob(RipJobStatus.Running);

        await store.RecordAsync(job);
        job.Status = RipJobStatus.Completed;
        await store.RecordAsync(job);

        var all = await store.GetRecentAsync();
        Assert.Single(all);
        Assert.Equal(RipJobStatus.Completed, all[0].Status);
    }

    [Fact]
    public async Task RoundTripsMultiDiscReleaseFields()
    {
        var store = NewStore();
        var disc1 = new RipJob
        {
            DriveIndex = 0, DiscName = "SET_D1", OutputDirectory = "/out/Set (2016)",
            Status = RipJobStatus.Completed, Titles = [],
            ReleaseKey = "Set (2016)", ReleaseTitle = "Set (2016)", DiscNumber = 1, DiscCount = 2,
        };
        var disc2 = new RipJob
        {
            DriveIndex = 0, DiscName = "SET_D2", OutputDirectory = "/out/Set (2016)",
            Status = RipJobStatus.Completed, Titles = [],
            ReleaseKey = "Set (2016)", ReleaseTitle = "Set (2016)", DiscNumber = 2, DiscCount = 2,
        };

        await store.RecordAsync(disc1);
        await store.RecordAsync(disc2);
        var all = await store.GetRecentAsync();

        Assert.Equal(2, all.Count);
        Assert.All(all, e => Assert.Equal("Set (2016)", e.ReleaseKey));
        Assert.All(all, e => Assert.Equal(2, e.DiscCount));
        Assert.Equal([2, 1], all.Select(e => e.DiscNumber)); // newest (disc 2) first
    }

    [Fact]
    public async Task SingleDiscRowsReadBackAsDiscCountOne()
    {
        var store = NewStore();
        await store.RecordAsync(SampleJob()); // SampleJob leaves release fields at defaults

        var entry = Assert.Single(await store.GetRecentAsync());
        Assert.Null(entry.ReleaseKey);
        Assert.Null(entry.DiscNumber);
        Assert.Equal(1, entry.DiscCount);
    }

    [Fact]
    public async Task PersistsAcrossStoreInstances()
    {
        await NewStore().RecordAsync(SampleJob());

        // A fresh store over the same data dir (simulates an app restart) still sees the row.
        var reopened = await NewStore().GetRecentAsync();

        Assert.Single(reopened);
    }

    [Fact]
    public async Task MigratesPreReleaseColumnsDatabaseAndReadsOldRows()
    {
        // Seed a DB with the original 9-column schema (no release columns) + one row.
        Directory.CreateDirectory(_dataDir);
        var dbPath = Path.Combine(_dataDir, "riparr-history.db");
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE rip_history (
                    Id TEXT PRIMARY KEY, DiscName TEXT NOT NULL, OutputDirectory TEXT NOT NULL, Status TEXT NOT NULL,
                    TitleCount INTEGER NOT NULL, CompletedTitleCount INTEGER NOT NULL, CreatedAt TEXT NOT NULL,
                    RecordedAt TEXT NOT NULL, TitlesJson TEXT NOT NULL);
                INSERT INTO rip_history VALUES
                    ('11111111-1111-1111-1111-111111111111', 'OLDDISC', '/out/Old', 'Completed', 1, 1,
                     '2020-01-01T00:00:00.0000000+00:00', '2020-01-01T00:00:00.0000000+00:00', '[]');
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        // Opening the store runs EnsureSchema -> ALTER TABLE ADD COLUMN for the new columns.
        var store = NewStore();

        // Old row reads back with single-disc defaults...
        var entry = Assert.Single(await store.GetRecentAsync());
        Assert.Equal("OLDDISC", entry.DiscName);
        Assert.Null(entry.ReleaseKey);
        Assert.Equal(1, entry.DiscCount);

        // ...and new multi-disc rows write + read fine against the migrated table.
        await store.RecordAsync(new RipJob
        {
            DriveIndex = 0, DiscName = "NEWDISC", OutputDirectory = "/out/New", Status = RipJobStatus.Completed,
            Titles = [], ReleaseKey = "New (2024)", ReleaseTitle = "New (2024)", DiscNumber = 2, DiscCount = 2,
        });
        var newest = (await store.GetRecentAsync())[0];
        Assert.Equal("New (2024)", newest.ReleaseKey);
        Assert.Equal(2, newest.DiscNumber);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
    }
}
