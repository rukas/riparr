using System.Text.RegularExpressions;

namespace Riparr.Core.Parsing;

/// <summary>
/// What MakeMKV itself said just before it failed. An exit code alone ("Exit code: 1") doesn't tell a
/// scratched disc from a full drive or a missing key; the last few robot <c>MSG</c> lines (and anything on
/// stderr) usually do. Feed it every stdout line; it keeps only the latest messages.
/// </summary>
public sealed partial class MakeMkvFailureDetail(int keep = 3, int maxLength = 400)
{
    private readonly Queue<string> _recent = new();

    /// <summary>Remember the line's message when it is a robot <c>MSG</c> line; other lines are ignored.</summary>
    public void Observe(string? line)
    {
        if (MessageText(line) is not { Length: > 0 } text) return;
        if (_recent.Count > 0 && _recent.Last() == text) return; // MakeMKV repeats itself on retries
        _recent.Enqueue(text);
        while (_recent.Count > keep) _recent.Dequeue();
    }

    /// <summary>The latest messages, then stderr, as one line; empty when MakeMKV said nothing.</summary>
    public string Describe(string? stderr = null)
    {
        var parts = _recent.ToList();
        var err = string.Join(' ', (stderr ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (err.Length > 0) parts.Add(err);
        var text = string.Join(' ', parts);
        return text.Length <= maxLength ? text : text[..maxLength].TrimEnd() + "…";
    }

    /// <summary><paramref name="summary"/>, followed by what MakeMKV said (when it said anything).</summary>
    public string Append(string summary, string? stderr = null) =>
        Describe(stderr) is { Length: > 0 } detail ? $"{summary} {detail}" : summary;

    /// <summary>The detail for a finished run's whole robot output (a scan).</summary>
    public static MakeMkvFailureDetail From(string? output)
    {
        var detail = new MakeMkvFailureDetail();
        foreach (var line in (output ?? "").Split('\n')) detail.Observe(line);
        return detail;
    }

    /// <summary>The human-readable text of a robot <c>MSG:code,flags,count,"text",...</c> line, else null.</summary>
    public static string? MessageText(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var match = MsgLine().Match(line.TrimStart());
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"^MSG:\d+,\d+,\d+,""([^""]*)""")]
    private static partial Regex MsgLine();
}
