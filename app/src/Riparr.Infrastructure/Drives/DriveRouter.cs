using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Agents;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// The one <see cref="IDriveService"/> and <see cref="IMakeMkvClient"/> the rest of Riparr sees, over every
/// machine's drives (<see cref="DriveSourceCatalog"/>): this server's own and each Riparr Agent's. It lists
/// all of them under the stable numbers <see cref="DriveRegistry"/> hands out, tagged with their machine, and
/// sends each call to the drive's machine with that machine's own <c>disc:N</c>.
/// <para>
/// With only this server's drives (no agents), every call goes straight to the platform services, so a
/// local-only setup behaves as before; its drives just keep their numbers through replugs.
/// </para>
/// <para>
/// A drive that's unplugged stays in the list, marked <see cref="OpticalDrive.Disconnected"/>, until Riparr
/// restarts or its agent is removed. Calls don't reach it: it has no <c>disc:N</c> until it's plugged back in.
/// </para>
/// </summary>
public sealed class DriveRouter(DriveSourceCatalog catalog, DriveRegistry registry, ILogger<DriveRouter> logger)
    : IDriveService, IMakeMkvClient
{
    private readonly object _gate = new();
    private Dictionary<int, Route> _routes = [];
    // The drives each machine has had, by its id.
    private readonly Dictionary<string, UnpluggedDrives> _unplugged = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Route(DriveSource Source, int LocalIndex);

    public async Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default)
    {
        var sources = catalog.GetSources();
        var lists = await Task.WhenAll(sources.Select(s => ListSourceAsync(s, ct)));

        var routes = new Dictionary<int, Route>();
        var all = new List<OpticalDrive>();
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            foreach (var drive in lists[i] ?? [])
            {
                var registration = registry.Register(source.Id, source.Name, drive);
                // Two drives a machine reports under one key (shouldn't happen: ids are made unique per
                // machine) would collide on one number; keep the first rather than misroute.
                if (!routes.TryAdd(registration.Index, new Route(source, drive.Index))) continue;
                all.Add(drive with
                {
                    Index = registration.Index,
                    HardwareId = registration.HardwareId,
                    Source = source.Id,
                    SourceName = source.Name,
                });
            }
        }

        AddUnplugged(sources, lists, all);
        lock (_gate) _routes = routes;
        return [.. all.OrderBy(d => d.Index)];
    }

    // The drives each machine had and doesn't list any more. A machine that failed to list says nothing about its
    // drives, and one that's gone from the catalog (a removed agent) takes its drives with it.
    private void AddUnplugged(IReadOnlyList<DriveSource> sources, IReadOnlyList<OpticalDrive>?[] lists, List<OpticalDrive> all)
    {
        var numbers = all.Select(d => d.Index).ToHashSet();
        lock (_gate)
        {
            foreach (var id in _unplugged.Keys.Where(id => !sources.Any(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList())
                _unplugged.Remove(id);

            for (var i = 0; i < sources.Count; i++)
            {
                if (lists[i] is not { } listed) continue;
                var source = sources[i];
                if (!_unplugged.TryGetValue(source.Id, out var memory)) _unplugged[source.Id] = memory = new UnpluggedDrives();
                // With its agent offline there's no telling whether a drive is still unplugged: offline, like the rest.
                var offline = source.Drives is AgentDriveSource { Connected: false };
                foreach (var drive in memory.Update(listed))
                {
                    var registration = registry.Register(source.Id, source.Name, drive);
                    if (!numbers.Add(registration.Index)) continue;
                    all.Add(drive with
                    {
                        Index = registration.Index,
                        HardwareId = registration.HardwareId,
                        Source = source.Id,
                        SourceName = source.Name,
                        Offline = offline,
                        Disconnected = !offline,
                    });
                }
            }
        }
    }

    // Null when the machine couldn't list its drives.
    private async Task<IReadOnlyList<OpticalDrive>?> ListSourceAsync(DriveSource source, CancellationToken ct)
    {
        try
        {
            return await source.Drives.ListDrivesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One machine failing to list mustn't hide every other machine's drives.
            logger.LogWarning(ex, "Listing drives on {Source} failed", source.Name);
            return null;
        }
    }

    // The machine and its own index for a drive number, refreshing the drive list once when the number
    // isn't known yet (a call that arrives before the first poll, or right after a drive appeared).
    private async Task<Route?> RouteAsync(int driveIndex, CancellationToken ct)
    {
        if (TryRoute(driveIndex) is { } known) return known;
        await ListDrivesAsync(ct);
        return TryRoute(driveIndex);
    }

    /// <summary>The drive's index on its own machine (its MakeMKV <c>disc:N</c> there); null when unknown.</summary>
    public int? LocalIndexFor(int driveIndex) => TryRoute(driveIndex)?.LocalIndex;

    /// <summary>The machine a drive number is on, as of the last drive list; null when unknown.</summary>
    public DriveSource? SourceFor(int driveIndex) => TryRoute(driveIndex)?.Source;

    private Route? TryRoute(int driveIndex)
    {
        lock (_gate) return _routes.GetValueOrDefault(driveIndex);
    }

    private async Task<Route> RequireRouteAsync(int driveIndex, CancellationToken ct) =>
        await RouteAsync(driveIndex, ct) ?? throw new InvalidOperationException($"Drive {driveIndex} isn't available.");

    public async Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
        await RouteAsync(driveIndex, ct) is { } r
            ? await r.Source.Drives.ReadDiscStructureAsync(r.LocalIndex, ct)
            : null;

    public async Task EjectAsync(int driveIndex, CancellationToken ct = default)
    {
        if (await RouteAsync(driveIndex, ct) is { } r)
            await r.Source.Drives.EjectAsync(r.LocalIndex, ct);
    }

    /// <summary>True when any machine has a runnable MakeMKV.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        foreach (var source in catalog.GetSources())
        {
            try
            {
                if (await source.MakeMkv.IsAvailableAsync(ct)) return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "MakeMKV check on {Source} failed", source.Name);
            }
        }
        return false;
    }

    public async Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
    {
        var r = await RequireRouteAsync(driveIndex, ct);
        return await r.Source.MakeMkv.ScanDiscAsync(r.LocalIndex, minLengthSec, ct);
    }

    public async IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var r = await RequireRouteAsync(driveIndex, ct);
        await foreach (var p in r.Source.MakeMkv
            .RipTitleAsync(r.LocalIndex, titleIndex, outDir, minLengthSec, selectionRule, ct)
            .WithCancellation(ct))
        {
            yield return p;
        }
    }

    public bool DefersOutput(int driveIndex) =>
        TryRoute(driveIndex) is { } r && r.Source.MakeMkv.DefersOutput(r.LocalIndex);

    public Task<string>? WaitForOutputAsync(
        int driveIndex, int titleIndex, string outDir, Action<RipProgress>? progress, CancellationToken ct = default) =>
        TryRoute(driveIndex) is { } r ? r.Source.MakeMkv.WaitForOutputAsync(r.LocalIndex, titleIndex, outDir, progress, ct) : null;

    /// <summary>True when any machine can rip a whole disc in one pass; ask per drive with
    /// <see cref="SupportsRipAllFor"/>.</summary>
    public bool SupportsRipAll => catalog.GetSources().Any(s => s.MakeMkv.SupportsRipAll);

    public bool SupportsRipAllFor(int driveIndex) => TryRoute(driveIndex)?.Source.MakeMkv.SupportsRipAll ?? false;

    public async IAsyncEnumerable<RipProgress> RipAllAsync(
        int driveIndex, string outDir, int minLengthSec, string? selectionRule = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var r = await RequireRouteAsync(driveIndex, ct);
        await foreach (var p in r.Source.MakeMkv
            .RipAllAsync(r.LocalIndex, outDir, minLengthSec, selectionRule, ct)
            .WithCancellation(ct))
        {
            yield return p;
        }
    }
}
