using System.Text.RegularExpressions;

namespace Ripper.Core.Util;

/// <summary>
/// Maps an error message to an actionable, user-facing hint so the UI can advise a fix instead of
/// showing only a generic failure. Direct port of <c>Get-ErrorHint</c> (Rip-Disc.ps1): the patterns
/// are checked in order (first match wins) and matching is case-insensitive, mirroring PowerShell's
/// <c>switch -Regex</c>. Returns <c>null</c> when no pattern matches.
/// </summary>
public static class ErrorHintProvider
{
    private static readonly (string Pattern, string Hint)[] Hints =
    [
        ("MakeMKV not found",
            "Set -MakeMKVPath to your makemkvcon64.exe."),
        ("Insufficient disk space|not enough space",
            "Free up space on the output drive, then Retry."),
        ("sharing violation|being used by another process|locked",
            "A file is locked (antivirus/indexer/cloud sync). Close it and Retry."),
        ("timed out|timeout|remote name|unable to connect|network|could not be resolved",
            "Network/API problem. Check your connection, then Retry."),
        ("MakeMKV (ripping )?failed|read disc|Exit code",
            "Disc/drive problem (dirty disc, copy protection, or drive). Clean the disc and Retry."),
    ];

    public static string? GetHint(string? message)
    {
        var text = message ?? "";
        foreach (var (pattern, hint) in Hints)
        {
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                return hint;
        }
        return null;
    }

    /// <summary>Convenience overload: hint for an exception's message.</summary>
    public static string? GetHint(Exception ex) => GetHint(ex?.Message);
}
