using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// The insertion monitor's state machine, run against the mock drive/MakeMKV/DiscDB services with a
// toggleable media flag standing in for the physical tray.
public class DriveMonitorTests
{
    // Wraps the mock drive service so tests can insert/eject the fixture disc.
    private sealed class TrayDriveService(MockDriveService inner) : IDriveService
    {
        public bool HasMedia { get; set; }

        public async Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            [.. (await inner.ListDrivesAsync(ct)).Select(d => d with { HasMedia = HasMedia })];

        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            HasMedia ? inner.ReadDiscStructureAsync(driveIndex, ct) : Task.FromResult<DiscStructure?>(null);

        public Task EjectAsync(int driveIndex, CancellationToken ct = default)
        {
            HasMedia = false;
            return Task.CompletedTask;
        }
    }

    private sealed record Harness(DriveMonitor Monitor, TrayDriveService Tray, InMemoryRipJobStore Jobs);

    private static Harness Build(bool matchEnabled = true, bool autoScan = true)
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled));
        options.Monitor.AutoScan = autoScan;

        var tray = new TrayDriveService(new MockDriveService(provider));
        var discDb = new MockDiscDbClient(provider);
        var jobs = new InMemoryRipJobStore();

        // The scoped scan pipeline the monitor resolves per auto-scan — the same graph mock mode runs.
        var services = new ServiceCollection();
        services.AddSingleton(TestOptionsMonitor.Of(options));
        services.AddSingleton<IDriveService>(tray);
        services.AddSingleton<IMakeMkvClient>(new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options)));
        services.AddSingleton<IDiscDbClient>(discDb);
        services.AddSingleton<IAmazonScraper>(new MockAmazonScraper());
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var monitor = new DriveMonitor(
            tray, discDb, jobs, scopeFactory, TestOptionsMonitor.Of(options),
            NullLogger<DriveMonitor>.Instance)
        {
            SettleDelay = TimeSpan.Zero,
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
    public async Task AutoScanOffStopsAtDetectedUntilRequested()
    {
        var h = Build(autoScan: false);
        h.Tray.HasMedia = true;

        await h.Monitor.PollOnceAsync();
        var detected = await WaitForStateAsync(h.Monitor, DriveDiscState.Detected);
        Assert.Null(detected.Scan);
        // Identification (the cheap hash lookup) still ran — only the MakeMKV scan is held back.
        Assert.Contains("Test Movie", detected.MatchLabel);

        h.Monitor.RequestScan(0);
        var scanned = await WaitForStateAsync(h.Monitor, DriveDiscState.Scanned);
        Assert.NotNull(scanned.Scan);
    }
}
