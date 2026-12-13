using System.Net.Http;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Status;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Status;

namespace Riparr.Tests;

// The worker's dispatch loop (per-drive FIFO, cross-drive parallelism), per-title status
// bookkeeping, and the staging-folder finalize/rename, with a fake MakeMKV client that writes a
// title*.mkv into whatever directory it's told to rip into (as makemkvcon does).
public class RipJobWorkerTests : IDisposable
{
    private readonly string _outDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    public RipJobWorkerTests() => Directory.CreateDirectory(_outDir);

    public void Dispose()
    {
        try { Directory.Delete(_outDir, recursive: true); } catch { /* best effort */ }
    }

    private RipJob NewJob(int driveIndex = 0, string namePrefix = "Movie", params int[] titleIndices) => new()
    {
        DriveIndex = driveIndex,
        DiscName = "TEST",
        OutputDirectory = _outDir,
        Titles = [.. titleIndices.Select(i => new RipJobTitle { TitleIndex = i, OutputFileName = $"{namePrefix} {i}" })],
    };

    private sealed class WorkerHarness : IAsyncDisposable
    {
        public ChannelRipJobQueue Queue { get; } = new();
        public InMemoryRipJobStore Store { get; } = new();
        public FakeDrives Drives { get; } = new();
        private readonly RipJobWorker _worker;

        public WorkerHarness(IMakeMkvClient makeMkv, RiparrOptions? options = null, RiparrEventHub? events = null,
            RipQueuePause? pause = null)
        {
            _worker = new RipJobWorker(
                Queue,
                Store,
                new FakeReleaseStore(),
                makeMkv,
                Drives,
                new StubHttpClientFactory(),
                TestOptionsMonitor.Of(options ?? new RiparrOptions()),
                NullLogger<RipJobWorker>.Instance,
                events: events,
                pause: pause);
        }

        public Task StartAsync() => _worker.StartAsync(CancellationToken.None);

        public static async Task WaitForTerminalAsync(params RipJob[] jobs)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (jobs.Any(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running) && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.True(condition(), "condition not reached within timeout");
        }

        public async ValueTask DisposeAsync() => await _worker.StopAsync(CancellationToken.None);
    }

    private async Task<RipJob> RunToTerminalAsync(IMakeMkvClient makeMkv, RipJob job, RiparrOptions? options = null)
    {
        await using var h = new WorkerHarness(makeMkv, options);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();
        await WorkerHarness.WaitForTerminalAsync(job);
        return job;
    }

    [Fact]
    public async Task RipsAndRenamesTitleToResolvedName()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(), NewJob(0, "Movie", 0));

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.True(File.Exists(Path.Combine(_outDir, "Movie 0.mkv")), "renamed output file should exist");
        Assert.NotNull(job.Progress);
        Assert.Equal(100, job.Progress!.OverallPercent);
        Assert.Empty(Directory.GetDirectories(_outDir, ".riparr-*"));
    }

    // Home Assistant's pause switch: a queued rip waits, still Queued, until the queue is resumed.
    [Fact]
    public async Task APausedQueueHoldsQueuedRipsUntilResumed()
    {
        var pause = new RipQueuePause();
        pause.Pause();
        var job = NewJob(0, "Movie", 0);

        await using var h = new WorkerHarness(new FakeMakeMkv(), pause: pause);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();

        await Task.Delay(300);
        Assert.Equal(RipJobStatus.Queued, job.Status);

        pause.Resume();
        await WorkerHarness.WaitForTerminalAsync(job);
        Assert.Equal(RipJobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task CancelingARipHeldByThePauseCancelsItWithoutTouchingTheDrive()
    {
        var pause = new RipQueuePause();
        pause.Pause();
        var job = NewJob(0, "Movie", 0);

        await using var h = new WorkerHarness(new FakeMakeMkv(), pause: pause);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();
        await WorkerHarness.WaitUntilAsync(() => h.Store.Get(job.Id) is not null || job.Status == RipJobStatus.Queued);

        job.Cancellation.Cancel();
        await WorkerHarness.WaitForTerminalAsync(job);

        Assert.Equal(RipJobStatus.Canceled, job.Status);
        Assert.Empty(h.Drives.Ejected);
    }

    // The status API's rip events: started when the worker picks the job up, then its outcome.
    [Fact]
    public async Task PublishesRipStartedAndCompletedEvents()
    {
        var hub = new RiparrEventHub();
        using var sub = hub.Subscribe();
        var job = NewJob(0, "Movie", 0, 1);

        await using (var h = new WorkerHarness(new FakeMakeMkv(), events: hub))
        {
            await h.Queue.EnqueueAsync(job);
            await h.StartAsync();
            await WorkerHarness.WaitForTerminalAsync(job);
        }

        List<RiparrEvent> events = [];
        while (sub.Reader.TryRead(out var e))
            if (e is not null) events.Add(e);

        Assert.Equal([RiparrEventTypes.RipStarted, RiparrEventTypes.RipCompleted], events.Select(e => e.Type));
        Assert.Equal(2, events[1].Data["titlesCompleted"]);
        Assert.NotNull(job.StartedAt);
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

        await RunToTerminalAsync(new FakeMakeMkv(), job);

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.True(
            File.Exists(Path.Combine(_outDir, "Season 01", "Show - S01E01 - Pilot.mkv")),
            "episode should be renamed into its season sub-folder");
    }

    [Fact]
    public async Task MarksJobFailedWhenATitleThrows()
    {
        var job = await RunToTerminalAsync(new FakeMakeMkv(throwOnTitle: 1), NewJob(0, "Movie", 0, 1));

        Assert.Equal(RipJobStatus.Failed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles[1].Status);
        Assert.NotNull(job.Titles[1].Error);
    }

    [Fact]
    public async Task JobsOnDifferentDrivesRunConcurrently()
    {
        var fake = new GatedMakeMkv();
        var job0 = NewJob(0, "Drive0", 0);
        var job1 = NewJob(1, "Drive1", 0);

        await using var h = new WorkerHarness(fake);
        await h.Queue.EnqueueAsync(job0);
        await h.Queue.EnqueueAsync(job1);
        await h.StartAsync();

        // Both rips must be in-flight at the same time before either is released.
        await WorkerHarness.WaitUntilAsync(() =>
            job0.Status == RipJobStatus.Running && job1.Status == RipJobStatus.Running);

        fake.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(job0, job1);
        Assert.Equal(RipJobStatus.Completed, job0.Status);
        Assert.Equal(RipJobStatus.Completed, job1.Status);
    }

    [Fact]
    public async Task JobsOnSameDriveStayFifo()
    {
        var fake = new GatedMakeMkv();
        var first = NewJob(0, "First", 0);
        var second = NewJob(0, "Second", 0);

        await using var h = new WorkerHarness(fake);
        await h.Queue.EnqueueAsync(first);
        await h.Queue.EnqueueAsync(second);
        await h.StartAsync();

        await WorkerHarness.WaitUntilAsync(() => first.Status == RipJobStatus.Running);
        // Give the dispatcher a beat: the second job must still be waiting for the drive.
        await Task.Delay(100);
        Assert.Equal(RipJobStatus.Queued, second.Status);

        fake.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(first, second);
        Assert.Equal(RipJobStatus.Completed, first.Status);
        Assert.Equal(RipJobStatus.Completed, second.Status);
    }

    [Fact]
    public async Task ParallelJobsSharingOutputDirectoryKeepTheirOwnFiles()
    {
        // Two discs of one release rip into the same media folder at the same time. Each must
        // finalize its own staging output - no stolen files, no " (2)" duplicates, no leftovers.
        var fake = new GatedMakeMkv();
        var disc1 = NewJob(0, "Disc1 Feature", 0);
        var disc2 = NewJob(1, "Disc2 Feature", 0);

        await using var h = new WorkerHarness(fake);
        await h.Queue.EnqueueAsync(disc1);
        await h.Queue.EnqueueAsync(disc2);
        await h.StartAsync();

        await WorkerHarness.WaitUntilAsync(() =>
            disc1.Status == RipJobStatus.Running && disc2.Status == RipJobStatus.Running);
        fake.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(disc1, disc2);

        Assert.Equal(RipJobStatus.Completed, disc1.Status);
        Assert.Equal(RipJobStatus.Completed, disc2.Status);
        Assert.True(File.Exists(Path.Combine(_outDir, "Disc1 Feature 0.mkv")));
        Assert.True(File.Exists(Path.Combine(_outDir, "Disc2 Feature 0.mkv")));
        Assert.Empty(Directory.GetFiles(_outDir, "* (2).mkv"));
        Assert.Empty(Directory.GetDirectories(_outDir, ".riparr-*"));
    }

    [Fact]
    public async Task EjectsOnSuccessButNotOnFailure()
    {
        var okJob = NewJob(0, "Ok", 0);
        await using (var h = new WorkerHarness(new FakeMakeMkv()))
        {
            await h.Queue.EnqueueAsync(okJob);
            await h.StartAsync();
            await WorkerHarness.WaitForTerminalAsync(okJob);
            // The eject follows the job's terminal status (after cleanup and the release write-back).
            await WorkerHarness.WaitUntilAsync(() => h.Drives.Ejected.Count > 0);
            Assert.Equal([0], h.Drives.Ejected);
        }

        var failJob = NewJob(1, "Bad", 0);
        await using (var h = new WorkerHarness(new FakeMakeMkv(throwOnTitle: 0)))
        {
            await h.Queue.EnqueueAsync(failJob);
            await h.StartAsync();
            await WorkerHarness.WaitForTerminalAsync(failJob);
            // Failed rip keeps the disc in so "Retry failed" can re-rip it.
            Assert.Empty(h.Drives.Ejected);
        }
    }

    [Fact]
    public async Task CanceledWhileQueuedNeverRipsAndDoesNotEject()
    {
        var fake = new GatedMakeMkv();
        var running = NewJob(0, "Running", 0);
        var queued = NewJob(0, "Queued", 0);

        await using var h = new WorkerHarness(fake);
        await h.Queue.EnqueueAsync(running);
        await h.Queue.EnqueueAsync(queued);
        await h.StartAsync();

        await WorkerHarness.WaitUntilAsync(() => running.Status == RipJobStatus.Running);
        queued.Cancellation.Cancel();
        fake.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(running, queued);

        Assert.Equal(RipJobStatus.Completed, running.Status);
        Assert.Equal(RipJobStatus.Canceled, queued.Status);
        Assert.All(queued.Titles, t => Assert.Equal(RipJobStatus.Canceled, t.Status));
        Assert.Equal([0], h.Drives.Ejected); // only the completed job ejected
    }

    // A failure outside any one title's rip must not leave the job "Running" or strand the drive's queue.
    [Fact]
    public async Task AnUnexpectedFailureFailsTheJobAndTheDrivesNextJobStillRuns()
    {
        var broken = NewJob(0, "Broken", 0, 1);
        var next = NewJob(0, "Next", 0);

        await using var h = new WorkerHarness(new ThrowsOnceBeforeRipping());
        await h.Queue.EnqueueAsync(broken);
        await h.Queue.EnqueueAsync(next);
        await h.StartAsync();
        await WorkerHarness.WaitForTerminalAsync(broken, next);

        Assert.Equal(RipJobStatus.Failed, broken.Status);
        Assert.NotNull(broken.CompletedAt);
        Assert.All(broken.Titles, t => Assert.Equal(RipJobStatus.Failed, t.Status));
        Assert.Contains("boom", broken.Titles[0].Error);
        Assert.Equal(RipJobStatus.Completed, next.Status);
        Assert.Empty(Directory.GetDirectories(_outDir, ".riparr-*"));
    }

    private sealed class ThrowsOnceBeforeRipping : IMakeMkvClient
    {
        private readonly FakeMakeMkv _inner = new();
        private int _calls;

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public bool DefersOutput(int driveIndex) =>
            Interlocked.Increment(ref _calls) == 1 ? throw new InvalidOperationException("boom") : false;
        public IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, CancellationToken ct = default) =>
            _inner.RipTitleAsync(driveIndex, titleIndex, dir, minLengthSec, selectionRule, ct);
    }

    // MakeMKV fake writing its default-named output into the directory it's told to rip into.
    private sealed class FakeMakeMkv(int? throwOnTitle = null) : IMakeMkvClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (throwOnTitle == titleIndex)
                throw new InvalidOperationException("MakeMKV ripping failed. Exit code: 5");

            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "title00.mkv"), "fake-mkv", ct);
            yield return new RipProgress(50, 50, "Saving to MKV file");
            await Task.Yield();
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }

    // ---- One-pass ripping ----

    /// <summary>Supports "all": writes MakeMKV-style "DISC_tNN.mkv" for every title of the disc, and counts runs.</summary>
    private sealed class OnePassMakeMkv(int[] discTitles, int? skip = null) : IMakeMkvClient
    {
        public int AllRuns { get; private set; }
        public int TitleRuns { get; private set; }
        public bool SupportsRipAll => true;
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            TitleRuns++;
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, $"DISC_t{titleIndex:00}.mkv"), "one", ct);
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }

        public async IAsyncEnumerable<RipProgress> RipAllAsync(
            int driveIndex, string dir, int minLengthSec, string? selectionRule = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            AllRuns++;
            Directory.CreateDirectory(dir);
            foreach (var i in discTitles.Where(i => i != skip))
                await File.WriteAllTextAsync(Path.Combine(dir, $"DISC_t{i:00}.mkv"), $"title {i}", ct);
            yield return new RipProgress(100, 100, "Saving all titles");
        }
    }

    private RipJob DvdJob(int[] discTitles, params int[] selected)
    {
        var job = NewJob(0, "Extra", selected);
        return new RipJob
        {
            DriveIndex = job.DriveIndex,
            DiscName = job.DiscName,
            OutputDirectory = job.OutputDirectory,
            Titles = job.Titles,
            // A DVD (no playlists) of small titles with a timed 90-second scan: one pass clearly wins.
            DiscInfo = new DiscInfo
            {
                ScanSeconds = 90,
                Titles = [.. discTitles.Select(i => new LocalTitle { Index = i, Duration = "0:01:00", Size = 30_000_000 })],
            },
        };
    }

    private static RiparrOptions OnePassOn() => new() { Features = new FeaturesOptions { OnePassRipping = true } };

    [Fact]
    public async Task OnePassRipsEverythingOnceAndKeepsOnlyTheSelectedTitles()
    {
        var mkv = new OnePassMakeMkv([0, 1, 2, 3]);

        var job = await RunToTerminalAsync(mkv, DvdJob([0, 1, 2, 3], 0, 2, 3), OnePassOn());

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.Equal((1, 0), (mkv.AllRuns, mkv.TitleRuns));
        Assert.All(job.Titles, t => Assert.Equal(RipJobStatus.Completed, t.Status));
        Assert.Equal("title 2", File.ReadAllText(job.Titles.Single(t => t.TitleIndex == 2).OutputPath!));
        // The unselected title 1 is gone with the staging folder; only the three kept titles remain.
        Assert.Equal(3, Directory.GetFiles(_outDir, "*.mkv").Length);
    }

    [Fact]
    public async Task OnePassMarksATitleMakeMkvDidNotWriteAsFailed()
    {
        var mkv = new OnePassMakeMkv([0, 1, 2], skip: 2);

        var job = await RunToTerminalAsync(mkv, DvdJob([0, 1, 2], 0, 2), OnePassOn());

        Assert.Equal(RipJobStatus.Failed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles.Single(t => t.TitleIndex == 0).Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles.Single(t => t.TitleIndex == 2).Status);
    }

    /// <summary>Writes titles 0 and 1, reports progress (MakeMKV now on title 1), then records what's left
    /// in staging before writing the rest.</summary>
    private sealed class SequentialOnePassMakeMkv : IMakeMkvClient
    {
        public string[] StagingAfterFirstProgress { get; private set; } = [];
        public bool SupportsRipAll => true;
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec, string? selectionRule = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipAllAsync(
            int driveIndex, string dir, int minLengthSec, string? selectionRule = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "DISC_t00.mkv"), "title 0", ct);
            await File.WriteAllTextAsync(Path.Combine(dir, "DISC_t01.mkv"), "partial", ct);
            yield return new RipProgress(10, 50, "Saving to MKV file");
            StagingAfterFirstProgress = [.. Directory.GetFiles(dir, "*.mkv").Select(Path.GetFileName)!];
            await File.WriteAllTextAsync(Path.Combine(dir, "DISC_t01.mkv"), "title 1", ct);
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }

    [Fact]
    public async Task OnePassFinalizesEachTitleOnceMakeMkvMovesPastIt()
    {
        var mkv = new SequentialOnePassMakeMkv();

        var job = await RunToTerminalAsync(mkv, DvdJob([0, 1], 0, 1), OnePassOn());

        // Title 0 was moved out (and marked complete) while title 1 was still being written.
        Assert.Equal(["DISC_t01.mkv"], mkv.StagingAfterFirstProgress);
        Assert.All(job.Titles, t => Assert.Equal(RipJobStatus.Completed, t.Status));
        Assert.Equal("title 1", File.ReadAllText(job.Titles.Single(t => t.TitleIndex == 1).OutputPath!));
    }

    [Fact]
    public async Task OnePassCanBeSwitchedOff()
    {
        var mkv = new OnePassMakeMkv([0, 1, 2, 3]);

        await RunToTerminalAsync(mkv, DvdJob([0, 1, 2, 3], 0, 2, 3), new RiparrOptions { Features = new FeaturesOptions { OnePassRipping = false } });

        Assert.Equal((0, 3), (mkv.AllRuns, mkv.TitleRuns));
    }

    // Title 0 writes a partial file and then fails; any other title exits cleanly without writing
    // anything (as makemkvcon can with exit code 0).
    private sealed class PartialThenSilentMakeMkv : IMakeMkvClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Directory.CreateDirectory(dir);
            if (titleIndex == 0)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, "title_t00.mkv"), "partial", ct);
                throw new InvalidOperationException("MakeMKV ripping failed. Exit code: 5");
            }
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }

    // Fake whose rips block until released, to hold jobs in Running and observe concurrency.
    private sealed class GatedMakeMkv : IMakeMkvClient
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseAll() => _gate.TrySetResult();

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new RipProgress(0, 0, "Saving to MKV file");
            await _gate.Task.WaitAsync(ct);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "title00.mkv"), "fake-mkv", ct);
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }
    }

    // ---- Rips whose files arrive later (a Riparr Agent uploading while the next title rips) ----

    /// <summary>Each title's rip ends at once; its file arrives when the test lets it (or fails to).</summary>
    private sealed class DeferringMakeMkv : IMakeMkvClient
    {
        public Dictionary<int, TaskCompletionSource> Gates { get; } = [];
        public List<int> Ripped { get; } = [];
        public int? FailUpload { get; init; }

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string dir, int minLengthSec,
            string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            lock (Ripped) Ripped.Add(titleIndex);
            lock (Gates) Gates[titleIndex] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Task.Yield();
            yield return new RipProgress(100, 100, "Saving to MKV file");
        }

        public bool DefersOutput(int driveIndex) => true;

        public Task<string>? WaitForOutputAsync(
            int driveIndex, int titleIndex, string outDir, Action<RipProgress>? progress, CancellationToken ct = default)
        {
            TaskCompletionSource gate;
            lock (Gates) gate = Gates[titleIndex];
            return Arrive();

            async Task<string> Arrive()
            {
                await gate.Task.WaitAsync(ct);
                if (FailUpload == titleIndex) throw new InvalidOperationException("Lost the connection to Laptop.");
                Directory.CreateDirectory(outDir);
                var path = Path.Combine(outDir, $"DISC_t{titleIndex:00}.mkv");
                await File.WriteAllTextAsync(path, "fake-mkv", ct);
                return path;
            }
        }

        public void ReleaseAll()
        {
            lock (Gates) foreach (var g in Gates.Values) g.TrySetResult();
        }
    }

    [Fact]
    public async Task Titles_whose_files_arrive_later_rip_back_to_back_and_free_the_drive_before_the_uploads_finish()
    {
        var makeMkv = new DeferringMakeMkv();
        var job = NewJob(0, "Movie", 0, 1, 2);
        await using var h = new WorkerHarness(makeMkv);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();

        // Every title has been read without waiting for any upload; the disc is out and the drive free...
        await WorkerHarness.WaitUntilAsync(() => job.DiscReleased);
        Assert.Equal([0, 1, 2], makeMkv.Ripped);
        Assert.Equal([0], h.Drives.Ejected);
        // ...while the job still waits for its files, and says so rather than show MakeMKV's last "100%".
        Assert.Equal(RipJobStatus.Running, job.Status);
        Assert.Equal("Waiting for the agent to upload", job.Progress?.CurrentOp);

        makeMkv.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(job);

        Assert.Equal(RipJobStatus.Completed, job.Status);
        Assert.All(job.Titles, t => Assert.Equal(RipJobStatus.Completed, t.Status));
        Assert.True(File.Exists(Path.Combine(_outDir, "Movie 0.mkv")));
        Assert.True(File.Exists(Path.Combine(_outDir, "Movie 2.mkv")));
        // Ejected once, not again at the end.
        Assert.Equal([0], h.Drives.Ejected);
    }

    [Fact]
    public async Task A_title_whose_file_never_arrives_fails_and_the_rest_complete()
    {
        var makeMkv = new DeferringMakeMkv { FailUpload = 1 };
        var job = NewJob(0, "Movie", 0, 1);
        await using var h = new WorkerHarness(makeMkv);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();
        await WorkerHarness.WaitUntilAsync(() => job.DiscReleased);

        makeMkv.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(job);

        Assert.Equal(RipJobStatus.Failed, job.Status);
        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles[1].Status);
        Assert.Contains("Lost the connection", job.Titles[1].Error);
    }

    // The disc is out and the agent is still uploading the last job's files: the next disc in that drive rips
    // straight away instead of queuing behind the uploads.
    [Fact]
    public async Task The_next_disc_rips_while_the_last_one_is_still_uploading()
    {
        var makeMkv = new DeferringMakeMkv();
        var first = NewJob(0, "First", 0, 1);
        var second = NewJob(0, "Second", 5);
        await using var h = new WorkerHarness(makeMkv);
        await h.Queue.EnqueueAsync(first);
        await h.Queue.EnqueueAsync(second);
        await h.StartAsync();

        await WorkerHarness.WaitUntilAsync(() => first.DiscReleased);
        await WorkerHarness.WaitUntilAsync(() => second.DiscReleased);
        Assert.Equal([0, 1, 5], makeMkv.Ripped);
        // Both still waiting on their uploads, side by side.
        Assert.Equal(RipJobStatus.Running, first.Status);
        Assert.Equal(RipJobStatus.Running, second.Status);

        makeMkv.ReleaseAll();
        await WorkerHarness.WaitForTerminalAsync(first, second);
        Assert.Equal(RipJobStatus.Completed, first.Status);
        Assert.Equal(RipJobStatus.Completed, second.Status);
        Assert.True(File.Exists(Path.Combine(_outDir, "First 1.mkv")));
        Assert.True(File.Exists(Path.Combine(_outDir, "Second 5.mkv")));
    }

    // A job that has let go of its drive but is still uploading isn't forgotten at shutdown: stopping waits for it,
    // and it ends canceled rather than left running.
    [Fact]
    public async Task Stopping_waits_for_a_job_that_is_only_uploading()
    {
        var makeMkv = new DeferringMakeMkv();
        var job = NewJob(0, "Movie", 0);
        var h = new WorkerHarness(makeMkv);
        await h.Queue.EnqueueAsync(job);
        await h.StartAsync();
        await WorkerHarness.WaitUntilAsync(() => job.DiscReleased);

        await h.DisposeAsync();

        Assert.Equal(RipJobStatus.Canceled, job.Status);
        Assert.NotNull(job.CompletedAt);
    }

    private sealed class FakeDrives : IDriveService
    {
        public List<int> Ejected { get; } = [];

        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpticalDrive>>([]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            Task.FromResult<DiscStructure?>(null);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default)
        {
            lock (Ejected) Ejected.Add(driveIndex);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FakeReleaseStore : IReleaseStore
    {
        public Task UpsertAsync(Release release, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default) =>
            Task.FromResult<Release?>(null);
        public Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Release>>([]);
        public Task<Release?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default) =>
            Task.FromResult<Release?>(null);
        public Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default) =>
            Task.FromResult<Release?>(null);
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    // A name collision renames the new file to " (2)"; the job must record where it really landed so the
    // release points at the new rip, not the older file that kept the plain name.
    [Fact]
    public async Task RecordsCollisionRenamedOutputPath()
    {
        File.WriteAllText(Path.Combine(_outDir, "Movie 0.mkv"), "older rip");

        var job = await RunToTerminalAsync(new FakeMakeMkv(), NewJob(0, "Movie", 0));

        Assert.Equal(RipJobStatus.Completed, job.Titles[0].Status);
        Assert.Equal(Path.Combine(_outDir, "Movie 0 (2).mkv"), job.Titles[0].OutputPath);
        Assert.Equal("older rip", File.ReadAllText(Path.Combine(_outDir, "Movie 0.mkv")));
    }

    // A failed title's partial file must not be picked up as the next title's output.
    [Fact]
    public async Task FailedTitlesPartialIsNotFinalizedAsNextTitle()
    {
        var job = await RunToTerminalAsync(new PartialThenSilentMakeMkv(), NewJob(0, "Movie", 0, 1));

        Assert.Equal(RipJobStatus.Failed, job.Titles[0].Status);
        Assert.Equal(RipJobStatus.Failed, job.Titles[1].Status);
        Assert.False(File.Exists(Path.Combine(_outDir, "Movie 1.mkv")), "the partial was moved as title 1");
    }

    [Fact]
    public void ApplyRipResultsPrefersRecordedOutputPath()
    {
        var release = new Release
        {
            Discs = [new ReleaseDisc { ContentHash = "H", Titles = [new ReleaseTitle { Index = 0, Included = true }] }],
        };
        var renamed = Path.Combine(_outDir, "Movie 0 (2).mkv");
        var title = new RipJobTitle { TitleIndex = 0, OutputFileName = "Movie 0", Status = RipJobStatus.Completed, OutputPath = renamed };

        release.ApplyRipResults("H", _outDir, [title]);

        Assert.Equal(renamed, release.Discs[0].Titles[0].OutputPath);
    }
}
