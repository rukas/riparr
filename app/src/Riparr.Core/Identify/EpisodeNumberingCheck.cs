using Riparr.Core.Releases;

namespace Riparr.Core.Identify;

/// <summary>
/// The release check's episode findings, worked out without AI: the same season/episode kept twice, episodes
/// missing from a season (against TMDB's episode count when known), and kept titles whose S/E disagrees with
/// the AI's proposal for that title. Field <c>"episodes"</c>; on a disc when it concerns one disc only.
/// </summary>
public static class EpisodeNumberingCheck
{
    public const string Field = "episodes";

    /// <summary>One kept episode: where it is and what it's numbered.</summary>
    private sealed record Entry(int Disc, string Title, int Season, int Episode, AiProposal? Proposal);

    /// <param name="seasonEpisodeCounts">TMDB's episode count per season, for the seasons it knows.</param>
    public static IReadOnlyList<ReleaseCheckFinding> Find(Release release, IReadOnlyDictionary<int, int>? seasonEpisodeCounts = null)
    {
        var entries = Entries(release).ToList();
        var findings = new List<ReleaseCheckFinding>();

        // Duplicates, grouped by which discs hold them so one overlap reads as one finding.
        foreach (var group in entries.GroupBy(e => (e.Season, e.Episode)).Where(g => g.Count() > 1)
                     .GroupBy(g => string.Join(",", g.Select(e => e.Disc).Distinct().Order()))
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var discs = group.First().Select(e => e.Disc).Distinct().Order().ToList();
            var codes = Codes(group.Select(g => g.Key));
            var where = discs.Count == 1
                ? $"Disc {discs[0]} keeps {codes} more than once"
                : $"{string.Join(" and ", discs.Select(d => $"disc {d}"))} both keep {codes}";
            findings.Add(new ReleaseCheckFinding(Field, discs.Count == 1 ? discs[0] : null,
                $"{Capitalize(where)}: each episode should be on one title only.", null, "error"));
        }

        foreach (var season in entries.Select(e => e.Season).Where(s => s > 0).Distinct().Order())
        {
            var have = entries.Where(e => e.Season == season).Select(e => e.Episode).ToHashSet();
            int? count = seasonEpisodeCounts?.TryGetValue(season, out var c) == true && c > 0 ? c : null;
            var last = Math.Max(have.Max(), count ?? 0);
            var missing = Enumerable.Range(1, last).Where(n => !have.Contains(n) && (count is null || n <= count)).ToList();
            if (missing.Count > 0)
            {
                var of = count is int n ? $" of TMDB's {n}" : "";
                findings.Add(new ReleaseCheckFinding(Field, null,
                    $"Season {season} is missing {Ranges(season, missing)}{of}: check the numbering, or a disc left out.", null, "warning"));
            }
            if (count is int total && have.Where(e => e > total).Order().ToList() is { Count: > 0 } beyond)
                findings.Add(new ReleaseCheckFinding(Field, null,
                    $"TMDB lists {total} episodes in season {season}, but {Codes(beyond.Select(e => (season, e)))} is kept.", null, "warning"));
        }

        foreach (var e in entries)
        {
            if (e.Proposal is not { Type: "Episode", Season: int ps, Episode: int pe } p || (ps == e.Season && pe == e.Episode)) continue;
            var name = string.IsNullOrWhiteSpace(p.Name) ? "" : $" (\"{p.Name}\")";
            findings.Add(new ReleaseCheckFinding(Field, e.Disc,
                $"{Capitalize(e.Title)} is {Code(e.Season, e.Episode)}, but the AI proposed {Code(ps, pe)}{name}.", null, "warning"));
        }
        return findings;
    }

    // Kept episodes in disc order; a split title counts as its episode files.
    private static IEnumerable<Entry> Entries(Release release)
    {
        foreach (var disc in release.Discs.OrderBy(d => d.DiscNumber))
            foreach (var title in disc.Titles.Where(t => t.Included))
            {
                if (title.IsSplit)
                {
                    foreach (var part in title.Parts.Where(p => p.Type == "Episode"))
                        if (part is { Season: int s, Episode: int e })
                            yield return new Entry(disc.DiscNumber, $"{Label(title)} part {part.Number}", s, e, part.Proposal);
                }
                else if (title is { Type: "Episode", Season: int s, Episode: int e })
                    yield return new Entry(disc.DiscNumber, Label(title), s, e, title.Proposal);
            }
    }

    private static string Label(ReleaseTitle t) =>
        string.IsNullOrWhiteSpace(t.DiscDbName) ? $"title {t.Index}" : $"title {t.Index} \"{t.DiscDbName}\"";

    private static string Code(int season, int episode) => $"S{season:00}E{episode:00}";

    private static string Codes(IEnumerable<(int Season, int Episode)> codes) =>
        string.Join(", ", codes.OrderBy(c => c.Season).ThenBy(c => c.Episode).Select(c => Code(c.Season, c.Episode)));

    // "E06–E09, E11" from sorted episode numbers.
    private static string Ranges(int season, IReadOnlyList<int> numbers)
    {
        var parts = new List<string>();
        for (var i = 0; i < numbers.Count; i++)
        {
            var start = numbers[i];
            while (i + 1 < numbers.Count && numbers[i + 1] == numbers[i] + 1) i++;
            parts.Add(start == numbers[i] ? Code(season, start) : $"{Code(season, start)}–{Code(season, numbers[i])}");
        }
        return string.Join(", ", parts);
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
