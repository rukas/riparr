using Riparr.Core.Models;
using Riparr.Infrastructure.Drives;

namespace Riparr.Tests;

#pragma warning disable CA1416 // The Windows calls are faked, so these run anywhere.

// What the drive list says when Windows hangs or fails on a drive, and when drives are unplugged meanwhile.
public sealed class WindowsDriveServiceTests : IDisposable
{
    private static readonly OpticalDrive Dvd = new(0, "D:", "DVD", HardwareId: "dvd");
    private static readonly OpticalDrive BluRay = new(1, "E:", "Blu-ray", HardwareId: "bluray");

    // Held until the test ends: a call that waits on it is a call Windows never answers.
    private readonly ManualResetEventSlim _never = new();

    private volatile string[] _letters = [@"C:\", @"D:\", @"E:\"];
    private volatile string? _stuck;
    private Func<IReadOnlyList<OpticalDrive>> _query = () => [Dvd, BluRay];
    private int _queries;

    private WindowsDriveService Service() => new(
        () => { Interlocked.Increment(ref _queries); return _query(); },
        () => _letters,
        name => { if (name == _stuck) _never.Wait(); return false; })
    {
        QueryLimit = TimeSpan.FromSeconds(1),
        ProbeLimit = TimeSpan.FromSeconds(1),
    };

    private IReadOnlyList<OpticalDrive> Hang()
    {
        _never.Wait();
        return [Dvd, BluRay];
    }

    public void Dispose() => _never.Set();

    // The Blu-ray drive sticks and hangs the query: the DVD drive answers its probe, the Blu-ray drive doesn't.
    private async Task<WindowsDriveService> WithStuckBluRayAsync()
    {
        var service = Service();
        Assert.Equal([Dvd, BluRay], await service.ListDrivesAsync());
        _query = Hang;
        _stuck = "E:";
        Assert.Equal([Dvd, BluRay with { Responding = false }], await service.ListDrivesAsync());
        return service;
    }

    [Fact]
    public async Task Drives_unplugged_while_the_query_hangs_drop_off_the_list()
    {
        var service = await WithStuckBluRayAsync();

        // Even the new query gets no answer: the missing drive letters are enough.
        _letters = [@"C:\", @"D:\"];
        Assert.Equal([Dvd], await service.ListDrivesAsync());
    }

    [Fact]
    public async Task Remaining_drives_are_renumbered_when_one_before_them_is_unplugged()
    {
        var service = await WithStuckBluRayAsync();

        _letters = [@"C:\", @"E:\"];
        Assert.Equal([BluRay with { Index = 0, Responding = false }], await service.ListDrivesAsync());
    }

    [Fact]
    public async Task A_hung_query_is_given_up_when_drives_change_and_not_before()
    {
        var service = await WithStuckBluRayAsync();
        await service.ListDrivesAsync();
        Assert.Equal(2, _queries);

        _letters = [@"C:\"];
        _query = () => [];
        Assert.Empty(await service.ListDrivesAsync());
        Assert.Equal(3, _queries);
    }

    [Fact]
    public async Task A_stuck_drive_plugged_back_in_starts_clean()
    {
        var service = await WithStuckBluRayAsync();
        _letters = [@"C:\"];
        _query = () => [];
        Assert.Empty(await service.ListDrivesAsync());

        _letters = [@"C:\", @"D:\", @"E:\"];
        _stuck = null;
        _query = () => [Dvd, BluRay];
        Assert.Equal([Dvd, BluRay], await service.ListDrivesAsync());

        // A later hang asks the drive again rather than reusing the probe that hung before it was unplugged.
        _query = Hang;
        Assert.Equal([Dvd, BluRay], await service.ListDrivesAsync());
    }

    [Fact]
    public async Task A_failed_query_is_asked_again()
    {
        var service = Service();
        _query = () => throw new InvalidOperationException("WMI hiccup");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListDrivesAsync());

        _query = () => [Dvd];
        Assert.Equal([Dvd], await service.ListDrivesAsync());
    }
}
