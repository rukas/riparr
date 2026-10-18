using System.Runtime.InteropServices;

namespace Riparr.Infrastructure.Io;

/// <summary>
/// Free-space and volume-identity helpers for the pre-rip disk-space check. Resolves the volume that
/// backs a path by longest-prefix match against the mounted drives, so it works for Windows drive
/// letters (<c>C:\</c>) and Linux/Docker bind mounts alike (e.g. a <c>/movies</c> volume distinct from
/// the container root). Windows network shares (<c>\\server\share\…</c>) aren't drives, so their free
/// space comes from the share itself.
/// </summary>
public static class DiskSpace
{
    /// <summary>The mounted volume that contains <paramref name="path"/> (longest matching root), or
    /// <c>null</c> if none can be resolved. The path need not exist yet.</summary>
    public static DriveInfo? VolumeFor(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return null; }

        DriveInfo? best = null;
        var bestLen = -1;
        // Not optical drives: asking one that's stuck on a disc whether it's ready can hang, and a rip never
        // writes to one anyway.
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType != DriveType.CDRom))
        {
            string root;
            try
            {
                if (!d.IsReady) continue;
                root = d.RootDirectory.FullName;
            }
            catch { continue; }

            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && root.Length > bestLen)
            {
                best = d;
                bestLen = root.Length;
            }
        }
        return best;
    }

    /// <summary>Bytes free on the volume backing <paramref name="path"/>, or <c>null</c> when it can't be
    /// determined (the caller then skips the space check rather than falsely blocking a rip).</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            if (VolumeFor(path) is { } volume) return volume.AvailableFreeSpace;
            return OperatingSystem.IsWindows() && UncShareRoot(path) is not null ? ShareFreeBytes(path) : null;
        }
        catch { return null; }
    }

    /// <summary><c>\\server\share</c> for a Windows network path, else <c>null</c>.</summary>
    public static string? UncShareRoot(string path)
    {
        // \\?\ and \\.\ are device paths, not shares.
        if (!OperatingSystem.IsWindows() || !path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return null;
        string? root;
        try { root = Path.GetPathRoot(path)?.TrimEnd('\\'); }
        catch { return null; }
        // Server and share both present: \\server\share has a third backslash.
        return root is not null && root.IndexOf('\\', 2) > 2 ? root : null;
    }

    // Free space the share gives this user (quotas included), asked of the nearest folder that exists, since a
    // media folder may not have been created yet.
    private static long? ShareFreeBytes(string path)
    {
        var dir = path;
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            dir = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(dir)) return null;
        if (!dir.EndsWith('\\')) dir += '\\';
        return GetDiskFreeSpaceEx(dir, out var available, out _, out _) ? (long)available : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(
        string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    /// <summary>Whether two paths live on the same volume (so rips into them compete for the same free
    /// space). Unresolved volumes compare as different.</summary>
    public static bool SameVolume(string a, string b)
    {
        var va = VolumeFor(a)?.Name ?? UncShareRoot(a);
        var vb = VolumeFor(b)?.Name ?? UncShareRoot(b);
        return va is not null && vb is not null
            && string.Equals(va, vb, StringComparison.OrdinalIgnoreCase);
    }
}
