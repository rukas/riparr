using System.Text.RegularExpressions;

namespace Riparr.Core.Contribution;

/// <summary>
/// Identifies which TheDiscDB contribution + disc a raw MakeMKV log should be uploaded to. After the
/// user creates the contribution and adds a disc in their logged-in browser, TheDiscDB's upload page
/// exposes a logs URL of the form <c>/api/contribute/{contributionId}/discs/{discId}/logs</c>. The
/// user pastes that URL (or the contribution page URL, or just the two ids) back into Riparr; this
/// parses it so the app can POST the log to the anonymous logs endpoint on the user's behalf.
/// </summary>
public sealed partial record ContributionLogTarget(string ContributionId, string DiscId)
{
    /// <summary>The absolute anonymous log-upload endpoint for this target.</summary>
    public string LogsUrl(string baseUrl) =>
        $"{baseUrl.TrimEnd('/')}/api/contribute/{ContributionId}/discs/{DiscId}/logs";

    /// <summary>The absolute anonymous log-error reset endpoint for this target.</summary>
    public string LogsErrorUrl(string baseUrl) => $"{LogsUrl(baseUrl)}/error";

    /// <summary>
    /// Parse a pasted value into a target. Accepts: a full or relative URL containing
    /// <c>.../contribute/{cid}/discs/{did}/...</c> or <c>.../contribution/{cid}/discs/{did}/...</c>
    /// (the upload, identify, and logs URLs all match), or two bare ids separated by whitespace,
    /// comma, or slash (e.g. <c>"abc def"</c> or <c>"abc/def"</c>).
    /// </summary>
    public static bool TryParse(string? input, out ContributionLogTarget target)
    {
        target = new ContributionLogTarget("", "");
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input.Trim();

        var m = UrlPattern().Match(trimmed);
        if (m.Success)
        {
            target = new ContributionLogTarget(m.Groups["cid"].Value, m.Groups["did"].Value);
            return true;
        }

        // Fall back to two bare ids. Reject anything that still looks like a URL/path so a
        // mistyped URL surfaces as an error rather than parsing into garbage ids.
        if (!trimmed.Contains("://") && !trimmed.Contains('/'))
        {
            var parts = trimmed.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                target = new ContributionLogTarget(parts[0], parts[1]);
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"contribut(?:e|ion)/(?<cid>[^/\s?#]+)/discs?/(?<did>[^/\s?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}
