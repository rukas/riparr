using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;
using Riparr.Infrastructure.Status;
using Riparr.Core.Status;

namespace Riparr.Tests;

// The insertion monitor's state machine, run against the mock drive/MakeMKV/DiscDB services with a
// toggleable media flag standing in for the physical tray.
public class DriveMonitorTests
{
    // Wraps the mock drive service so tests can insert/eject the fixture disc.
    private sealed class TrayDriveService(MockDriveService inner) : IDriveService
    {
        public bool HasMedia { get; set; }

        /// <summary>False: the drive is stuck (Windows didn't get an answer from it in time).</summary>
        public bool Responding { get; set; } = true;

        /// <summary>Set: the drive shows up under another letter/node (replugged, drives added).</summary>
        public string? Name { get; set; }

        /// <summary>True: the drive was unplugged.</summary>
        public bool Unplugged { get; set; }

        public async Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            [.. (await inner.ListDrivesAsync(ct)).Select(d => d with { HasMedia = HasMedia, Responding = Responding, Name = Name ?? d.Name, Disconnected = Unplugged })];

        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            HasMedia ? inner.ReadDiscStructureAsync(driveIndex, ct) : Task.FromResult<DiscStructure?>(null);

        public Task EjectAsync(int driveIndex, CancellationToken ct = default)
        {
            HasMedia = false;
            return Task.CompletedTask;
        }
    }

    private sealed record Harness(DriveMonitor Monitor, TrayDriveService Tray, InMemoryRipJobStore Jobs);

    // TheDiscDB as it is for a release with no disc hash recorded: the content hash misses, but the
    // release is there by its UPC.
    private sealed class UpcOnlyDiscDb(IDiscDbClient catalogued, string upc) : IDiscDbClient
    {
        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByUpcAsync(string value, CancellationToken ct = default) =>
            value == upc ? catalogued.GetByUpcAsync(value, ct) : Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
    }

    private sealed class InMemoryAliasStore : IDriveAliasStore
    {
        private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string> GetAll() => new Dictionary<string, string>(_aliases);
        public void Set(string hardwareId, string? alias)
        {
            if (string.IsNullOrWhiteSpace(alias)) _aliases.Remove(hardwareId);
            else _aliases[hardwareId] = alias.Trim();
        }
    }

    private static Harness Build(
        bool matchEnabled = true, bool autoScan = true, string? upcOnly = null, IDriveAliasStore? aliases = null)
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled));
        options.Monitor.AutoScan = autoScan;

        var tray = new TrayDriveService(new MockDriveService(provider));
        IDiscDbClient discDb = new MockDiscDbClient(provider);
        if (upcOnly is not null) discDb = new UpcOnlyDiscDb(discDb, upcOnly);
        var jobs = new InMemoryRipJobStore();

        // The scoped scan pipeline the monitor resolves per auto-scan - the same graph mock mode runs.
        var services = new ServiceCollection();
        services.AddSingleton(TestOptionsMonitor.Of(options));
        services.AddSingleton<IDriveService>(tray);
        services.AddSingleton<IMakeMkvClient>(new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options)));
        services.AddSingleton<IDiscDbClient>(discDb);
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var monitor = new DriveMonitor(
            tray, discDb, jobs, scopeFactory, TestOptionsMonitor.Of(options),
            NullLogger<DriveMonitor>.Instance, aliases)
        {
            SettleDelay = TimeSpan.Zero,
            StuckAfter = TimeSpan.Zero,
        };
        return new Harness(monitor, tray, jobs);
    }

    private static async Task<DriveStatus> WaitForStateAsync(DriveMonitor monitor, DriveDiscState state)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var status = monitor.GetStatuses().FirstOrDefault(s => s.Index == 0);
            if (status?.State == state) return status;
            await Task.Delay(25);
        }
        var last = monitor.GetStatuses().FirstOrDefault(s => s.Index == 0);
        throw new TimeoutException($"Drive 0 never reached {state}; last state: {last?.State} ({last?.Error})");
    }

    // The status API's drive events, from the real monitor through the bridge to the hub.
    [Fact]
    public async Task Status_bridge_publishes_insert_identify_scan_and_removal()
    {
        var h = Build();
        var hub = new RiparrEventHub();
        using var sub = hub.Subscribe();
        var options = new RiparrOptions();
        options.Output.MoviesPath = options.Output.SeriesPath = options.Output.IdentifyPath = "invalid\0path";
        var bridge = new StatusEventsBridge(h.Monitor, hub, TestOptionsMonitor.Of(options), NullLogger<StatusEventsBridge>.Instance);
        await bridge.StartAsync(CancellationToken.None);
        try
        {
            await h.Monitor.PollOnceAsync(); // the empty drive appears: a baseline, no event
            h.Tray.HasMedia = true;
            await h.Monitor.PollOnceAsync();
            await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);
            h.Tray.HasMedia = false;
            await h.Monitor.PollOnceAsync();
        }
        finally
        {
            await bridge.StopAsync(CancellationToken.None);
        }

        List<string> types = [];
        while (sub.Reader.TryRead(out var e))
            if (e is not null) types.Add(e.Type);
        Assert.Equal(
            [RiparrEventTypes.DiscInserted, RiparrEventTypes.DiscIdentified, RiparrEventTypes.ScanReady, RiparrEventTypes.DiscRemoved],
            types);
    }

    [Fact]
    public async Task A_stuck_drive_reads_as_not_responding_and_starts_over_once_it_answers()
    {
        var h = Build();
        h.Tray.HasMedia = true;
        await h.Monitor.PollOnceAsync();
        await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        // The disc it can't read gets Windows stuck on the drive.
        h.Tray.Responding = false;
        await h.Monitor.PollOnceAsync();
        Assert.Equal(DriveDiscState.NotResponding, h.Monitor.GetStatuses()[0].State);

        // Nothing is started on it meanwhile.
        h.Monitor.RequestScan(0);
        Assert.Equal(DriveDiscState.NotResponding, h.Monitor.GetStatuses()[0].State);

        // Ejected: it answers again, empty.
        h.Tray.Responding = true;
        h.Tray.HasMedia = false;
        await h.Monitor.PollOnceAsync();
        Assert.Equal(DriveDiscState.NoDisc, h.Monitor.GetStatuses()[0].State);
    }

    [Fact]
    public async Task An_unplugged_drive_stays_on_the_board_as_disconnected_and_starts_over_when_its_back()
    {
        var h = Build();
        h.Tray.HasMedia = true;
        await h.Monitor.PollOnceAsync();
        await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        // Stuck first, then unplugged: disconnected wins, and what was known about its disc is gone.
        h.Tray.Responding = false;
        await h.Monitor.PollOnceAsync();
        h.Tray.Unplugged = true;
        await h.Monitor.PollOnceAsync();
        var gone = h.Monitor.GetStatuses()[0];
        Assert.Equal(DriveDiscState.Disconnected, gone.State);
        Assert.Null(gone.Scan);
        Assert.Null(gone.MatchLabel);

        h.Tray.Unplugged = false;
        h.Tray.Responding = true;
        await h.Monitor.PollOnceAsync();
        Assert.NotNull(await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned));
    }

    [Fact]
    public async Task A_drive_stuck_from_the_start_is_not_scanned_until_it_answers()
    {
        var h = Build();
        h.Tray.HasMedia = true;
        h.Tray.Responding = false;

        await h.Monitor.PollOnceAsync();
        Assert.Equal(DriveDiscState.NotResponding, h.Monitor.GetStatuses()[0].State);

        h.Tray.Responding = true;
        await h.Monitor.PollOnceAsync();
        Assert.NotNull(await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned));
    }

    [Fact]
    public async Task A_drive_spinning_up_a_new_disc_is_not_called_stuck()
    {
        var h = Build();
        h.Monitor.StuckAfter = TimeSpan.FromHours(1);
        await h.Monitor.PollOnceAsync();

        // Disc goes in: Windows waits on the drive while it spins up.
        h.Tray.HasMedia = true;
        h.Tray.Responding = false;
        await h.Monitor.PollOnceAsync();
        await h.Monitor.PollOnceAsync();
        Assert.Equal(DriveDiscState.NoDisc, h.Monitor.GetStatuses()[0].State);

        // Spun up: it answers, and the disc is scanned as a fresh insertion.
        h.Tray.Responding = true;
        await h.Monitor.PollOnceAsync();
        Assert.NotNull(await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned));
    }

    [Fact]
    public async Task InsertedDiscIsIdentifiedAndAutoScanned()
    {
        var h = Build();
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();
        var status = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        Assert.NotNull(status.Scan);
        Assert.True(status.Scan!.Identified);
        // The quick content-hash identify labels the card before/while MakeMKV scans.
        Assert.Contains("Test Movie", status.MatchLabel);
    }

    [Fact]
    public async Task UnmatchedDiscScansToTrackB()
    {
        var h = Build(matchEnabled: false);
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();
        var status = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        Assert.NotNull(status.Scan);
        Assert.False(status.Scan!.Identified);
        Assert.Null(status.MatchLabel);
    }

    [Fact]
    public async Task RemovingTheDiscClearsTheSlot()
    {
        var h = Build();
        h.Tray.HasMedia = true;
        await h.Monitor.PollOnceAsync();
        await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        h.Tray.HasMedia = false;
        await h.Monitor.PollOnceAsync();

        var status = Assert.Single(h.Monitor.GetStatuses(), s => s.Index == 0);
        Assert.Equal(DriveDiscState.NoDisc, status.State);
        Assert.Null(status.Scan);
        Assert.Null(status.MatchLabel);
    }

    [Fact]
    public async Task RippingDriveIsLeftAlone()
    {
        var h = Build();
        h.Jobs.Add(new RipJob
        {
            DriveIndex = 0,
            DiscName = "TEST_DISC",
            OutputDirectory = "out",
            Titles = [],
            Status = RipJobStatus.Running,
        });
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();

        var status = Assert.Single(h.Monitor.GetStatuses(), s => s.Index == 0);
        Assert.Equal(DriveDiscState.Ripping, status.State);
        Assert.Null(status.Scan);
    }

    [Fact]
    public async Task A_rip_that_has_ejected_and_is_only_uploading_leaves_the_drive_free_for_the_next_disc()
    {
        var h = Build();
        h.Jobs.Add(new RipJob
        {
            DriveIndex = 0,
            DiscName = "TEST_DISC",
            OutputDirectory = "out",
            Titles = [],
            Status = RipJobStatus.Running,
            DiscReleased = true,
        });
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();

        // The new disc goes through the usual insert pipeline instead of reading as "ripping".
        await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);
    }

    [Theory]
    [InlineData(RipJobStatus.Queued, false, true)]
    [InlineData(RipJobStatus.Running, false, true)]
    [InlineData(RipJobStatus.Running, true, false)]
    [InlineData(RipJobStatus.Completed, false, false)]
    public void A_job_holds_its_drive_while_queued_or_running_unless_it_has_ejected(RipJobStatus status, bool released, bool holds)
    {
        var job = new RipJob { DriveIndex = 0, DiscName = "D", OutputDirectory = "out", Titles = [], Status = status, DiscReleased = released };
        Assert.Equal(holds, job.HoldsDrive);
    }

    [Fact]
    public async Task AutoScanOffStopsAtDetectedUntilRequested()
    {
        var h = Build(autoScan: false);
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();
        var detected = await WaitForStateAsync(h.Monitor, DriveDiscState.Detected);
        Assert.Null(detected.Scan);
        // Identification (the cheap hash lookup) still ran - only the MakeMKV scan is held back.
        Assert.Contains("Test Movie", detected.MatchLabel);

        h.Monitor.RequestScan(0);
        var scanned = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);
        Assert.NotNull(scanned.Scan);
    }

    [Fact]
    public async Task TypedUpcMatchesWithoutRescanning_AndClearingRestoresTheDiscScan()
    {
        var h = Build(upcOnly: "012345678905");
        h.Tray.HasMedia = true;
        await h.Monitor.PollOnceAsync();
        var scanned = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);
        Assert.False(scanned.Scan!.Identified);

        Assert.True(await h.Monitor.MatchUpcAsync(0, "012345678905"));
        var matched = Assert.Single(h.Monitor.GetStatuses(), s => s.Index == 0);
        Assert.Equal(DriveDiscState.Scanned, matched.State); // no trip back through Reading/Scanning
        Assert.True(matched.MatchedByUpc);
        Assert.True(matched.Scan!.Identified);
        Assert.Contains("Test Movie", matched.MatchLabel);
        Assert.Same(scanned.Scan.DiscInfo, matched.Scan.DiscInfo); // recomposed from the cached scan

        Assert.False(await h.Monitor.MatchUpcAsync(0, null));
        var cleared = Assert.Single(h.Monitor.GetStatuses(), s => s.Index == 0);
        Assert.False(cleared.MatchedByUpc);
        Assert.Same(scanned.Scan, cleared.Scan);
        Assert.Null(cleared.MatchLabel);
    }

    [Fact]
    public async Task UnknownUpcLeavesTheDiscUnidentified()
    {
        var h = Build(upcOnly: "012345678905");
        h.Tray.HasMedia = true;
        await h.Monitor.PollOnceAsync();
        var scanned = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);

        Assert.False(await h.Monitor.MatchUpcAsync(0, "999999999999"));
        var status = Assert.Single(h.Monitor.GetStatuses(), s => s.Index == 0);
        Assert.False(status.MatchedByUpc);
        Assert.Same(scanned.Scan, status.Scan);
    }

    [Fact]
    public async Task An_alias_follows_the_drive_by_hardware_id_not_its_letter()
    {
        var aliases = new InMemoryAliasStore();
        var h = Build(autoScan: false, aliases: aliases);
        await h.Monitor.PollOnceAsync();
        var before = h.Monitor.GetStatuses()[0];
        Assert.Null(before.Alias);
        Assert.Equal(before.Name, before.DisplayName);

        Assert.True(h.Monitor.SetAlias(0, "  Top bay  "));
        var named = h.Monitor.GetStatuses()[0];
        Assert.Equal("Top bay", named.Alias);
        Assert.Equal("Top bay", named.DisplayName);
        Assert.Equal("Top bay", aliases.GetAll()[named.HardwareId!]);

        // Same drive, new letter: the alias stays with it.
        h.Tray.Name = "Z:";
        await h.Monitor.PollOnceAsync();
        var moved = h.Monitor.GetStatuses()[0];
        Assert.Equal("Z:", moved.Name);
        Assert.Equal("Top bay", moved.DisplayName);

        // A blank alias goes back to the platform name.
        Assert.True(h.Monitor.SetAlias(0, " "));
        Assert.Equal("Z:", h.Monitor.GetStatuses()[0].DisplayName);
        Assert.Empty(aliases.GetAll());
    }

    [Fact]
    public async Task Naming_a_drive_that_isnt_there_does_nothing()
    {
        var h = Build(aliases: new InMemoryAliasStore());
        Assert.False(h.Monitor.SetAlias(0, "Nowhere"));   // not seen yet
        await h.Monitor.PollOnceAsync();
        Assert.False(h.Monitor.SetAlias(5, "Nowhere"));   // no such drive
    }
}
