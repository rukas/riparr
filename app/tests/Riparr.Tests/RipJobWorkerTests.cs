using System.Net.Http;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Jobs;

namespace Riparr.Tests;

// The worker's dequeue loop, per-title status bookkeeping, and post-rip rename, with a fake MakeMKV
// client that produces a title*.mkv into a real temp directory.
public class RipJobWorkerTests : IDisposable
{
    private readonly string _outDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    public RipJobWorkerTests() => Directory.CreateDirectory(_outDir);

    public void Dispose()
    {
        try { Directory.Delete(_outDir, recursive: true); } catch { /* best effort */ }
    }

    private RipJob NewJob(params int[] titleIndices) => new()
    {
        DriveIndex = 0,
        DiscName = "TEST",
        OutputDirectory = _outDir,
        Titles = [.. titleIndices.Select(i => new RipJobTitle { TitleIndex = i, OutputFileName = $"Movie {i}" })],
    };

    private static async Task<RipJob> RunToTerminalAsync(IMakeMkvClient makeMkv, RipJob job)
    {
        var queue = new ChannelRipJobQueue();
        await queue.EnqueueAsync(job);

        var worker = new RipJobWorker(
            queue,
            new InMemoryRipJobStore(),
            new FakeHistory(),
            makeMkv,
            new FakeDrives(),
            new StubHttpClientFactory(),
            TestOptionsMonitor.Of(new RiparrOptions()),
            NullLogger<RipJobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (job.Status is RipJobStatus.Queued or RipJobStatus.Running && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await worker.StopAsync(CancellationToken.None);
        return job;
    }

    [Fact]
    public async Task RipsAndRenamesTitleToResolvedName()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(_outDir), NewJob(0));

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.True(File.Exists(Path.Combine(_outDir, "Movie 0.mkv")), "renamed output file should exist");
        Assert.True(File.Exists(Path.Combine(_outDir, "title_mapping.csv")), "metadata csv should be written");
        Assert.NotNull(job.Progress);
        Assert.Equal(100, job.Progress!.OverallPercent);
    }

    [Fact]
    public async Task CreatesSeasonSubfolderForEpisodeRelativePath()
    {
        var job = new RipJob
        {
            DriveIndex = 0,
            DiscName = "TEST",
            OutputDirectory = _outDir,
            Titles = [new RipJobTitle { TitleIndex = 0, OutputFileName = "Season 01/Show - S01E01 - Pilot" }],
        };

        await RunToTerminalAsync(new FakeMakeMkv(_outDir), job);

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.True(
            File.Exists(Path.Combine(_outDir, "Season 01", "Show - S01E01 - Pilot.mkv")),
            "episode should be renamed into its season sub-folder");
    }

    [Fact]
    public async Task MarksJobFailedWhenATitleThrows()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(_outDir, throwOnTitle: 1), NewJob(0, 1));

        Assert.Equal(RipJobStatus.Failed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles[1].Status);
        Assert.NotNull(job.Titles[1].Error);
    }

    private sealed class FakeMakeMkv(string outDir, int? throwOnTitle = null) : IMakeMkvClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (throwOnTitle == titleIndex)
                throw new InvalidOperationException("MakeMKV ripping failed. Exit code: 5");

            // Simulate MakeMKV writing its default-named output file.
            await File.WriteAllTextAsync(Path.Combine(outDir, "title00.mkv"), "fake-mkv", ct);
            yield return new RipProgress(50, 50, "Saving to MKV file");
            await Task.Yield();
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }

    private sealed class FakeDrives : IDriveService
    {
        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpticalDrive>>([]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            Task.FromResult<DiscStructure?>(null);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FakeHistory : IRipHistoryStore
    {
        public Task RecordAsync(RipJob job, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RipHistoryEntry>> GetRecentAsync(int limit = 200, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RipHistoryEntry>>([]);
    }
}
