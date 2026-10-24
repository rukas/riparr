namespace Riparr.Core.Util;

/// <summary>
/// The pre-rip free-space rule, shared by the server's library check and a Riparr Agent's staging check:
/// what this rip writes, plus what other queued or running rips on the same volume will write (counted at
/// full size, deliberately conservative), plus the minimum-free floor, must fit in the volume's free space.
/// Unknown free space never blocks.
/// </summary>
public static class FreeSpaceCheck
{
    private const double BytesPerGb = 1024d * 1024 * 1024;

    /// <summary>
    /// The message for a rip that doesn't fit, or null when it does. <paramref name="volume"/> names the place
    /// ("D:\", "Laptop (C:)"); <paramref name="floorSetting"/> names where the floor is changed.
    /// </summary>
    public static string? Error(
        long? freeBytes, long neededBytes, long inFlightBytes, long minFreeBytes, string volume,
        string floorSetting = "the minimum free space in Settings")
    {
        if (freeBytes is not { } free) return null;
        var floor = Math.Max(0, minFreeBytes);
        if (free >= neededBytes + inFlightBytes + floor) return null;

        var msg = $"Not enough free space on {volume}: this disc needs {Gb(neededBytes)} GB";
        if (inFlightBytes > 0) msg += $", another {Gb(inFlightBytes)} GB is still ripping to this volume";
        if (floor > 0) msg += $", and a {Gb(floor)} GB minimum-free floor is set";
        msg += $" — but only {Gb(free)} GB is free. Free up space" + (floor > 0 ? $" or lower {floorSetting}." : ".");
        return msg;
    }

    private static string Gb(long bytes) => (bytes / BytesPerGb).ToString("0.0");
}
