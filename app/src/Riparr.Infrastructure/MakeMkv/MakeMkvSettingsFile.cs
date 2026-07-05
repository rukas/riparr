namespace Riparr.Infrastructure.MakeMkv;

/// <summary>
/// Pure line-level editing of MakeMKV's <c>settings.conf</c> (the Linux/macOS settings store, one
/// <c>key = "value"</c> per line). Only the requested key is touched — every other line survives
/// byte-for-byte, so concurrent GUI-managed settings aren't disturbed.
/// </summary>
public static class MakeMkvSettingsFile
{
    /// <summary>Read a key's (unquoted) value, or <c>null</c> when the key isn't present.</summary>
    public static string? ReadValue(string content, string key)
    {
        foreach (var line in Lines(content))
        {
            if (TryParseLine(line, key, out var value)) return value;
        }
        return null;
    }

    /// <summary>Set (or add) a key. Returns the new file content.</summary>
    public static string Upsert(string content, string key, string value)
    {
        var lines = Lines(content).ToList();
        var newLine = $"{key} = \"{value}\"";
        var index = lines.FindIndex(l => TryParseLine(l, key, out _));
        if (index >= 0) lines[index] = newLine;
        else
        {
            // Drop the split's trailing blank line before appending so repeated upserts don't grow gaps.
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.Add(newLine);
        }
        return Render(lines);
    }

    /// <summary>Remove a key (no-op when absent). Returns the new file content.</summary>
    public static string Remove(string content, string key) =>
        Render(Lines(content).Where(l => !TryParseLine(l, key, out _)).ToList());

    // Join back to a single-trailing-newline file. The Lines() split of a "…\n"-terminated file
    // leaves a trailing empty element; drop it so we don't emit a blank line before the final newline.
    private static string Render(List<string> lines)
    {
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? "" : string.Join("\n", lines) + "\n";
    }

    private static IEnumerable<string> Lines(string content) =>
        (content ?? "").Replace("\r\n", "\n").Split('\n');

    // A settings line is `key = "value"` (whitespace-tolerant). Values are quoted; tolerate an
    // unquoted remainder for robustness.
    private static bool TryParseLine(string line, string key, out string value)
    {
        value = "";
        var eq = line.IndexOf('=');
        if (eq < 0) return false;
        if (!line.AsSpan(0, eq).Trim().SequenceEqual(key)) return false;

        var raw = line[(eq + 1)..].Trim();
        value = raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' ? raw[1..^1] : raw;
        return true;
    }
}
