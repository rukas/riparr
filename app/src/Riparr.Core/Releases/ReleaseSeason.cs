using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>A TV release's season and where it was read from ("the release title"), for showing.</summary>
public sealed record SeasonGuess(int Season, string From);

/// <summary>Which season a TV release's discs hold, for looking its episodes up on TMDB.</summary>
public static partial class ReleaseSeason
{
    /// <summary>
    /// The season the release itself names, most trusted first: the season set on most of its titles, then
    /// the release slug ("2017-season-7-dvd"), the release title ("Season 7: Advanced Challenge"), the disc
    /// names, and the discs' own labels ("POKEMON_S7_D1"). Null when none says, rather than a guess: a
    /// wrong season's episode list misleads more than none.
    /// </summary>
    public static SeasonGuess? Find(Release release)
    {
        var fromTitles = release.Discs.SelectMany(d => d.Titles).Select(t => t.Season).OfType<int>()
            .GroupBy(s => s).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault();
        if (fromTitles is int s) return new SeasonGuess(s, "the titles");

        return In(release.ReleaseSlug, "the release slug")
            ?? In(release.ReleaseTitle, "the release title")
            ?? release.Discs.Select(d => In(d.DiscName, "the disc name")).FirstOrDefault(g => g is not null)
            ?? release.Discs.Select(d => In(d.DiscInfo.Name, "the disc label")).FirstOrDefault(g => g is not null);
    }

    /// <summary>The season a piece of text names ("Season 2", "season-7", "S07", "POKEMON_S7_D1"), if any.</summary>
    public static int? InText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = SeasonInText().Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) && n > 0 ? n : null;
    }

    private static SeasonGuess? In(string? text, string from) => InText(text) is int n ? new SeasonGuess(n, from) : null;

    // "Season"/"Series" may be followed by a space, dot, dash or underscore; a bare "S" must touch its
    // number ("S7", "S07E01"), so "Pokémon's 2" isn't season 2. No letter or digit may come right before
    // it ("_S7_" counts, "Pokemons2" doesn't), and the number can't run on ("2017" isn't season 20).
    [GeneratedRegex(@"(?<![a-z0-9])(?:(?:season|series)[\s._-]*|s)0*(\d{1,2})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonInText();
}
