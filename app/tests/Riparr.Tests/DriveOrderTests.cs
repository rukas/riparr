using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Util;
using Riparr.Infrastructure.Configuration;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// The drive board's saved order: the sort/merge rules, the SQLite store's round trip, and the monitor
// applying it (by hardware id, so it follows drives across replugs) without touching drive indexes.
public class DriveOrderTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private static IReadOnlyList<string> Sorted(IReadOnlyList<(int Index, string? Id)> drives, params string[] order) =>
        [.. DriveOrder.Sort(drives, d => d.Id, d => d.Index, order).Select(d => d.Id ?? $"#{d.Index}")];

    [Fact]
    public void Saved_drives_come_first_in_their_order_and_the_rest_follow_by_index()
    {
        (int, string?)[] drives = [(0, "a"), (1, "b"), (2, null), (3, "c"), (4, "d")];
        Assert.Equal(["a", "b", "#2", "c", "d"], Sorted(drives));
        // d and b placed; a, the id-less drive and c (never placed) follow by index. Ids match case-insensitively.
        Assert.Equal(["d", "b", "a", "#2", "c"], Sorted(drives, "D", "gone", "b"));
    }

    [Fact]
    public void Merge_keeps_unplugged_drives_in_their_places()
    {
        // Saved a, x, b, c; x is unplugged. The board (a, b, c) is rearranged to c, a, b.
        Assert.Equal(["c", "x", "a", "b"], DriveOrder.Merge(["a", "x", "b", "c"], ["c", "a", "b"]));
    }

    [Fact]
    public void Merge_places_new_drives_after_the_saved_ones()
    {
        Assert.Equal(["n", "x", "a"], DriveOrder.Merge(["a", "x"], ["n", "a"]));
        Assert.Equal(["b", "a"], DriveOrder.Merge([], ["b", "a"]));
        // Duplicates (case-insensitive) keep their first place.
        Assert.Equal(["b", "a"], DriveOrder.Merge(["a", "A"], ["b", "a", "B"]));
    }

    [Fact]
    public void Move_clamps_the_target()
    {
        Assert.Equal(["b", "c", "a"], DriveOrder.Move(["a", "b", "c"], 0, 99));
        Assert.Equal(["c", "a", "b"], DriveOrder.Move(["a", "b", "c"], 2, -1));
        Assert.Equal(["a", "c", "b"], DriveOrder.Move(["a", "b", "c"], 1, 2));
    }

    [Fact]
    public void Order_round_trips_and_persists_across_store_instances()
    {
        Assert.Empty(SqliteDriveOrderStore.ForDataPath(_dataDir).GetOrder());

        const string pnp = @"pnp:USBSTOR\CDROM&VEN_PIONEER:1";
        SqliteDriveOrderStore.ForDataPath(_dataDir).SetOrder(["PIONEER BDR-S13U#DD564198338A1", pnp, "pioneer bdr-s13u#dd564198338a1", " "]);

        var reopened = SqliteDriveOrderStore.ForDataPath(_dataDir);
        Assert.Equal(["PIONEER BDR-S13U#DD564198338A1", pnp], reopened.GetOrder());

        reopened.SetOrder([pnp]);
        Assert.Equal([pnp], SqliteDriveOrderStore.ForDataPath(_dataDir).GetOrder());
    }

    [Fact]
    public void Order_shares_the_settings_database_with_aliases()
    {
        SqliteDriveAliasStore.ForDataPath(_dataDir).Set("a", "Top bay");
        SqliteDriveOrderStore.ForDataPath(_dataDir).SetOrder(["b", "a"]);

        Assert.Equal("Top bay", SqliteDriveAliasStore.ForDataPath(_dataDir).GetAll()["a"]);
        Assert.Equal(["b", "a"], SqliteDriveOrderStore.ForDataPath(_dataDir).GetOrder());
    }

    // Drives that can be swapped around between polls (replugged under new letters and indexes).
    private sealed class FakeDrives : IDriveService
    {
        public List<OpticalDrive> Drives { get; set; } = [];
        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpticalDrive>>([.. Drives]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            Task.FromResult<DiscStructure?>(null);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
    }

    private DriveMonitor Monitor(FakeDrives drives, IDriveOrderStore? order) => new(
        drives, new MockDiscDbClient(MockTestHelpers.DefaultProvider()), new InMemoryRipJobStore(),
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dataDir }),
        NullLogger<DriveMonitor>.Instance, order: order);

    private static string Names(DriveMonitor m) => string.Join(" ", m.GetStatuses().Select(s => $"{s.Name}{s.Index}"));

    [Fact]
    public async Task Moving_a_drive_reorders_the_board_saves_by_hardware_id_and_notifies()
    {
        var drives = new FakeDrives
        {
            Drives = [new(0, "D:", HardwareId: "ihas"), new(1, "E:", HardwareId: "pioneer"), new(2, "F:")],
        };
        var monitor = Monitor(drives, SqliteDriveOrderStore.ForDataPath(_dataDir));
        await monitor.PollOnceAsync();
        Assert.Equal("D:0 E:1 F:2", Names(monitor));

        var changes = 0;
        monitor.Changed += () => changes++;
        Assert.True(monitor.MoveDrive(1, 0));
        Assert.Equal(1, changes);
        // Index is still MakeMKV's: only the list order changed.
        Assert.Equal("E:1 D:0 F:2", Names(monitor));
        Assert.Equal(["pioneer", "ihas"], SqliteDriveOrderStore.ForDataPath(_dataDir).GetOrder());

        // Replugged: the drives come back under other letters and indexes, and a new one appears.
        drives.Drives = [new(0, "G:", HardwareId: "new"), new(1, "H:", HardwareId: "pioneer"), new(2, "I:", HardwareId: "ihas")];
        await monitor.PollOnceAsync();
        Assert.Equal("H:1 I:2 G:0", Names(monitor));

        // And a fresh monitor (a restart) reads the same order back.
        var restarted = Monitor(drives, SqliteDriveOrderStore.ForDataPath(_dataDir));
        await restarted.PollOnceAsync();
        Assert.Equal("H:1 I:2 G:0", Names(restarted));
    }

    [Fact]
    public async Task An_unplugged_drive_keeps_its_place_through_other_moves()
    {
        var drives = new FakeDrives { Drives = [new(0, "D:", HardwareId: "a"), new(1, "E:", HardwareId: "b"), new(2, "F:", HardwareId: "c")] };
        var store = SqliteDriveOrderStore.ForDataPath(_dataDir);
        var monitor = Monitor(drives, store);
        await monitor.PollOnceAsync();
        Assert.True(monitor.MoveDrive(2, 0));               // c a b

        drives.Drives = [new(0, "D:", HardwareId: "a"), new(1, "E:", HardwareId: "b")];
        await monitor.PollOnceAsync();
        Assert.True(monitor.MoveDrive(1, 0));               // b a, with c still first
        Assert.Equal(["c", "b", "a"], store.GetOrder());
    }

    [Fact]
    public async Task Drives_without_a_hardware_id_or_not_there_cant_be_moved()
    {
        var drives = new FakeDrives { Drives = [new(0, "D:", HardwareId: "a"), new(1, "E:")] };
        var monitor = Monitor(drives, SqliteDriveOrderStore.ForDataPath(_dataDir));
        await monitor.PollOnceAsync();
        Assert.False(monitor.MoveDrive(1, 0));
        Assert.False(monitor.MoveDrive(7, 0));
        Assert.False(Monitor(drives, order: null).MoveDrive(0, 1));
        Assert.Equal("D:0 E:1", Names(monitor));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }
}
