using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;
using Ripper.Infrastructure.Jobs;

namespace Ripper.Tests;

// The worker's dequeue loop + per-title status bookkeeping, with a fake MakeMKV client.
public class RipJobWorkerTests
{
    private static RipJob NewJob(params int[] titleIndices) => new()
    {
        DriveIndex = 0,
        DiscName = "TEST",
        OutputDirectory = "out",
        Titles = [.. titleIndices.Select(i => new RipJobTitle { TitleIndex = i, OutputFileName = $"t{i}" })],
    };

    private static async Task<RipJob> RunToTerminalAsync(IMakeMkvClient makeMkv, RipJob job)
    {
        var queue = new ChannelRipJobQueue();
        var store = new InMemoryRipJobStore();
        var worker = new RipJobWorker(queue, store, makeMkv, Options.Create(new RipperOptions()), NullLogger<RipJobWorker>.Instance);

        await queue.EnqueueAsync(job);
        await worker.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (job.Status is RipJobStatus.Queued or RipJobStatus.Running && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        await worker.StopAsync(CancellationToken.None);
        return job;
    }

    [Fact]
    public async Task DequeuesJobAndCompletesAllTitles()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(), NewJob(0, 1));

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.All(job.Titles, t => Assert.Equal(RipJobStatus.Completed, t.Status));
        Assert.NotNull(job.Progress);
        Assert.Equal(100, job.Progress!.OverallPercent); // last progress from the stream
    }

    [Fact]
    public async Task MarksJobFailedWhenATitleThrows()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(throwOnTitle: 1), NewJob(0, 1));

        Assert.Equal(RipJobStatus.Failed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles[1].Status);
        Assert.NotNull(job.Titles[1].Error);
    }

    private sealed class FakeMakeMkv(int? throwOnTitle = null) : IMakeMkvClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string outDir, int minLengthSec,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (throwOnTitle == titleIndex) throw new InvalidOperationException("MakeMKV ripping failed. Exit code: 5");
            yield return new RipProgress(50, 50, "Saving to MKV file");
            await Task.Yield();
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }
}
