using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Configuration;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// Drives from several machines behind one router: numbers that stick, routing to each machine's own
// disc:N, hardware-id clashes, and scans serialized per machine rather than globally.
public class DriveRouterTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class InMemoryRegistryStore : IDriveRegistryStore
    {
        private readonly List<DriveRegistration> _rows = [];
        public IReadOnlyList<DriveRegistration> GetAll() => [.. _rows];
        public void Add(DriveRegistration registration) => _rows.Add(registration);
    }

    // One machine: a settable drive list, and a record of which of its own indexes each call reached.
    private sealed class FakeMachine : IDriveService, IMakeMkvClient
    {
        public List<OpticalDrive> Drives { get; set; } = [];
        public bool FailListing { get; set; }
        public bool RipAll { get; set; } = true;
        public List<string> Calls { get; } = [];

        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            FailListing ? throw new IOException("unreachable") : Task.FromResult<IReadOnlyList<OpticalDrive>>([.. Drives]);

        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default)
        {
            Calls.Add($"structure:{driveIndex}");
            return Task.FromResult<DiscStructure?>(null);
        }

        public Task EjectAsync(int driveIndex, CancellationToken ct = default)
        {
            Calls.Add($"eject:{driveIndex}");
            return Task.CompletedTask;
        }

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
        {
            Calls.Add($"scan:{driveIndex}");
            return Task.FromResult(new MakeMkvScanResult(new DiscInfo(), ""));
        }

        public async IAsyncEnumerable<RipProgress> RipTitleAsync(
            int driveIndex, int titleIndex, string outDir, int minLengthSec, string? selectionRule = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls.Add($"rip:{driveIndex}:{titleIndex}");
            await Task.Yield();
            yield return new RipProgress(100, 100, "done");
        }

        public bool SupportsRipAll => RipAll;
    }

    private static OpticalDrive Drive(int index, string name, string? hardwareId) =>
        new(index, name, HasMedia: true, HardwareId: hardwareId);

    private static (DriveRouter Router, DriveSourceCatalog Catalog) Router(
        FakeMachine? local, IDriveRegistryStore? store = null)
    {
        var catalog = new DriveSourceCatalog(local is null ? null : DriveSource.Local(local, local));
        var router = new DriveRouter(catalog, new DriveRegistry(store ?? new InMemoryRegistryStore()),
            NullLogger<DriveRouter>.Instance);
        return (router, catalog);
    }

    private static void AddAgent(DriveSourceCatalog catalog, string id, string name, FakeMachine machine) =>
        catalog.AddOrReplace(new DriveSource(id, name, machine, machine));

    [Fact]
    public async Task Local_drives_keep_their_own_numbers_and_are_tagged_local()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1"), Drive(1, "E:", "BD-B#2")] };
        var (router, _) = Router(local);

        var drives = await router.ListDrivesAsync();

        Assert.Equal([0, 1], drives.Select(d => d.Index));
        Assert.Equal(["BD-A#1", "BD-B#2"], drives.Select(d => d.HardwareId));
        Assert.All(drives, d => Assert.True(d.IsLocal));
        Assert.All(drives, d => Assert.Equal(DriveSource.LocalName, d.SourceName));
    }

    [Fact]
    public async Task A_drive_keeps_its_number_when_its_machine_renumbers_and_calls_reach_the_new_position()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1"), Drive(1, "E:", "BD-B#2")] };
        var (router, _) = Router(local);
        await router.ListDrivesAsync();

        // A new drive takes D:, pushing the others along: MakeMKV's disc:N for each one changes.
        local.Drives = [Drive(0, "D:", "BD-NEW#9"), Drive(1, "E:", "BD-A#1"), Drive(2, "F:", "BD-B#2")];
        var drives = await router.ListDrivesAsync();

        Assert.Equal(0, drives.Single(d => d.HardwareId == "BD-A#1").Index);
        Assert.Equal(1, drives.Single(d => d.HardwareId == "BD-B#2").Index);
        Assert.Equal(2, drives.Single(d => d.HardwareId == "BD-NEW#9").Index);

        await router.ScanDiscAsync(0, 120);
        await router.EjectAsync(2);
        Assert.Equal(["scan:1", "eject:0"], local.Calls);
    }

    [Fact]
    public async Task Agent_drives_follow_local_ones_and_numbers_are_never_reused()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1")] };
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "BD-L1#5"), Drive(1, "E:", "BD-L2#6")] };
        var (router, catalog) = Router(local);
        AddAgent(catalog, "agent-1", "Laptop", laptop);

        var drives = await router.ListDrivesAsync();
        Assert.Equal([(0, "local"), (1, "agent-1"), (2, "agent-1")], drives.Select(d => (d.Index, d.Source)));
        Assert.Equal("Laptop", drives[1].SourceName);

        // The laptop's E: goes away and another drive turns up: it gets a fresh number, not E:'s.
        laptop.Drives = [Drive(0, "D:", "BD-L1#5"), Drive(1, "F:", "BD-L3#7")];
        drives = await router.ListDrivesAsync();
        Assert.Equal(3, drives.Single(d => d.HardwareId == "BD-L3#7").Index);

        await router.ScanDiscAsync(3, 120);
        Assert.Equal(["scan:1"], laptop.Calls);
        Assert.Empty(local.Calls);
    }

    [Fact]
    public async Task A_hardware_id_already_seen_on_another_machine_gets_the_agent_name_in_front()
    {
        // Two machines with the same drive behind the same USB bridge serial.
        var local = new FakeMachine { Drives = [Drive(0, "/dev/sr0", "ATAPI iHAS124#DD56")] };
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "ATAPI iHAS124#DD56")] };
        var (router, catalog) = Router(local);
        AddAgent(catalog, "agent-1", "Laptop", laptop);

        var drives = await router.ListDrivesAsync();

        Assert.Equal(["ATAPI iHAS124#DD56", "Laptop/ATAPI iHAS124#DD56"], drives.Select(d => d.HardwareId));
    }

    [Fact]
    public async Task One_machine_failing_to_list_leaves_the_others_on_the_board()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1")] };
        var laptop = new FakeMachine { FailListing = true };
        var (router, catalog) = Router(local);
        AddAgent(catalog, "agent-1", "Laptop", laptop);

        var drives = await router.ListDrivesAsync();

        Assert.Equal(["BD-A#1"], drives.Select(d => d.HardwareId));
    }

    [Fact]
    public async Task Unplugged_drives_stay_listed_as_disconnected_until_theyre_back()
    {
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "BD-L1#5"), Drive(1, "E:", "BD-L2#6")] };
        var (router, catalog) = Router(local: null);
        AddAgent(catalog, "agent-1", "Laptop", laptop);
        await router.ListDrivesAsync();

        // D: goes, and the machine's own numbers shift.
        laptop.Drives = [Drive(0, "E:", "BD-L2#6")];
        var drives = await router.ListDrivesAsync();
        Assert.Equal([(0, true), (1, false)], drives.Select(d => (d.Index, d.Disconnected)));
        Assert.Equal(("D:", "Laptop", false), (drives[0].Name, drives[0].SourceName, drives[0].HasMedia));

        // Nothing sent to the missing drive ends up at the one that took its position.
        await Assert.ThrowsAsync<InvalidOperationException>(() => router.ScanDiscAsync(0, 120));
        await router.EjectAsync(0);
        Assert.Null(router.LocalIndexFor(0));
        Assert.Empty(laptop.Calls);

        // Both gone, then both back under the numbers they had.
        laptop.Drives = [];
        Assert.All(await router.ListDrivesAsync(), d => Assert.True(d.Disconnected));
        laptop.Drives = [Drive(0, "D:", "BD-L2#6"), Drive(1, "E:", "BD-L1#5")];
        drives = await router.ListDrivesAsync();
        Assert.Equal([(0, "E:", false), (1, "D:", false)], drives.Select(d => (d.Index, d.Name, d.Disconnected)));

        // A removed agent takes its drives with it, plugged in or not.
        laptop.Drives = [];
        await router.ListDrivesAsync();
        catalog.Remove("agent-1");
        Assert.Empty(await router.ListDrivesAsync());
    }

    [Fact]
    public async Task A_machine_that_fails_to_list_doesnt_make_its_drives_disconnected()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1")] };
        var (router, _) = Router(local);
        await router.ListDrivesAsync();

        local.FailListing = true;
        Assert.DoesNotContain(await router.ListDrivesAsync(), d => d.Disconnected);
    }

    [Fact]
    public void A_drive_listed_under_another_id_isnt_also_shown_as_disconnected()
    {
        static OpticalDrive At(string name, string? id, string path) =>
            new(0, name, HardwareId: id, Hardware: new DriveHardwareInfo(DevicePath: path));
        var memory = new UnpluggedDrives();

        // Identical drives sharing a serial go by device path; alone, the one left goes by its serial again.
        Assert.Empty(memory.Update([At("D:", "pnp:B", "B"), At("E:", "pnp:C", "C")]));
        var missing = Assert.Single(memory.Update([At("E:", "ATAPI#DD56", "C")]));
        Assert.Equal(("D:", UnpluggedDrives.NoIndex), (missing.Name, missing.Index));

        // Windows too stuck to describe the drives: only their letters are known for now.
        Assert.Empty(memory.Update([new OpticalDrive(0, "D:"), new OpticalDrive(1, "E:")]));
        Assert.Empty(memory.Update([At("D:", "pnp:B", "B"), At("E:", "pnp:C", "C")]));
    }

    [Fact]
    public async Task One_pass_support_is_per_machine_and_unknown_drives_fail_clearly()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1")], RipAll = true };
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "BD-L1#5")], RipAll = false };
        var (router, catalog) = Router(local);
        AddAgent(catalog, "agent-1", "Laptop", laptop);
        await router.ListDrivesAsync();

        Assert.True(router.SupportsRipAllFor(0));
        Assert.False(router.SupportsRipAllFor(1));
        Assert.False(router.SupportsRipAllFor(42));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => router.ScanDiscAsync(42, 120));
        Assert.Contains("42", ex.Message);
        Assert.Null(await router.ReadDiscStructureAsync(42));
    }

    [Fact]
    public async Task Rips_reach_the_right_machine_with_its_own_index()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1")] };
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "BD-L1#5")] };
        var (router, catalog) = Router(local);
        AddAgent(catalog, "agent-1", "Laptop", laptop);
        await router.ListDrivesAsync();

        await foreach (var _ in router.RipTitleAsync(1, 3, _dataDir, 120)) { }

        Assert.Equal(["rip:0:3"], laptop.Calls);
        Assert.Empty(local.Calls);
    }

    [Fact]
    public async Task Without_local_drives_only_agents_are_listed()
    {
        var laptop = new FakeMachine { Drives = [Drive(0, "D:", "BD-L1#5")] };
        var (router, catalog) = Router(local: null);
        AddAgent(catalog, "agent-1", "Laptop", laptop);

        var drives = await router.ListDrivesAsync();

        Assert.Equal([(0, "agent-1")], drives.Select(d => (d.Index, d.Source)));
    }

    [Fact]
    public async Task Numbers_are_saved_and_survive_a_restart()
    {
        var local = new FakeMachine { Drives = [Drive(0, "D:", "BD-A#1"), Drive(1, "E:", null)] };
        var (router, _) = Router(local, SqliteDriveRegistryStore.ForDataPath(_dataDir));
        await router.ListDrivesAsync();

        // Restart with the drives reported in the other order.
        local.Drives = [Drive(0, "E:", null), Drive(1, "D:", "BD-A#1")];
        var (restarted, _) = Router(local, SqliteDriveRegistryStore.ForDataPath(_dataDir));
        var drives = await restarted.ListDrivesAsync();

        Assert.Equal(0, drives.Single(d => d.HardwareId == "BD-A#1").Index);
        // A drive with no hardware id is known by its letter.
        Assert.Equal(1, drives.Single(d => d.Name == "E:").Index);
    }

    // A MakeMKV client whose scans wait until released, wrapped around the mock so the scan has real output.
    private sealed class GatedMakeMkv(IMakeMkvClient inner) : IMakeMkvClient
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => inner.IsAvailableAsync(ct);

        public async Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
        {
            await Release.Task.WaitAsync(ct);
            return await inner.ScanDiscAsync(driveIndex, minLengthSec, ct);
        }

        public IAsyncEnumerable<RipProgress> RipTitleAsync(int driveIndex, int titleIndex, string outDir, int minLengthSec,
            string? selectionRule = null, CancellationToken ct = default) =>
            inner.RipTitleAsync(driveIndex, titleIndex, outDir, minLengthSec, selectionRule, ct);
    }

    [Fact]
    public async Task A_slow_scan_on_one_machine_does_not_hold_up_another_machines_scan()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: true));
        var monitorOptions = TestOptionsMonitor.Of(options);
        var mockDrives = new MockDriveService(provider);
        var mockMakeMkv = new MockMakeMkvClient(provider, monitorOptions);
        var stuck = new GatedMakeMkv(mockMakeMkv);

        var catalog = new DriveSourceCatalog(DriveSource.Local(mockDrives, stuck));
        catalog.AddOrReplace(new DriveSource("agent-1", "Laptop", mockDrives, mockMakeMkv));
        var router = new DriveRouter(catalog, new DriveRegistry(new InMemoryRegistryStore()), NullLogger<DriveRouter>.Instance);

        var discDb = new MockDiscDbClient(provider);
        var services = new ServiceCollection();
        services.AddSingleton(monitorOptions);
        services.AddSingleton<IDriveService>(router);
        services.AddSingleton<IMakeMkvClient>(router);
        services.AddSingleton<IDiscDbClient>(discDb);
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var monitor = new DriveMonitor(router, discDb, new InMemoryRipJobStore(), scopes, monitorOptions,
            NullLogger<DriveMonitor>.Instance) { SettleDelay = TimeSpan.Zero };

        await monitor.PollOnceAsync();
        var statuses = monitor.GetStatuses();
        var localIndex = statuses.First(s => s.Source == "local").Index;
        var agentIndex = statuses.First(s => s.Source == "agent-1").Index;

        // The server's scan is stuck; the laptop's still finishes.
        await WaitForAsync(() => monitor.GetStatuses().Single(s => s.Index == agentIndex).State == DriveDiscState.Scanned);
        Assert.Equal(DriveDiscState.Scanning, monitor.GetStatuses().Single(s => s.Index == localIndex).State);

        stuck.Release.SetResult();
        await WaitForAsync(() => monitor.GetStatuses().Single(s => s.Index == localIndex).State == DriveDiscState.Scanned);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition never became true.");
            await Task.Delay(25);
        }
    }
}
