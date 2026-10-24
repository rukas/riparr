using System.Globalization;
using System.Text.RegularExpressions;

namespace Riparr.Core.Library;

/// <summary>
/// A free-text title taken apart: the title itself, plus the disc formats, seasons and year written around it.
/// Reads both shop listings ("Dune: Part Two (4K Ultra HD + Blu-ray + Digital) NEW SEALED", from UPCitemdb) and
/// the lines of a pasted wish list ("Breaking Bad S3", "Dune 4K", "The Wire all seasons"). The title is what's
/// left once those are cut away; it's meant for a TMDB name search, so edition words ("Special Edition",
/// "Widescreen") go too.
/// </summary>
public sealed partial record TitleHints(
    string Title,
    int? Year,
    IReadOnlyList<int> Seasons,
    bool AllSeasons,
    IReadOnlyList<string> DiscFormats)
{
    /// <summary>The best disc format named (<see cref="MediaFormats"/> scale); 0 when none.</summary>
    public int BestRank => DiscFormats.Select(MediaFormats.RankOfDisc).DefaultIfEmpty(MediaFormats.Unknown).Max();

    /// <summary>A release title in TheDiscDB's style built from the hints ("4K UHD + Blu-ray", "Season 3 Blu-ray",
    /// "The Complete Series"); null when the text named no format.</summary>
    public string? ReleaseTitle
    {
        get
        {
            if (AllSeasons) return "The Complete Series";
            if (DiscFormats.Count == 0) return null;
            var formats = string.Join(" + ", DiscFormats);
            return Seasons.Count == 1 ? $"Season {Seasons[0]} {formats}" : formats;
        }
    }

    // Disc formats in TheDiscDB's order (best first), as its release titles write them.
    private const string Uhd = "4K UHD";
    private const string BluRay = "Blu-ray";
    private const string Dvd = "DVD";

    private static readonly Dictionary<string, int> Ordinals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["first"] = 1, ["two"] = 2, ["second"] = 2, ["three"] = 3, ["third"] = 3,
        ["four"] = 4, ["fourth"] = 4, ["five"] = 5, ["fifth"] = 5, ["six"] = 6, ["sixth"] = 6,
        ["seven"] = 7, ["seventh"] = 7, ["eight"] = 8, ["eighth"] = 8, ["nine"] = 9, ["ninth"] = 9,
        ["ten"] = 10, ["tenth"] = 10, ["eleven"] = 11, ["eleventh"] = 11, ["twelve"] = 12, ["twelfth"] = 12,
    };

    public static TitleHints Parse(string? input)
    {
        var text = Spaces().Replace((input ?? "").Replace('–', '-').Replace('—', '-'), " ").Trim();
        // "NEW" only at either end: "The New World" keeps its word.
        text = LeadingNewPattern().Replace(text, "");
        text = TrailingNewPattern().Replace(text, "");
        var formats = new SortedSet<int>();
        var seasons = new SortedSet<int>();
        var all = false;
        int? year = null;
        // Every cut leaves a marker, so the title can be taken as the text before the first one.
        const string Mark = "\u0001";

        text = UhdPattern().Replace(text, _ => { formats.Add(MediaFormats.Uhd); return Mark; });
        text = BluRayPattern().Replace(text, _ => { formats.Add(MediaFormats.Hd); return Mark; });
        text = DvdPattern().Replace(text, _ => { formats.Add(MediaFormats.Sd); return Mark; });
        text = AllSeasonsPattern().Replace(text, _ => { all = true; return Mark; });
        text = SeasonRangePattern().Replace(text, m =>
        {
            AddRange(seasons, Number(m.Groups["from"].Value), m.Groups["to"].Success ? Number(m.Groups["to"].Value) : null);
            return Mark;
        });
        text = OrdinalSeasonPattern().Replace(text, m =>
        {
            AddRange(seasons, Number(m.Groups["n"].Value), null);
            return Mark;
        });
        text = ShortSeasonPattern().Replace(text, m =>
        {
            AddRange(seasons, Number(m.Groups["from"].Value), m.Groups["to"].Success ? Number(m.Groups["to"].Value) : null);
            return Mark;
        });
        text = YearInBracketsPattern().Replace(text, m =>
        {
            if (Plausible(m.Groups["y"].Value) is int y) { year ??= y; return Mark; }
            return m.Value;
        });
        // Whatever else is in brackets is listing detail ("(Widescreen Edition)", "[Region 1]").
        text = BracketsPattern().Replace(text, Mark);
        text = NoisePattern().Replace(text, Mark);

        var cut = text.IndexOf(Mark, StringComparison.Ordinal);
        var title = Tidy(cut >= 0 ? text[..cut] : text);
        // "4K Dune": nothing before the first cut, so the title is what's left anywhere.
        if (title.Length == 0) title = Tidy(text.Replace(Mark, " "));

        // A bare trailing year ("Heat 1995"); a number that's part of the title ("Blade Runner 2049") is kept.
        var trailing = TrailingYearPattern().Match(title);
        if (year is null && trailing.Success && trailing.Index > 0 && Plausible(trailing.Groups["y"].Value) is int ty)
        {
            year = ty;
            title = Tidy(title[..trailing.Index]);
        }

        return new TitleHints(
            title,
            year,
            all ? [] : seasons.ToList(),
            all,
            formats.Reverse().Select(rank => rank switch
            {
                MediaFormats.Uhd => Uhd,
                MediaFormats.Hd => BluRay,
                _ => Dvd,
            }).ToList());
    }

    private static void AddRange(SortedSet<int> seasons, int? from, int? to)
    {
        if (from is not int a || a <= 0) return;
        var b = to is int t && t >= a && t - a < 40 ? t : a;
        for (var n = a; n <= b; n++) seasons.Add(n);
    }

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
        : Ordinals.TryGetValue(text, out var o) ? o
        : null;

    private static int? Plausible(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y >= 1900 && y <= DateTime.UtcNow.Year + 2
            ? y
            : null;

    // Trim separators and stray punctuation left at either end by the cuts: "Breaking Bad: " → "Breaking Bad".
    private static string Tidy(string text)
    {
        var s = Spaces().Replace(text, " ").Trim();
        string previous;
        do
        {
            previous = s;
            s = s.Trim().Trim('-', '+', '/', ',', ':', ';', '&', '|', '.', '*', '~', ' ');
            s = TrailingConnectorPattern().Replace(s, "");
            s = LeadingConnectorPattern().Replace(s, "");
        } while (s != previous);
        return s;
    }

    [GeneratedRegex(@"^(?:brand\s+)?new\b[\s!:-]*", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingNewPattern();

    [GeneratedRegex(@"[\s!:-]*\b(?:brand\s+)?new(?:\s+(?:factory\s+)?sealed)?[\s!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingNewPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // "4K Ultra HD Blu-ray", "UHD Blu-ray" and "4K Blu-ray" are one 4K disc, so they're read before plain Blu-ray.
    [GeneratedRegex(@"\b(?:4k|uhd|ultra[\s-]?hd|2160p)(?:\s*(?:ultra[\s-]?hd|uhd))?(?:\s*blu[\s-]?ray)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex UhdPattern();

    [GeneratedRegex(@"\bblu[\s-]?ray(?:\s*disc)?\b|\bbd\b", RegexOptions.IgnoreCase)]
    private static partial Regex BluRayPattern();

    [GeneratedRegex(@"\bdvd\b", RegexOptions.IgnoreCase)]
    private static partial Regex DvdPattern();

    [GeneratedRegex(@"\b(?:all\s+seasons|every\s+season|(?:the\s+)?(?:complete|whole|entire)\s+series)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AllSeasonsPattern();

    // "Season 3", "Seasons 1-3", "Seasons 1 & 2", "Season One", "Season 2 to 4".
    [GeneratedRegex(@"\bseasons?\s+(?<from>\d{1,2}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)(?:\s*(?:-|to|&|and|thru|through)\s*(?<to>\d{1,2}))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonRangePattern();

    // "The Complete Third Season", "Third Season".
    [GeneratedRegex(@"\b(?:the\s+)?(?:complete\s+)?(?<n>first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|eleventh|twelfth)\s+season\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrdinalSeasonPattern();

    // "S3", "S03", "S2-S4", "S2-4".
    [GeneratedRegex(@"\bS(?<from>\d{1,2})(?:\s*-\s*S?(?<to>\d{1,2}))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShortSeasonPattern();

    [GeneratedRegex(@"[\(\[]\s*(?<y>(?:19|20)\d\d)\s*[\)\]]")]
    private static partial Regex YearInBracketsPattern();

    [GeneratedRegex(@"\s(?<y>(?:19|20)\d\d)$")]
    private static partial Regex TrailingYearPattern();

    [GeneratedRegex(@"[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex BracketsPattern();

    // Shop-listing words that are never part of a title.
    [GeneratedRegex(@"\b(?:factory\s+sealed|sealed|widescreen|full\s*screen|digital(?:\s+(?:copy|code|hd))?|ultraviolet|region\s+(?:free|[0-9a-c])|steelbook|slipcover|(?:\d+\s*-?\s*)?discs?(?:\s+set)?|(?:special|collector'?s|limited|deluxe|anniversary|ultimate|definitive|extended|theatrical|unrated|director'?s)\s+(?:edition|cut)|\d+(?:st|nd|rd|th)\s+anniversary(?:\s+edition)?|edition|box\s*set|combo(?:\s+pack)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoisePattern();

    [GeneratedRegex(@"\s+(?:with|w/|plus|and|includes?|incl\.?|\+|&)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingConnectorPattern();

    [GeneratedRegex(@"^(?:with|w/|plus|includes?)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingConnectorPattern();
}
