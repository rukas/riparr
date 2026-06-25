using System.Text.RegularExpressions;

namespace Ripper.Core.Util;

/// <summary>
/// Parses a duration string into whole seconds. Direct port of <c>Get-DurationSeconds</c>
/// (Rip-Disc.ps1): accepts plain seconds, H:MM:SS / HH:MM:SS(.fff), or MM:SS(.fff). Returns
/// <c>null</c> for empty/whitespace or unrecognized input.
/// </summary>
public static partial class DurationParser
{
    public static int? ToSeconds(string? duration)
    {
        if (string.IsNullOrWhiteSpace(duration)) return null;
        var d = duration.Trim();

        // Plain seconds (e.g. "5430")
        if (PlainSeconds().IsMatch(d)) return int.Parse(d);

        // H:MM:SS or HH:MM:SS(.fff)
        var m = HoursMinutesSeconds().Match(d);
        if (m.Success)
        {
            return (int.Parse(m.Groups[1].Value) * 3600)
                 + (int.Parse(m.Groups[2].Value) * 60)
                 + int.Parse(m.Groups[3].Value);
        }

        // MM:SS(.fff)
        m = MinutesSeconds().Match(d);
        if (m.Success)
        {
            return (int.Parse(m.Groups[1].Value) * 60) + int.Parse(m.Groups[2].Value);
        }

        return null;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex PlainSeconds();

    [GeneratedRegex(@"^(\d+):(\d{1,2}):(\d{1,2})(?:\.\d+)?$")]
    private static partial Regex HoursMinutesSeconds();

    [GeneratedRegex(@"^(\d{1,2}):(\d{1,2})(?:\.\d+)?$")]
    private static partial Regex MinutesSeconds();
}
