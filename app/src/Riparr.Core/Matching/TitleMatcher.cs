using Riparr.Core.Models;
using Riparr.Core.Util;

namespace Riparr.Core.Matching;

/// <summary>Which tier of the matching waterfall produced a title match.</summary>
public enum MatchTier
{
    SourceFile,
    SegmentMap,
    Duration,
    Index,
}

/// <summary>The local title a DiscDB title matched to, plus the tier that produced the match and
/// (for <see cref="MatchTier.Duration"/>) how many seconds apart the durations were.</summary>
public sealed record TitleMatch(LocalTitle Title, MatchTier Tier, int? DeltaSeconds = null)
{
    /// <summary>Human-readable tier label for display/logging, e.g. "SourceFile" or "Duration (delta 1s)".</summary>
    public string Description => Tier == MatchTier.Duration && DeltaSeconds is int d
        ? $"Duration (delta {d}s)"
        : Tier.ToString();
}

/// <summary>
/// Matches a DiscDB-catalogued title to one of the disc's local (MakeMKV) titles via a four-tier
/// waterfall —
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
            if (hit is not null) return new TitleMatch(hit, MatchTier.SourceFile);

            // DVD: TheDiscDB's sourceFile is the DVD title number ("02"), which MakeMKV reports as the
            // original title id (TINFO 24) — DVD titles have no playlist file of their own.
            if (int.TryParse(dbSrc, out var dbTitleNo))
            {
                hit = available.FirstOrDefault(t =>
                    string.IsNullOrEmpty(t.SourceFile)
                    && int.TryParse(t.OriginalTitleId, out var no) && no == dbTitleNo);
                if (hit is not null) return new TitleMatch(hit, MatchTier.SourceFile);
            }
        }

        // Tier 2: SegmentMap (exact). Robust against re-presses that renumber playlists. Only when the map
        // picks out exactly one title: DVD maps are cell numbers within each title ("1" on nearly every
        // extra), and Blu-ray duplicates share a map, so an ambiguous map must fall through to duration.
        if (!string.IsNullOrEmpty(dbTitle.SegmentMap))
        {
            var dbSeg = dbTitle.SegmentMap.Trim();
            var hits = available.Where(t =>
                !string.IsNullOrEmpty(t.SegmentMap) && t.SegmentMap.Trim() == dbSeg).Take(2).ToList();
            if (hits.Count == 1) return new TitleMatch(hits[0], MatchTier.SegmentMap);
        }

        // Tier 3: Duration within tolerance. Pick the closest match.
        var dbDur = DurationParser.ToSeconds(dbTitle.Duration);
        if (dbDur is not null)
        {
            LocalTitle? best = null;
            var bestDelta = int.MaxValue;
            foreach (var lt in available)
            {
                if (lt.DurationSeconds is not int ltDur) continue;
                var delta = Math.Abs(ltDur - dbDur.Value);
                if (delta <= durationToleranceSec && delta < bestDelta)
                {
                    best = lt;
                    bestDelta = delta;
                }
            }
            if (best is not null) return new TitleMatch(best, MatchTier.Duration, bestDelta);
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
            return new TitleMatch(candidate, MatchTier.Index);
        }

        return null;
    }

    // Last path segment after a '/' or '\' separator
    // (handles both regardless of host OS, unlike Path.GetFileName on Linux).
    private static string LeafName(string path)
    {
        var idx = path.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? path[(idx + 1)..] : path;
    }
}
