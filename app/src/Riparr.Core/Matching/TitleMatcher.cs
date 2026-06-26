using Riparr.Core.Models;
using Riparr.Core.Util;

namespace Riparr.Core.Matching;

/// <summary>The local title a DiscDB title matched to, plus the tier that produced the match.</summary>
public sealed record TitleMatch(LocalTitle Title, string Tier);

/// <summary>
/// Matches a DiscDB-catalogued title to one of the disc's local (MakeMKV) titles. Direct port of
/// <c>Find-LocalTitleMatch</c> (Rip-Disc.ps1 1230-1293): a four-tier waterfall —
/// SourceFile → SegmentMap → Duration (closest within tolerance) → Index (with a source-file sanity
/// check). <paramref name="claimed"/> holds local indices already assigned so a title isn't matched
/// twice. Returns <c>null</c> when nothing matches.
/// </summary>
public static class TitleMatcher
{
    public static TitleMatch? FindMatch(
        DiscDbTitle dbTitle,
        IEnumerable<LocalTitle> localTitles,
        ISet<int> claimed,
        int durationToleranceSec)
    {
        var available = localTitles.Where(t => !claimed.Contains(t.Index)).ToList();

        // Tier 1: SourceFile (full path or leaf name).
        if (!string.IsNullOrEmpty(dbTitle.SourceFile))
        {
            var dbSrc = dbTitle.SourceFile.Trim();
            var dbSrcLeaf = LeafName(dbSrc);
            var hit = available.FirstOrDefault(t =>
            {
                if (string.IsNullOrEmpty(t.SourceFile)) return false;
                var tSrc = t.SourceFile.Trim();
                var tSrcLeaf = LeafName(tSrc);
                return tSrc == dbSrc || tSrcLeaf == dbSrcLeaf;
            });
            if (hit is not null) return new TitleMatch(hit, "SourceFile");
        }

        // Tier 2: SegmentMap (exact). Robust against re-presses that renumber playlists.
        if (!string.IsNullOrEmpty(dbTitle.SegmentMap))
        {
            var dbSeg = dbTitle.SegmentMap.Trim();
            var hit = available.FirstOrDefault(t =>
                !string.IsNullOrEmpty(t.SegmentMap) && t.SegmentMap.Trim() == dbSeg);
            if (hit is not null) return new TitleMatch(hit, "SegmentMap");
        }

        // Tier 3: Duration within tolerance. Pick the closest match.
        var dbDur = DurationParser.ToSeconds(dbTitle.Duration);
        if (dbDur is not null)
        {
            LocalTitle? best = null;
            var bestDelta = int.MaxValue;
            foreach (var lt in available)
            {
                var ltDur = DurationParser.ToSeconds(lt.Duration);
                if (ltDur is null) continue;
                var delta = Math.Abs(ltDur.Value - dbDur.Value);
                if (delta <= durationToleranceSec && delta < bestDelta)
                {
                    best = lt;
                    bestDelta = delta;
                }
            }
            if (best is not null) return new TitleMatch(best, $"Duration (delta {bestDelta}s)");
        }

        // Tier 4: Index, but reject if DB and local both have a SourceFile and they disagree.
        var candidate = available.FirstOrDefault(t => t.Index == dbTitle.Index);
        if (candidate is not null)
        {
            if (!string.IsNullOrEmpty(dbTitle.SourceFile) && !string.IsNullOrEmpty(candidate.SourceFile))
            {
                var dbSrc = dbTitle.SourceFile.Trim();
                var dbSrcLeaf = LeafName(dbSrc);
                var localSrc = candidate.SourceFile.Trim();
                var localSrcLeaf = LeafName(localSrc);
                if (dbSrc != localSrc && dbSrcLeaf != localSrcLeaf) return null;
            }
            return new TitleMatch(candidate, "Index");
        }

        return null;
    }

    // Equivalent to PowerShell's Split-Path -Leaf: last segment after a '/' or '\' separator
    // (handles both regardless of host OS, unlike Path.GetFileName on Linux).
    private static string LeafName(string path)
    {
        var idx = path.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? path[(idx + 1)..] : path;
    }
}
