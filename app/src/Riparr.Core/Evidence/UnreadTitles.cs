using Riparr.Core.Models;

namespace Riparr.Core.Evidence;

/// <summary>Titles a DVD lists in its own title table that MakeMKV didn't return, and the read errors it hit.</summary>
/// <param name="Missing">Real titles (2+ minutes, not a play-all of the others) MakeMKV left out.</param>
/// <param name="ReadErrors">How many read errors MakeMKV reported while scanning.</param>
public sealed record UnreadReport(IReadOnlyList<DvdTitleEntry> Missing, int ReadErrors)
{
    /// <summary>One plain sentence for the Review screen and the naming grid.</summary>
    public string Message
    {
        get
        {
            var list = string.Join("; ", Missing.Select(t => $"title {t.Title}, {Splitting.EpisodeSplitPlanner.Clock(t.Seconds ?? 0)}"));
            var errors = ReadErrors switch
            {
                0 => "",
                1 => " It also reported a read error.",
                _ => $" It also reported {ReadErrors} read errors.",
            };
            var what = Missing.Count == 1 ? "1 title" : $"{Missing.Count} titles";
            return $"The disc lists {what} that MakeMKV couldn't read ({list}).{errors} " +
                   "The disc may be dirty, scratched or damaged: clean it and scan again (another drive can also help).";
        }
    }
}

/// <summary>
/// Spots a DVD that didn't read completely. MakeMKV quietly drops titles it can't read (a read error, or a
/// declared length it can't confirm: "assuming fake title"), so a damaged disc can look like it holds fewer
/// titles, e.g. 2 titles on a disc whose case says 4 episodes. The disc's own title table (VIDEO_TS.IFO)
/// still lists every title, so comparing the two shows what's missing. Read errors also make a scan slow.
/// </summary>
public static class UnreadTitles
{
    /// <summary>Titles shorter than this (menus, logos, warnings) aren't worth a warning.</summary>
    public const int MinSeconds = 120;

    public static UnreadReport? Check(DiscInfo info, DvdHints? dvd)
    {
        if (dvd is null || dvd.Titles.Count == 0) return null;
        var read = info.Titles
            .Select(t => int.TryParse(t.OriginalTitleId, out var n) ? n : 0)
            .Where(n => n > 0)
            .ToHashSet();
        if (read.Count == 0) return null; // MakeMKV gave no DVD title numbers: nothing to compare against

        var listed = dvd.Titles.Where(t => t.Seconds is >= MinSeconds).ToList();
        var missing = listed.Where(t => !read.Contains(t.Title) && !IsPlayAll(t, listed)).ToList();
        if (missing.Count == 0) return null;

        var readErrors = info.Errors.Count(e => e.StartsWith("2003", StringComparison.Ordinal));
        return new UnreadReport(missing, readErrors);
    }

    // A play-all is as long as a run of consecutive other titles together: its episodes are listed anyway.
    private static bool IsPlayAll(DvdTitleEntry title, List<DvdTitleEntry> listed)
    {
        var others = listed.Where(t => t.Title != title.Title).OrderBy(t => t.Title).ToList();
        for (var start = 0; start < others.Count; start++)
        {
            var sum = 0;
            for (var end = start; end < others.Count; end++)
            {
                sum += others[end].Seconds ?? 0;
                if (end > start && Math.Abs(sum - title.Seconds!.Value) <= Math.Max(5, 0.01 * sum)) return true;
                if (sum > title.Seconds!.Value * 1.02) break;
            }
        }
        return false;
    }
}
