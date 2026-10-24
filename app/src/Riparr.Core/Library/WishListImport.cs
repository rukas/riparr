using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Riparr.Core.Library;

/// <summary>One line of a pasted (or Keep-exported) wish list, taken apart.</summary>
/// <param name="Text">The line as written, bullets and checkboxes removed.</param>
/// <param name="Hints">Title, seasons, formats and year read from it.</param>
/// <param name="MaxPrice">A price written on the line ("$15"), if any.</param>
public sealed record WishImportLine(string Text, TitleHints Hints, decimal? MaxPrice)
{
    public bool WantsSeries => Hints.Seasons.Count > 0 || Hints.AllSeasons;
}

/// <summary>
/// Reads a wish list brought over from elsewhere: text pasted one item per line ("Breaking Bad S3", "Dune 4K", "The
/// Wire all seasons"), or Google Takeout's Keep export (one <c>.json</c> per note). Consumer Google Keep has no API,
/// so this is how a Keep list comes over. Matching the lines to TMDB happens after, with confirmation for anything
/// uncertain.
/// </summary>
public static partial class WishListImport
{
    public static IReadOnlyList<WishImportLine> ParseText(string? text) =>
        (text ?? "").Split('\n')
            .Select(CleanLine)
            .OfType<string>()
            .Select(ParseLine)
            .Where(l => l.Hints.Title.Length > 0)
            .ToList();

    public static WishImportLine ParseLine(string line)
    {
        decimal? price = null;
        var price1 = PricePattern().Match(line);
        if (price1.Success && decimal.TryParse(price1.Groups["p"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var p))
        {
            price = p;
            line = (line[..price1.Index] + line[(price1.Index + price1.Length)..]).Trim();
        }
        return new WishImportLine(line, TitleHints.Parse(line), price);
    }

    /// <summary>The unticked items of a Keep note export: a checklist's unchecked entries, or a text note's lines.
    /// Not a Keep note (or not JSON) gives nothing. Trashed notes are skipped.</summary>
    public static IReadOnlyList<WishImportLine> ParseKeepJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];
            if (root.TryGetProperty("isTrashed", out var trashed) && trashed.ValueKind == JsonValueKind.True) return [];

            var lines = new List<string>();
            if (root.TryGetProperty("listContent", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.TryGetProperty("isChecked", out var done) && done.ValueKind == JsonValueKind.True) continue;
                    if (entry.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) lines.Add(t.GetString()!);
                }
            }
            else if (root.TryGetProperty("textContent", out var content) && content.ValueKind == JsonValueKind.String)
            {
                lines.AddRange(content.GetString()!.Split('\n'));
            }
            else
            {
                return [];
            }
            return ParseText(string.Join('\n', lines));
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // Drop bullets, numbering and unticked boxes; a ticked box ("☑", "[x]") means it's already got.
    private static string? CleanLine(string raw)
    {
        var line = raw.Trim();
        if (line.Length == 0) return null;
        if (CheckedPattern().IsMatch(line)) return null;
        line = BulletPattern().Replace(line, "").Trim();
        return line.Length == 0 ? null : line;
    }

    [GeneratedRegex(@"^(?:☑|✅|✔|\[[xX]\])")]
    private static partial Regex CheckedPattern();

    [GeneratedRegex(@"^(?:[-*•·▪◦–]|☐|□|\[\s?\]|\d{1,3}[.)])\s*")]
    private static partial Regex BulletPattern();

    [GeneratedRegex(@"(?:\bunder\s+|\bmax\s+|\b<\s*)?[$£€]\s?(?<p>\d{1,4}(?:\.\d{1,2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex PricePattern();
}
