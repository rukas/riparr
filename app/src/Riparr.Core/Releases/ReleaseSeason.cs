using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>Which season a TV release's discs hold, for looking its episodes up on TMDB.</summary>
public static partial class ReleaseSeason
{
    /// <summary>The season already set on most of its titles, else one named in a disc name ("Season 2",
    /// "S02"), else season 1.</summary>
    public static int Guess(Release release) =>
        release.Discs.SelectMany(d => d.Titles).Select(t => t.Season).OfType<int>()
            .GroupBy(s => s).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefault()
        ?? release.Discs.Select(d => SeasonInName().Match(d.DiscName)).Where(m => m.Success)
            .Select(m => (int?)int.Parse(m.Groups[1].Value)).FirstOrDefault()
        ?? 1;

    [GeneratedRegex(@"(?:season\s*|\bs)0*(\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonInName();
}
