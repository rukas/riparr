using System.Text.RegularExpressions;

namespace Riparr.Core.Parsing;

/// <summary>Why a scan found no titles, said for the user.</summary>
public enum DiscScanFailureKind
{
    /// <summary>No titles and nothing MakeMKV said explains it: no disc, an open tray, or an unreadable disc.</summary>
    NoTitles,

    /// <summary>The disc's AACS keys aren't in this MakeMKV's key database, so it can't be decrypted.</summary>
    AacsKeyUnknown,
}

/// <summary>
/// A scan that found no titles, explained for the drive board: <see cref="Message"/> is the plain-language
/// reason and what to do, <see cref="Details"/> are MakeMKV's own messages (shown folded away), and
/// <see cref="ReportUrl"/> is the link MakeMKV asks people to report an unknown AACS version at.
/// <see cref="RetryHelps"/> is false when scanning again can't succeed until something else changes.
/// </summary>
public sealed partial record DiscScanFailure(
    DiscScanFailureKind Kind,
    string Message,
    IReadOnlyList<string> Details,
    string? ReportUrl = null,
    bool RetryHelps = true)
{
    // MakeMKV MSG codes (see makemkvcon's robot output) that mean the disc's keys are missing:
    // 3303 "The volume key is unknown for this disc - video can't be decrypted",
    // 3310 "This disc uses newer version of AACS protection. Please let us know about it …",
    // 3332 "Saved AACS dump file as …" (written alongside the two above).
    private static readonly HashSet<int> AacsCodes = [3303, 3310, 3332];

    /// <summary>
    /// Explains a scan that found no titles from MakeMKV's problem messages (the parser's
    /// <c>DiscInfo.Errors</c>, each formatted <c>"&lt;code&gt; - &lt;text&gt;"</c>).
    /// </summary>
    public static DiscScanFailure FromMakeMkvMessages(IReadOnlyList<string> errors)
    {
        var details = errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();

        if (details.Any(IsAacsMessage))
        {
            var mkb = details.Select(e => MkbVersion().Match(e)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            var url = details.Select(e => ReportLink().Match(e)).FirstOrDefault(m => m.Success)?.Value;
            var which = mkb is not null ? $"AACS MKB v{mkb}" : "AACS";
            return new DiscScanFailure(
                DiscScanFailureKind.AacsKeyUnknown,
                $"MakeMKV can't decrypt this disc yet: it uses newer copy protection ({which}) than your MakeMKV " +
                "has keys for. Update MakeMKV, then scan again. If you're already on the latest version, the keys " +
                "for this disc aren't out yet.",
                details,
                url,
                RetryHelps: false);
        }

        return new DiscScanFailure(
            DiscScanFailureKind.NoTitles,
            "No titles were found on the disc. Make sure a disc is inserted and the tray is closed, then scan again.",
            details);
    }

    private static bool IsAacsMessage(string error)
    {
        var dash = error.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && int.TryParse(error.AsSpan(0, dash), out var code) && AacsCodes.Contains(code)) return true;
        return error.Contains("volume key is unknown", StringComparison.OrdinalIgnoreCase)
            || error.Contains("newer version of AACS", StringComparison.OrdinalIgnoreCase);
    }

    // The AACS dump MakeMKV saves is named after the disc's Media Key Block version, e.g. "MKB_v82_…".
    [GeneratedRegex(@"MKB_v(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MkbVersion();

    [GeneratedRegex(@"https?://(?:www\.)?makemkv\.com/a/\?\S+", RegexOptions.IgnoreCase)]
    private static partial Regex ReportLink();
}

/// <summary>A scan that found no titles; <see cref="Failure"/> says why and what to do.</summary>
public sealed class DiscScanException(DiscScanFailure failure) : InvalidOperationException(failure.Message)
{
    public DiscScanFailure Failure { get; } = failure;
}
