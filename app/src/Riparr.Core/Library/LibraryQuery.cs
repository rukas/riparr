using System.Text.RegularExpressions;

namespace Riparr.Core.Library;

/// <summary>What the library search box was given.</summary>
public enum LibraryQueryKind
{
    Title,
    Upc,
    Asin,
}

/// <summary>
/// One search-box entry, classified. All digits (spaces and dashes allowed) of a barcode's length is a UPC/EAN;
/// a <c>B0…</c> 10-character code is an Amazon ASIN; anything else is a title, with a trailing year
/// ("Heat 1995", "Heat (1995)") split off to narrow the match.
/// </summary>
public sealed partial record LibraryQuery(LibraryQueryKind Kind, string Text, int? Year)
{
    public static LibraryQuery? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();

        var compact = text.Replace(" ", "").Replace("-", "");
        if (compact.Length is 8 or 12 or 13 or 14 && compact.All(char.IsAsciiDigit))
            return new LibraryQuery(LibraryQueryKind.Upc, compact, null);
        if (AsinPattern().IsMatch(compact))
            return new LibraryQuery(LibraryQueryKind.Asin, compact.ToUpperInvariant(), null);

        var year = YearPattern().Match(text);
        if (year.Success && year.Index > 0)
        {
            var title = text[..year.Index].Trim();
            if (title.Length > 0)
                return new LibraryQuery(LibraryQueryKind.Title, title, int.Parse(year.Groups["year"].Value));
        }
        return new LibraryQuery(LibraryQueryKind.Title, text, null);
    }

    [GeneratedRegex("^B0[A-Z0-9]{8}$", RegexOptions.IgnoreCase)]
    private static partial Regex AsinPattern();

    [GeneratedRegex(@"\s*\(?(?<year>(19|20)\d\d)\)?\s*$")]
    private static partial Regex YearPattern();
}
