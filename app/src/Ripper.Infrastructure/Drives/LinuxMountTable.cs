namespace Ripper.Infrastructure.Drives;

/// <summary>
/// Parses the kernel's <c>/proc/mounts</c> table to find where a block device (e.g. <c>/dev/sr0</c>)
/// is mounted. Pure string handling so it can be unit-tested with sample table text. Each line is
/// <c>device mountpoint fstype options dump pass</c>, space-separated, with octal escapes
/// (<c>\040</c> space, <c>\011</c> tab, <c>\012</c> newline, <c>\134</c> backslash) in the first two
/// fields.
/// </summary>
public static class LinuxMountTable
{
    /// <summary>
    /// Return the mount point for <paramref name="device"/> in the given <c>/proc/mounts</c> text,
    /// or <c>null</c> if the device is not mounted. If a device is listed more than once, the last
    /// (most recent) mount wins.
    /// </summary>
    public static string? FindMountPoint(string procMountsText, string device)
    {
        if (string.IsNullOrEmpty(procMountsText) || string.IsNullOrEmpty(device)) return null;

        string? result = null;
        foreach (var rawLine in procMountsText.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            var firstSpace = line.IndexOf(' ');
            if (firstSpace < 0) continue;
            var secondSpace = line.IndexOf(' ', firstSpace + 1);
            if (secondSpace < 0) continue;

            var dev = Unescape(line[..firstSpace]);
            if (!string.Equals(dev, device, StringComparison.Ordinal)) continue;

            result = Unescape(line[(firstSpace + 1)..secondSpace]);
        }

        return result;
    }

    // Decode the octal escapes /proc/mounts uses for whitespace/backslash in path fields.
    private static string Unescape(string field)
    {
        if (!field.Contains('\\')) return field;

        var sb = new System.Text.StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length &&
                IsOctal(field[i + 1]) && IsOctal(field[i + 2]) && IsOctal(field[i + 3]))
            {
                var value = ((field[i + 1] - '0') << 6) | ((field[i + 2] - '0') << 3) | (field[i + 3] - '0');
                sb.Append((char)value);
                i += 3;
            }
            else
            {
                sb.Append(field[i]);
            }
        }

        return sb.ToString();
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';
}
