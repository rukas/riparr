using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Remembers one machine's drives, so a drive that's unplugged (or switched off) can stay in the list as
/// <see cref="OpticalDrive.Disconnected"/> instead of vanishing. Kept in memory: a restart starts over with the
/// drives that are plugged in. A drive that offered nothing to know it by isn't remembered, since it couldn't
/// be recognised when it came back.
/// </summary>
public sealed class UnpluggedDrives
{
    /// <summary>A disconnected drive's index: it has no position on its machine for a call to go to.</summary>
    public const int NoIndex = -1;

    private readonly object _gate = new();
    private readonly Dictionary<string, OpticalDrive> _seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Take note of the drives the machine lists now, and return the ones seen before that aren't among them,
    /// marked disconnected, by name.
    /// </summary>
    public IReadOnlyList<OpticalDrive> Update(IReadOnlyList<OpticalDrive> listed)
    {
        lock (_gate)
        {
            foreach (var (id, _) in _seen.Where(s => listed.Any(d => IsNow(s.Value, d))).ToList()) _seen.Remove(id);
            foreach (var drive in listed)
                if (drive.HardwareId is { Length: > 0 } id) _seen[id] = drive;

            return
            [
                .. _seen.Values
                    .Where(s => !listed.Any(d => SameId(s, d)))
                    .Select(d => d with { Index = NoIndex, Disconnected = true, HasMedia = false, Responding = true })
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            ];
        }
    }

    private static bool SameId(OpticalDrive a, OpticalDrive b) =>
        string.Equals(a.HardwareId, b.HardwareId, StringComparison.OrdinalIgnoreCase);

    // A listed drive that is the remembered one under another id, so it isn't shown twice. Two identical drives
    // behind identical USB bridges change ids when one is unplugged (see DriveHardwareId), but not device paths.
    // And while Windows is too stuck to describe its drives, they're listed by letter alone.
    private static bool IsNow(OpticalDrive seen, OpticalDrive listed) =>
        string.IsNullOrEmpty(listed.HardwareId)
            ? string.Equals(seen.Name, listed.Name, StringComparison.OrdinalIgnoreCase)
            : !SameId(seen, listed) && seen.Hardware?.DevicePath is { Length: > 0 } path
                && string.Equals(path, listed.Hardware?.DevicePath, StringComparison.OrdinalIgnoreCase);
}
