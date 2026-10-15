namespace Riparr.Infrastructure.Io;

/// <summary>
/// Free-space and volume-identity helpers for the pre-rip disk-space check. Resolves the volume that
/// backs a path by longest-prefix match against the mounted drives, so it works for Windows drive
/// letters (<c>C:\</c>) and Linux/Docker bind mounts alike (e.g. a <c>/movies</c> volume distinct from
/// the container root).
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
        try { return VolumeFor(path)?.AvailableFreeSpace; }
        catch { return null; }
    }

    /// <summary>Whether two paths live on the same volume (so rips into them compete for the same free
    /// space). Unresolved volumes compare as different.</summary>
    public static bool SameVolume(string a, string b)
    {
        var va = VolumeFor(a);
        var vb = VolumeFor(b);
        return va is not null && vb is not null
            && string.Equals(va.Name, vb.Name, StringComparison.OrdinalIgnoreCase);
    }
}
