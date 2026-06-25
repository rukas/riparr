using Microsoft.Extensions.Logging.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;
using Ripper.Infrastructure.History;

namespace Ripper.Tests;

public class SqliteRipHistoryStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "ripper-tests", Guid.NewGuid().ToString("N"));

    private SqliteRipHistoryStore NewStore()
    {
        var options = TestOptionsMonitor.Of(new RipperOptions { DataPath = _dataDir });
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
    public async Task PersistsAcrossStoreInstances()
    {
        await NewStore().RecordAsync(SampleJob());

        // A fresh store over the same data dir (simulates an app restart) still sees the row.
        var reopened = await NewStore().GetRecentAsync();

        Assert.Single(reopened);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
    }
}
