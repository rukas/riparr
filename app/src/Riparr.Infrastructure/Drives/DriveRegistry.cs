using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Hands every physical drive a number it keeps for good. The rest of Riparr (the drive board, rip jobs,
/// the status API, Home Assistant's controls) addresses drives by an int; MakeMKV's own <c>disc:N</c> is a
/// position that shifts when a drive is plugged in or a letter changes, and each machine has its own. The
/// <see cref="DriveRouter"/> asks this registry for a drive's number and translates it back to the machine's
/// <c>disc:N</c> on every call.
/// <para>
/// A drive is identified by its machine plus its hardware id (else its letter or node). A new drive on this
/// server gets its own <c>disc:N</c> as its number when that's free, so an existing setup keeps the numbers it
/// had; anything else gets the lowest number never handed out. Numbers are never reused.
/// </para>
/// <para>
/// Hardware ids key the drive aliases, board order and Home Assistant's drive entities, so they're passed
/// through as they are. Only when another machine registered the same id first (two drives behind identical
/// USB bridges) does this one get the machine's name in front, so the two stay apart.
/// </para>
/// </summary>
public sealed class DriveRegistry(IDriveRegistryStore store)
{
    private readonly object _gate = new();

    /// <summary>The registration for <paramref name="drive"/> (as its machine reports it, with that machine's
    /// own index), creating and saving one the first time the drive is seen.</summary>
    public DriveRegistration Register(string sourceId, string sourceName, OpticalDrive drive)
    {
        var key = drive.HardwareId is { Length: > 0 } id ? id : "name:" + drive.Name;
        lock (_gate)
        {
            var all = store.GetAll();
            var existing = all.FirstOrDefault(r =>
                string.Equals(r.SourceId, sourceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;

            var taken = all.Select(r => r.Index).ToHashSet();
            var index = sourceId == OpticalDrive.LocalSource && drive.Index >= 0 && !taken.Contains(drive.Index)
                ? drive.Index
                : Enumerable.Range(0, taken.Count + 1).First(i => !taken.Contains(i));

            var hardwareId = drive.HardwareId is { Length: > 0 } own
                ? all.Any(r => string.Equals(r.HardwareId, own, StringComparison.OrdinalIgnoreCase))
                    ? $"{sourceName}/{own}"
                    : own
                : null;

            var registration = new DriveRegistration(index, sourceId, key, hardwareId);
            store.Add(registration);
            return registration;
        }
    }
}
