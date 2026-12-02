using System.Globalization;
using System.Text;

namespace Riparr.Core.Library;

/// <summary>
/// A title folded for matching across Riparr, Plex and TheDiscDB: lowercase, accents and punctuation
/// dropped, "&amp;" read as "and", and a leading "the", "a" or "an" ignored. "The Lord of the Rings: The
/// Two Towers" and "lord of the rings two towers" don't match (the inner "the" stays) - this is for
/// spelling differences, not fuzzy search.
/// </summary>
public static class TitleKey
{
    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var decomposed = title.Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                lastWasSpace = false;
            }
            else if (c == '\'' || c == '’')
            {
                // "Ocean's" and "Oceans" are the same title.
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }
        var key = sb.ToString().Trim();
        foreach (var article in new[] { "the ", "a ", "an " })
        {
            if (key.StartsWith(article, StringComparison.Ordinal) && key.Length > article.Length)
                return key[article.Length..];
        }
        return key;
    }

    /// <summary>How well <paramref name="candidateKey"/> answers <paramref name="queryKey"/> (both
    /// normalized): 3 exact, 2 starts with it, 1 has it at the start of a later word ("matr" finds "the
    /// matrix", "two towers" finds "lord of the rings the two towers"), 0 no match.</summary>
    public static int MatchScore(string queryKey, string candidateKey)
    {
        if (queryKey.Length == 0 || candidateKey.Length == 0) return 0;
        if (candidateKey == queryKey) return 3;
        if (candidateKey.StartsWith(queryKey, StringComparison.Ordinal)) return 2;
        if ($" {candidateKey}".Contains($" {queryKey}", StringComparison.Ordinal)) return 1;
        return 0;
    }
}
