using Riparr.Core.Models;
using Riparr.Core.Util;

namespace Riparr.Core.Matching;

/// <summary>How well a scanned disc's titles line up with one catalogued disc.</summary>
/// <param name="Matched">Local titles with an exact counterpart (same playlist, segments and length).</param>
/// <param name="Total">Local titles compared.</param>
/// <param name="LongestMatched">Whether the disc's longest title (usually the feature) is one of them.</param>
public sealed record DiscLayoutScore(DiscDbDisc Disc, int Matched, int Total, bool LongestMatched)
{
    /// <summary>
    /// Enough to treat the scanned disc as this catalogued one: the feature lines up and nearly every
    /// title does (all of them on a disc with two titles or fewer, where a coincidence is cheaper).
    /// </summary>
    public bool IsStrong => LongestMatched && Total > 0
                            && (Matched == Total || (Total >= 3 && Matched * 5 >= Total * 4));

    public string Describe() => $"{Matched} of {Total} title{(Total == 1 ? "" : "s")} match";
}

/// <summary>
/// Recognizes a disc by its title layout when its content hash doesn't match the catalogue - a different
/// pressing of the same disc (the hash is over the stream files' exact sizes) or a catalogue entry made
/// from another copy. A title matches when the catalogue has one from the same playlist (Blu-ray) or DVD
/// title number, with the same segment map and a length within a couple of seconds.
/// </summary>
public static class DiscLayoutMatcher
{
    private const int DurationToleranceSeconds = 2;

    public static DiscLayoutScore Score(IReadOnlyList<LocalTitle> local, DiscDbDisc disc)
    {
        var longest = local.MaxBy(t => t.DurationSeconds ?? 0);
        var matched = 0;
        var longestMatched = false;
        foreach (var lt in local)
        {
            if (!disc.Titles.Any(dt => Same(lt, dt))) continue;
            matched++;
            if (ReferenceEquals(lt, longest)) longestMatched = true;
        }
        return new DiscLayoutScore(disc, matched, local.Count, longestMatched);
    }

    /// <summary>The catalogued disc that best fits, when the fit is strong; null otherwise.</summary>
    public static DiscLayoutScore? BestStrongMatch(IReadOnlyList<LocalTitle> local, IEnumerable<DiscDbDisc> discs) =>
        discs.Where(d => d.Titles.Count > 0)
            .Select(d => Score(local, d))
            .Where(s => s.IsStrong)
            .OrderByDescending(s => (double)s.Matched / s.Total)
            .ThenBy(s => Math.Abs(s.Disc.Titles.Count - s.Total))
            .FirstOrDefault();

    private static bool Same(LocalTitle lt, DiscDbTitle dt)
    {
        if (!SameSource(lt, dt)) return false;
        if (!string.IsNullOrEmpty(lt.SegmentMap) && !string.IsNullOrEmpty(dt.SegmentMap)
            && !string.Equals(lt.SegmentMap.Trim(), dt.SegmentMap.Trim(), StringComparison.Ordinal))
            return false;
        return lt.DurationSeconds is int local && DurationParser.ToSeconds(dt.Duration) is int catalogued
               && Math.Abs(local - catalogued) <= DurationToleranceSeconds;
    }

    // Blu-ray: the playlist/clip file. DVD: TheDiscDB's sourceFile is the DVD title number, which MakeMKV
    // reports as the original title id.
    private static bool SameSource(LocalTitle lt, DiscDbTitle dt)
    {
        var db = dt.SourceFile?.Trim();
        if (string.IsNullOrEmpty(db)) return false;
        if (!string.IsNullOrEmpty(lt.SourceFile))
            return string.Equals(Leaf(lt.SourceFile.Trim()), Leaf(db), StringComparison.OrdinalIgnoreCase);
        return int.TryParse(db, out var dbNo) && int.TryParse(lt.OriginalTitleId, out var no) && no == dbNo;
    }

    private static string Leaf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
}
