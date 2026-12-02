using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// Extracts the cut/edition from a DiscDB main-feature name, per the community naming convention
/// ("This Is 40 (Unrated)" vs media title "This Is 40" → "Unrated"). This is what turns the
/// convention's parenthetical into a Plex <c>{edition-X}</c> filename tag - the movie title in
/// library filenames stays clean and the cut rides in the tag.
/// </summary>
public static partial class EditionExtractor
{
    /// <summary>
    /// The cut encoded in <paramref name="titleName"/>, or null when there's no trailing
    /// parenthetical or the part before it isn't the movie title (so a bare-titled cut, or a title
    /// that legitimately ends in parentheses, never invents an edition).
    /// </summary>
    public static string? FromTitleName(string? mediaTitle, string? titleName)
    {
        if (string.IsNullOrWhiteSpace(titleName)) return null;
        var match = TrailingParenthetical().Match(titleName.Trim());
        if (!match.Success) return null;

        // DiscDB names often drop punctuation the media title has ("Batman v Superman: Dawn of
        // Justice" → "Batman v Superman Dawn of Justice (Extended Edition)"), so compare loosely.
        var prefix = Normalize(titleName.Trim()[..match.Index]);
        return prefix.Length > 0 && prefix == Normalize(mediaTitle)
            ? match.Groups[1].Value.Trim()
            : null;
    }

    [GeneratedRegex(@"\(([^()]+)\)$")]
    private static partial Regex TrailingParenthetical();

    private static string Normalize(string? value) =>
        new([.. (value ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit)]);
}
