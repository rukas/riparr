using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Status;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;
using Riparr.Infrastructure.Status;

namespace Riparr.Tests;

// The status API behind the Home Assistant integration: progress/ETA math, the snapshot mapping, the
// drive-board event diff, the API key check, the JSON contract, and the event stream loop.
public class StatusApiTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 20, 0, 0, TimeSpan.Zero);

    private static RipJob Job(int drive = 0, bool onePass = false, params (RipJobStatus Status, long Size)[] titles) => new()
    {
        DriveIndex = drive,
        DiscName = "HEAT_DISC_1",
        ReleaseTitle = "Heat (1995)",
        OutputDirectory = "out",
        Titles = [.. titles.Select((t, i) => new RipJobTitle { TitleIndex = i, OutputFileName = $"t{i}", Status = t.Status, Size = t.Size })],
        OnePass = onePass,
    };

    private static DriveStatus Drive(int index, DriveDiscState state, string? label = null, string? error = null) =>
        new(index, $"Drive {index}", null, state, label, Error: error);

    // ---- progress / ETA ----

    [Fact]
    public void OnePassIsZeroUntilSavingThenUsesMakeMkvsTotal()
    {
        var job = Job(onePass: true, titles: [(RipJobStatus.Running, 0), (RipJobStatus.Running, 0)]);
        job.Status = RipJobStatus.Running;

        job.Progress = new RipProgress(80, 80, "Opening", "Opening Blu-ray disc");
        Assert.Equal(0, RipJobProgress.Percent(job));

        job.Progress = new RipProgress(10, 37, "Saving", "Saving all titles to MKV files");
        Assert.Equal(37, RipJobProgress.Percent(job));
    }

    [Fact]
    public void PerTitleCountsFinishedTitlesPlusTheRunningOne()
    {
        // Sizes unknown: every title weighs the same.
        var job = Job(titles: [(RipJobStatus.Completed, 0), (RipJobStatus.Running, 0), (RipJobStatus.Queued, 0), (RipJobStatus.Queued, 0)]);
        job.Status = RipJobStatus.Running;
        job.Progress = new RipProgress(50, 0, "Saving", "Saving to MKV file");

        Assert.Equal(38, RipJobProgress.Percent(job)); // (1 + 0.5) / 4
    }

    // Seen on a real per-title rip: each title's prep steps fill the current bar before it's written, which
    // read as the main feature 64% done (and a 19-second ETA) before a byte was saved.
    [Fact]
    public void PerTitleIgnoresTheBarWhileATitleIsBeingPrepared()
    {
        var job = Job(titles: [(RipJobStatus.Running, 30_000), (RipJobStatus.Queued, 100)]);
        job.Status = RipJobStatus.Running;

        job.Progress = new RipProgress(64, 64, "Processing titles", "Saving to MKV file");
        Assert.Equal(0, RipJobProgress.Percent(job));
        job.Progress = new RipProgress(90, 90, "Analyzing seamless segments", "Saving to MKV file");
        Assert.Equal(0, RipJobProgress.Percent(job));
        job.Progress = new RipProgress(40, 0, "Opening Blu-ray disc", "Opening Blu-ray disc");
        Assert.Equal(0, RipJobProgress.Percent(job));

        job.Progress = new RipProgress(50, 50, "Saving to MKV file", "Saving to MKV file");
        Assert.Equal(50, RipJobProgress.Percent(job));
    }

    // Seen on a real rip: 17 of 18 titles done, the last small one at 20%, read "100%".
    [Fact]
    public void NeverReads100UntilTheRipHasCompleted()
    {
        var job = Job(titles: [(RipJobStatus.Completed, 31_400), (RipJobStatus.Running, 10)]);
        job.Status = RipJobStatus.Running;
        job.Progress = new RipProgress(20, 20, "Saving to MKV file", "Saving to MKV file");
        Assert.Equal(99, RipJobProgress.Percent(job));

        job.Status = RipJobStatus.Completed;
        Assert.Equal(100, RipJobProgress.Percent(job));
    }

    [Fact]
    public void PerTitleIsWeightedBySizeWhenEverySizeIsKnown()
    {
        // A 30 GB feature done and a 10 GB extra half done: (30 + 5) / 40.
        var job = Job(titles: [(RipJobStatus.Completed, 30_000), (RipJobStatus.Running, 10_000)]);
        job.Status = RipJobStatus.Running;
        job.Progress = new RipProgress(50, 0, "Saving", "Saving to MKV file");

        Assert.Equal(88, RipJobProgress.Percent(job));
    }

    [Fact]
    public void EtaExtrapolatesFromElapsedTime()
    {
        var job = Job(onePass: true, titles: [(RipJobStatus.Running, 0)]);
        job.Status = RipJobStatus.Running;
        job.StartedAt = Now.AddMinutes(-10);
        job.Progress = new RipProgress(0, 25, "Saving", "Saving all titles to MKV files");

        Assert.Equal(30 * 60, RipJobProgress.EtaSeconds(job, Now)); // 10 min for 25% → 30 min left
    }

    [Fact]
    public void EtaIsNullWhenTooEarlyOrNotRunning()
    {
        var job = Job(onePass: true, titles: [(RipJobStatus.Running, 0)]);
        job.Status = RipJobStatus.Running;
        job.StartedAt = Now.AddMinutes(-1);
        job.Progress = new RipProgress(0, 2, "Saving", "Saving all titles to MKV files");
        Assert.Null(RipJobProgress.EtaSeconds(job, Now));

        job.Status = RipJobStatus.Queued;
        job.Progress = new RipProgress(0, 50, "Saving", "Saving all titles to MKV files");
        Assert.Null(RipJobProgress.EtaSeconds(job, Now));
    }

    // ---- snapshot ----

    [Fact]
    public void ComposeAttachesEachDrivesActiveJobAndCountsTheQueue()
    {
        var running = Job(drive: 0, titles: [(RipJobStatus.Running, 0)]);
        running.Status = RipJobStatus.Running;
        var queued = Job(drive: 1, titles: [(RipJobStatus.Queued, 0)]);
        var done = Job(drive: 0, titles: [(RipJobStatus.Completed, 0)]);
        done.Status = RipJobStatus.Completed;
        done.CompletedAt = Now.AddMinutes(-5);

        var status = StatusComposer.Compose(
            "1.0.0", new StatusHealth(true, true), [],
            [Drive(0, DriveDiscState.Ripping, "Heat (1995)"), Drive(1, DriveDiscState.Scanned), Drive(2, DriveDiscState.NoDisc)],
            [running, queued, done], new StatusReleaseCounts(0, 0, 0, 0), Now);

        Assert.Equal(running.Id, status.Drives[0].Job?.Id);
        Assert.Equal(queued.Id, status.Drives[1].Job?.Id);
        Assert.Null(status.Drives[2].Job);
        Assert.Equal(new StatusQueue(1, 1), status.Queue);
        Assert.Equal(done.Id, status.LastRip?.Id);
        Assert.Equal("Heat (1995)", status.LastRip?.Release);
        Assert.True(status.Drives[0].Identified);
        Assert.Equal("disc_hash", status.Drives[0].MatchedBy);
        Assert.False(status.Drives[1].Identified);
    }

    [Fact]
    public void LibraryIsLowOnlyBelowAConfiguredFloor()
    {
        Assert.False(new StatusLibrary("movies", "m", 10, 0).Low);
        Assert.False(new StatusLibrary("movies", "m", null, 100).Low);
        Assert.True(new StatusLibrary("movies", "m", 10, 100).Low);
        Assert.False(new StatusLibrary("movies", "m", 200, 100).Low);
    }

    [Fact]
    public void StagingIsListedWithHowMuchItHolds()
    {
        var root = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Some Disc"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "Some Disc", "title_t00.mkv"), new byte[3000]);
            File.WriteAllBytes(Path.Combine(root, "loose.mkv"), new byte[500]);
            var options = new Riparr.Core.Configuration.RiparrOptions();
            options.Output.IdentifyPath = root;

            var staging = Assert.Single(StatusSnapshotService.Libraries(options), l => l.Name == "identify");

            Assert.Equal(3500, staging.UsedBytes);
            Assert.NotNull(staging.FreeBytes);
            Assert.All(StatusSnapshotService.Libraries(options).Where(l => l.Name != "identify"), l => Assert.Null(l.UsedBytes));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StagingThatDoesNotExistYetHoldsNothing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
        Assert.Equal(0, StatusSnapshotService.FolderSize(missing));
    }

    [Fact]
    public void ReleaseAttentionFollowsTheContributionWorkflow()
    {
        Release Ripped(string? name) => new()
        {
            Status = ReleaseStatus.Ripped,
            Discs = [new ReleaseDisc { Titles = [new ReleaseTitle { DiscDbName = name }] }],
        };

        Assert.Equal(ReleaseAttention.NeedsNaming, StatusComposer.AttentionOf(Ripped(null)));
        Assert.NotEqual(ReleaseAttention.NeedsNaming, StatusComposer.AttentionOf(Ripped("Heat")));

        var notRipped = Ripped(null);
        notRipped.Status = ReleaseStatus.Scanned;
        Assert.Equal(ReleaseAttention.None, StatusComposer.AttentionOf(notRipped));

        var identified = Ripped(null);
        identified.Identified = true;
        Assert.Equal(ReleaseAttention.None, StatusComposer.AttentionOf(identified));

        var skipped = Ripped(null);
        skipped.ContributionSkipped = true;
        Assert.Equal(ReleaseAttention.None, StatusComposer.AttentionOf(skipped));

        Assert.Equal(1, StatusComposer.CountReleases([Ripped(null), identified, skipped]).NeedsNaming);
    }

    // ---- last rip ----

    private static Release RippedRelease(string title, DateTimeOffset updated, DateTimeOffset? rippedAt, RipDiscState state = RipDiscState.Ripped) => new()
    {
        MediaTitle = title,
        Year = 2000,
        UpdatedAt = updated,
        Discs = [new ReleaseDisc { RipState = state, RippedAt = rippedAt }],
    };

    [Fact]
    public void LastRipFromHistoryPrefersWhenTheDiscWasRipped()
    {
        // B was edited (named) after A was ripped; A's disc ripped more recently than B's.
        var a = RippedRelease("A", updated: Now.AddDays(-2), rippedAt: Now.AddHours(-1));
        var b = RippedRelease("B", updated: Now.AddMinutes(-5), rippedAt: Now.AddDays(-3));
        var notRipped = RippedRelease("C", updated: Now, rippedAt: null, RipDiscState.NotRipped);

        var last = StatusComposer.LastRipFromHistory([a, b, notRipped]);

        Assert.Equal("A (2000)", last?.Release);
        Assert.Equal(Now.AddHours(-1), last?.CompletedAt);
        Assert.Equal(RipJobStatus.Completed, last?.Status);
    }

    [Fact]
    public void LastRipFromHistoryFallsBackToUpdatedAtForOlderRips()
    {
        var old = RippedRelease("Old", updated: Now.AddDays(-1), rippedAt: null, RipDiscState.Partial);
        var last = StatusComposer.LastRipFromHistory([old]);
        Assert.Equal(Now.AddDays(-1), last?.CompletedAt);
        Assert.Equal(RipJobStatus.Failed, last?.Status);
    }

    [Fact]
    public void LastRipFromHistoryDatesOlderRipsByTheirFilesBeforeEdits()
    {
        // Both ripped before RippedAt existed. A was edited (renamed) after B was ripped; the files say B is newer.
        var a = RippedRelease("A", updated: Now.AddMinutes(-5), rippedAt: null);
        var b = RippedRelease("B", updated: Now.AddDays(-1), rippedAt: null);
        var fileTimes = new Dictionary<Release, DateTimeOffset> { [a] = Now.AddDays(-3), [b] = Now.AddHours(-2) };

        var last = StatusComposer.LastRipFromHistory([a, b], (r, _) => fileTimes[r]);

        Assert.Equal("B (2000)", last?.Release);
        Assert.Equal(Now.AddHours(-2), last?.CompletedAt);
    }

    [Fact]
    public void ComposeUsesHistoryOnlyUntilARipFinishesSinceStartup()
    {
        var history = new StatusLastRip(Guid.NewGuid(), "Before restart", null, RipJobStatus.Completed, Now.AddHours(-1), null, null);
        Assert.Equal("Before restart", Compose([]).LastRip?.Release);

        var done = Job(titles: [(RipJobStatus.Completed, 0)]);
        done.Status = RipJobStatus.Completed;
        done.CompletedAt = Now.AddMinutes(-1);
        Assert.Equal("Heat (1995)", Compose([done]).LastRip?.Release);

        RiparrStatus Compose(IReadOnlyList<RipJob> jobs) => StatusComposer.Compose(
            "1.0.0", new StatusHealth(true, true), [], [], jobs, new StatusReleaseCounts(0, 0, 0, 0), Now, history);
    }

    [Fact]
    public void ApplyRipResultsRecordsWhenTheDiscWasRipped()
    {
        var release = new Release { Discs = [new ReleaseDisc { ContentHash = "h", Titles = [new ReleaseTitle { Index = 0 }] }] };

        release.ApplyRipResults("h", "out", [new RipJobTitle { TitleIndex = 0, OutputFileName = "t", Status = RipJobStatus.Canceled }]);
        Assert.Null(release.Discs[0].RippedAt);

        release.ApplyRipResults("h", "out", [new RipJobTitle { TitleIndex = 0, OutputFileName = "t", Status = RipJobStatus.Completed }]);
        Assert.NotNull(release.Discs[0].RippedAt);
    }

    // ---- queue pause ----

    [Fact]
    public async Task PauseHoldsWaitersUntilResumedAndSaysSo()
    {
        var pause = new RipQueuePause();
        var changes = 0;
        pause.Changed += () => changes++;
        Assert.True(pause.WaitUntilResumedAsync(CancellationToken.None).IsCompleted);

        pause.Pause();
        pause.Pause(); // already paused: no second change
        var waiting = pause.WaitUntilResumedAsync(CancellationToken.None);
        Assert.True(pause.IsPaused);
        Assert.False(waiting.IsCompleted);

        pause.Resume();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pause.IsPaused);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void StatusReportsAPausedQueue()
    {
        var status = StatusComposer.Compose("1.0.0", new StatusHealth(true, true), [], [], [],
            new StatusReleaseCounts(0, 0, 0, 0), Now, queuePaused: true);

        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        Assert.True(doc.RootElement.GetProperty("queue").GetProperty("paused").GetBoolean());
    }

    // ---- Riparr Agents ----

    [Fact]
    public void Agent_drives_say_which_pc_they_are_in_and_an_uploading_rip_says_its_disc_is_out()
    {
        var drive = Drive(0, DriveDiscState.Scanned) with { Source = "a1b2", SourceName = "Laptop" };
        var job = new RipJob
        {
            DriveIndex = 0, DiscName = "D", OutputDirectory = "out", Titles = [],
            Status = RipJobStatus.Running, StartedAt = Now, DiscReleased = true,
        };

        var status = StatusComposer.Compose("1.0.0", new StatusHealth(true, true), [], [drive], [job],
            new StatusReleaseCounts(0, 0, 0, 0), Now);

        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        var json = doc.RootElement.GetProperty("drives")[0];
        Assert.Equal("a1b2", json.GetProperty("source").GetString());
        Assert.Equal("Laptop", json.GetProperty("sourceName").GetString());
        Assert.True(json.GetProperty("job").GetProperty("discReleased").GetBoolean());
        Assert.Equal("offline", JsonDocument.Parse(StatusJson.Serialize(DriveDiscState.Offline)).RootElement.GetString());
    }

    // ---- drive aliases ----

    [Fact]
    public void DrivesCarryTheirAliasAndHardware()
    {
        var hardware = new DriveHardwareInfo("ASUS", "BW-16D1HT", "3.10", "KZ123", Connection: "USB");
        var aliased = Drive(0, DriveDiscState.NoDisc) with { HardwareId = "BW-16D1HT#KZ123", Alias = "Upstairs", Hardware = hardware };
        // Identical enclosures sharing one bridge serial: the serial says nothing about the drive.
        var shared = Drive(1, DriveDiscState.NoDisc) with { HardwareId = "pnp:usbstor-1", Hardware = hardware with { SerialShared = true } };

        var status = StatusComposer.Compose("1.0.0", new StatusHealth(true, true), [], [aliased, shared], [],
            new StatusReleaseCounts(0, 0, 0, 0), Now);

        Assert.Equal(("Upstairs", "Upstairs", "BW-16D1HT#KZ123"), (status.Drives[0].Alias, status.Drives[0].DisplayName, status.Drives[0].HardwareId));
        Assert.Equal("KZ123", status.Drives[0].Hardware?.Serial);
        Assert.Equal("Drive 1", status.Drives[1].DisplayName);
        Assert.Null(status.Drives[1].Hardware?.Serial);

        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        Assert.Equal("Upstairs", doc.RootElement.GetProperty("drives")[0].GetProperty("displayName").GetString());
    }

    [Fact]
    public void DriveEventsNameTheDriveByItsAlias()
    {
        var before = Drive(0, DriveDiscState.NoDisc) with { HardwareId = "hw", Alias = "Upstairs" };
        var after = before with { State = DriveDiscState.Reading };

        var e = Assert.Single(RiparrEvents.ForDrives([before], [after], Now));

        Assert.Equal(("Upstairs", "Upstairs", "hw"), (e.Data["driveName"], e.Data["driveAlias"], e.Data["hardwareId"]));
    }

    // ---- busy and release tasks ----

    private static RiparrStatus StatusWith(
        IReadOnlyList<DriveStatus>? drives = null, IReadOnlyList<RipJob>? jobs = null, IReadOnlyList<StatusTask>? tasks = null) =>
        StatusComposer.Compose("1.0.0", new StatusHealth(true, true), [], drives ?? [], jobs ?? [],
            new StatusReleaseCounts(0, 0, 0, 0), Now, tasks: tasks);

    [Fact]
    public void BusyCountsRipsDiscReadsAndReleaseTasks()
    {
        Assert.False(StatusWith(drives: [Drive(0, DriveDiscState.NoDisc), Drive(1, DriveDiscState.Scanned)]).Busy);
        Assert.True(StatusWith(drives: [Drive(0, DriveDiscState.Scanning)]).Busy);
        Assert.True(StatusWith(jobs: [Job(titles: [(RipJobStatus.Queued, 0)])]).Busy);
        Assert.True(StatusWith(tasks: [new StatusTask(Guid.NewGuid(), "Heat (1995)", "promote", "Copying file 1 of 3")]).Busy);
    }

    private sealed class FakeTaskSource(string kind) : IReleaseTaskSource
    {
        public Dictionary<Guid, string> Running { get; } = [];
        public string TaskKind => kind;
        public IReadOnlyDictionary<Guid, string> RunningTasks => Running.ToDictionary();
        public Dictionary<Guid, StatusTaskBytes> Bytes { get; } = [];
        public StatusTaskBytes? BytesFor(Guid releaseId) => Bytes.GetValueOrDefault(releaseId);
        public event Action<Guid>? Changed;
        public void Raise(Guid id) => Changed?.Invoke(id);
    }

    [Fact]
    public async Task SnapshotListsRunningTasksWithTheirReleaseNames()
    {
        var hub = new RiparrEventHub();
        var heat = new Release { MediaTitle = "Heat", Year = 1995 };
        var ai = new FakeTaskSource("ai_identify");
        ai.Running[heat.Id] = "Asking the AI (1 of 3)";
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        options.Output.MoviesPath = options.Output.SeriesPath = options.Output.IdentifyPath = "invalid\0path";
        var monitorOptions = TestOptionsMonitor.Of(options);
        var jobs = new InMemoryRipJobStore();
        var monitor = new DriveMonitor(new MockDriveService(provider), new MockDiscDbClient(provider), jobs,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), monitorOptions,
            NullLogger<DriveMonitor>.Instance);
        var snapshots = new StatusSnapshotService(monitor, jobs, new ListReleaseStore(heat),
            new MockMakeMkvClient(provider, monitorOptions), monitorOptions, hub, [ai]);

        var status = await snapshots.GetAsync();

        var task = Assert.Single(status.Tasks);
        Assert.Equal(("Heat (1995)", "ai_identify", "Asking the AI (1 of 3)"), (task.Release, task.Kind, task.Progress));
        Assert.True(status.Busy);
    }

    [Fact]
    public async Task SnapshotCarriesACopysBytesAndRate()
    {
        var hub = new RiparrEventHub();
        var heat = new Release { MediaTitle = "Heat", Year = 1995 };
        var promote = new FakeTaskSource("promote");
        promote.Running[heat.Id] = "Copying file 1 of 2 (25%)";
        promote.Bytes[heat.Id] = new StatusTaskBytes(25, 10_000_000_000, 40_000_000_000, 100_000_000, 300);
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        options.Output.MoviesPath = options.Output.SeriesPath = options.Output.IdentifyPath = "invalid\0path";
        var monitorOptions = TestOptionsMonitor.Of(options);
        var jobs = new InMemoryRipJobStore();
        var monitor = new DriveMonitor(new MockDriveService(provider), new MockDiscDbClient(provider), jobs,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), monitorOptions,
            NullLogger<DriveMonitor>.Instance);
        var snapshots = new StatusSnapshotService(monitor, jobs, new ListReleaseStore(heat),
            new MockMakeMkvClient(provider, monitorOptions), monitorOptions, hub, [promote]);

        var status = await snapshots.GetAsync();

        var task = Assert.Single(status.Tasks);
        Assert.Equal((25, 10_000_000_000L, 40_000_000_000L, 100_000_000L, 300),
            (task.Percent, task.BytesDone, task.BytesTotal, task.BytesPerSecond, task.EtaSeconds));
        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        var json = doc.RootElement.GetProperty("tasks")[0];
        Assert.Equal(25, json.GetProperty("percent").GetInt32());
        Assert.Equal(100_000_000, json.GetProperty("bytesPerSecond").GetInt64());
    }

    [Fact]
    public async Task BridgePublishesTaskStartedAndFinishedOnce()
    {
        var hub = new RiparrEventHub();
        using var sub = hub.Subscribe();
        var heat = new Release { MediaTitle = "Heat", Year = 1995 };
        var sheets = new FakeTaskSource("contact_sheets");
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        options.Output.MoviesPath = options.Output.SeriesPath = options.Output.IdentifyPath = "invalid\0path";
        var monitor = new DriveMonitor(new MockDriveService(provider), new MockDiscDbClient(provider), new InMemoryRipJobStore(),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TestOptionsMonitor.Of(options),
            NullLogger<DriveMonitor>.Instance);
        var bridge = new StatusEventsBridge(monitor, hub, TestOptionsMonitor.Of(options), NullLogger<StatusEventsBridge>.Instance,
            [sheets], new ListReleaseStore(heat));
        await bridge.StartAsync(CancellationToken.None);
        try
        {
            sheets.Running[heat.Id] = "Making contact sheets (1 of 3)";
            sheets.Raise(heat.Id);
            sheets.Running[heat.Id] = "Making contact sheets (2 of 3)";
            sheets.Raise(heat.Id); // progress: no event
            sheets.Running.Remove(heat.Id);
            sheets.Raise(heat.Id);
            await bridge.FlushTaskEventsAsync();
        }
        finally
        {
            await bridge.StopAsync(CancellationToken.None);
        }

        List<RiparrEvent> events = [];
        while (sub.Reader.TryRead(out var e))
            if (e is not null) events.Add(e);
        Assert.Equal([RiparrEventTypes.TaskStarted, RiparrEventTypes.TaskFinished], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Equal("Heat (1995)", e.Data["release"]));
        Assert.Equal("contact_sheets", events[1].Data["kind"]);
        Assert.NotNull(events[1].Data["durationSeconds"]);
    }

    // ---- drive events ----

    private static string[] Types(IReadOnlyList<DriveStatus> before, IReadOnlyList<DriveStatus> after) =>
        [.. RiparrEvents.ForDrives(before, after, Now).Select(e => e.Type)];

    [Fact]
    public void DriveTransitionsBecomeEvents()
    {
        Assert.Equal([RiparrEventTypes.DiscInserted],
            Types([Drive(0, DriveDiscState.NoDisc)], [Drive(0, DriveDiscState.Reading)]));
        Assert.Equal([RiparrEventTypes.DiscIdentified],
            Types([Drive(0, DriveDiscState.Reading)], [Drive(0, DriveDiscState.Reading, "Heat (1995)")]));
        Assert.Equal([RiparrEventTypes.ScanReady],
            Types([Drive(0, DriveDiscState.Scanning, "Heat (1995)")], [Drive(0, DriveDiscState.Scanned, "Heat (1995)")]));
        Assert.Equal([RiparrEventTypes.ScanFailed],
            Types([Drive(0, DriveDiscState.Scanning)], [Drive(0, DriveDiscState.ScanFailed, error: "unreadable")]));
        Assert.Equal([RiparrEventTypes.DriveNotResponding],
            Types([Drive(0, DriveDiscState.Reading)], [Drive(0, DriveDiscState.NotResponding)]));
        Assert.Equal([RiparrEventTypes.DiscRemoved],
            Types([Drive(0, DriveDiscState.Scanned)], [Drive(0, DriveDiscState.NoDisc)]));
    }

    [Fact]
    public void ScanReadyIsNotRepeatedWhenARipEndsWithTheDiscStillIn()
    {
        Assert.Empty(Types([Drive(0, DriveDiscState.Ripping, "Heat (1995)")], [Drive(0, DriveDiscState.Scanned, "Heat (1995)")]));
    }

    [Fact]
    public void UnchangedBoardsAndNewDrivesRaiseNothing()
    {
        Assert.Empty(Types([Drive(0, DriveDiscState.Scanned, "Heat (1995)")], [Drive(0, DriveDiscState.Scanned, "Heat (1995)")]));
        // A drive first seen with a disc in (startup, a USB drive plugged in) is a baseline.
        Assert.Empty(Types([], [Drive(0, DriveDiscState.Reading)]));
    }

    [Theory]
    [InlineData(DriveDiscState.Offline)]
    [InlineData(DriveDiscState.Disconnected)]
    public void LosingADriveAndGettingItBackIsNotADiscGoingInOrOut(DriveDiscState away)
    {
        Assert.Empty(Types([Drive(0, DriveDiscState.NoDisc)], [Drive(0, away)]));
        Assert.Empty(Types([Drive(0, DriveDiscState.Scanned, "Heat (1995)")], [Drive(0, away)]));
        Assert.Empty(Types([Drive(0, away)], [Drive(0, DriveDiscState.NoDisc)]));
        Assert.Empty(Types([Drive(0, away)], [Drive(0, DriveDiscState.Reading)]));
    }

    [Fact]
    public void JobEventsCarryTheOutcome()
    {
        var job = Job(titles: [(RipJobStatus.Completed, 0), (RipJobStatus.Failed, 0)]);
        job.Titles[1].Error = "read error";
        job.Status = RipJobStatus.Failed;
        job.StartedAt = Now.AddMinutes(-20);
        job.CompletedAt = Now;

        var e = RiparrEvents.ForJob(RiparrEvents.TerminalType(job.Status), job, Now);

        Assert.Equal(RiparrEventTypes.RipFailed, e.Type);
        Assert.Equal("Heat (1995)", e.Data["release"]);
        Assert.Equal(1, e.Data["titlesCompleted"]);
        Assert.Equal(20 * 60, e.Data["durationSeconds"]);
        Assert.Equal("read error", e.Data["error"]);
    }

    // ---- API key ----

    [Fact]
    public void ApiKeyCheck_DisabledDeniedAllowed()
    {
        Assert.Equal(ApiAccess.Disabled, ApiKeyCheck.Check(null, "x"));
        Assert.Equal(ApiAccess.Disabled, ApiKeyCheck.Check("  ", "x"));
        Assert.Equal(ApiAccess.Denied, ApiKeyCheck.Check("secret", null));
        Assert.Equal(ApiAccess.Denied, ApiKeyCheck.Check("secret", "Secret"));
        Assert.Equal(ApiAccess.Allowed, ApiKeyCheck.Check("secret", "secret"));
    }

    [Fact]
    public void GeneratedKeysAreUrlSafeAndUnique()
    {
        var a = ApiKeyCheck.Generate();
        Assert.Equal(43, a.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", a);
        Assert.NotEqual(a, ApiKeyCheck.Generate());
    }

    // ---- JSON contract ----

    [Fact]
    public void JsonUsesCamelCaseFieldsAndSnakeCaseEnums()
    {
        var status = StatusComposer.Compose(
            "1.0.0", new StatusHealth(true, false), [new StatusLibrary("movies", "m", 5, 10)],
            [Drive(0, DriveDiscState.ScanFailed)], [], new StatusReleaseCounts(1, 0, 0, 0), Now);

        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("apiVersion").GetInt32());
        Assert.Equal("scan_failed", root.GetProperty("drives")[0].GetProperty("state").GetString());
        Assert.False(root.GetProperty("health").GetProperty("healthy").GetBoolean());
        Assert.True(root.GetProperty("libraries")[0].GetProperty("low").GetBoolean());
        Assert.Equal(1, root.GetProperty("releases").GetProperty("needsNaming").GetInt32());
    }

    [Fact]
    public void EventJsonFlattensItsData()
    {
        var e = new RiparrEvent(RiparrEventTypes.DiscInserted, Now);
        e.Data["driveIndex"] = 1;

        using var doc = JsonDocument.Parse(StatusJson.Serialize(e));
        Assert.Equal("disc_inserted", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("driveIndex").GetInt32());
    }

    // ---- stream ----

    private sealed class ListReleaseStore(params Release[] releases) : IReleaseStore
    {
        public Task UpsertAsync(Release release, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Release>>(releases);
        public Task<Release?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(releases.FirstOrDefault(r => r.Id == id));
        public Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static (StatusStream Stream, RiparrEventHub Hub, InMemoryRipJobStore Jobs) BuildStream()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        // Unresolvable library paths (free space null): real free space moves while tests run, which would
        // change the status between polls.
        options.Output.MoviesPath = options.Output.SeriesPath = options.Output.IdentifyPath = "invalid\0path";
        var monitorOptions = TestOptionsMonitor.Of(options);
        var jobs = new InMemoryRipJobStore();
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var monitor = new DriveMonitor(
            new MockDriveService(provider), new MockDiscDbClient(provider), jobs, scopes, monitorOptions,
            NullLogger<DriveMonitor>.Instance);
        var hub = new RiparrEventHub();
        var snapshots = new StatusSnapshotService(
            monitor, jobs, new ListReleaseStore(), new MockMakeMkvClient(provider, monitorOptions), monitorOptions, hub);
        var stream = new StatusStream(snapshots, hub)
        {
            Throttle = TimeSpan.FromMilliseconds(50),
            KeepAlive = TimeSpan.FromMilliseconds(300),
        };
        return (stream, hub, jobs);
    }

    [Fact]
    public async Task StreamSendsStatusOnConnectThenEventsAndChangedStatus()
    {
        var (stream, hub, jobs) = BuildStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var items = stream.RunAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await items.MoveNextAsync());
        Assert.Equal(StreamItem.StatusEvent, items.Current.Event);
        Assert.Equal(1, hub.SubscriberCount);

        var e = new RiparrEvent(RiparrEventTypes.DiscInserted, Now);
        e.Data["driveIndex"] = 0;
        hub.Publish(e);
        Assert.True(await items.MoveNextAsync());
        Assert.Equal(RiparrEventTypes.DiscInserted, items.Current.Event);

        // A queued job changes the status; MarkChanged prompts a recompose.
        jobs.Add(Job(titles: [(RipJobStatus.Queued, 0)]));
        hub.MarkChanged();
        Assert.True(await items.MoveNextAsync());
        Assert.Equal(StreamItem.StatusEvent, items.Current.Event);
        using var doc = JsonDocument.Parse(items.Current.Json);
        Assert.Equal(1, doc.RootElement.GetProperty("queue").GetProperty("queued").GetInt32());
    }

    [Fact]
    public async Task QuietStreamSendsKeepAlivePings()
    {
        var (stream, hub, _) = BuildStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var items = stream.RunAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await items.MoveNextAsync()); // status on connect
        Assert.True(await items.MoveNextAsync());
        Assert.Equal(StreamItem.PingEvent, items.Current.Event);
    }

    [Fact]
    public async Task StreamUnsubscribesWhenTheClientGoes()
    {
        var (stream, hub, _) = BuildStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var items = stream.RunAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await items.MoveNextAsync());

        cts.Cancel();
        Assert.False(await items.MoveNextAsync());
        await items.DisposeAsync();
        Assert.Equal(0, hub.SubscriberCount);
    }

    // A drive whose last disc is out and still uploading from an agent shows the next disc's rip, queued or running.
    [Fact]
    public void A_drive_shows_the_job_that_holds_it_before_one_that_is_only_uploading()
    {
        var uploading = new RipJob { DriveIndex = 2, DiscName = "OLD", OutputDirectory = "out", Titles = [], Status = RipJobStatus.Running, DiscReleased = true };
        var queued = new RipJob { DriveIndex = 2, DiscName = "NEXT", OutputDirectory = "out", Titles = [], Status = RipJobStatus.Queued };
        var ripping = new RipJob { DriveIndex = 2, DiscName = "NEXT", OutputDirectory = "out", Titles = [], Status = RipJobStatus.Running };
        var otherDrive = new RipJob { DriveIndex = 3, DiscName = "OTHER", OutputDirectory = "out", Titles = [], Status = RipJobStatus.Running };

        Assert.Same(uploading, StatusComposer.ActiveJobFor([uploading, otherDrive], 2));
        Assert.Same(queued, StatusComposer.ActiveJobFor([uploading, queued], 2));
        Assert.Same(ripping, StatusComposer.ActiveJobFor([uploading, ripping], 2));
        Assert.Null(StatusComposer.ActiveJobFor([otherDrive], 2));
    }
}
