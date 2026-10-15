using Riparr.Core.Releases;

namespace Riparr.Core.Splitting;

/// <summary>Keeps a split title and its episode parts consistent.</summary>
public static class TitleSplit
{
    /// <summary>The file a part is cut to: next to the title's ripped file, <c>…_t01.part2.mkv</c>.</summary>
    public static string PartPath(string titleOutputPath, int number) =>
        Path.Combine(Path.GetDirectoryName(titleOutputPath) ?? "",
            $"{Path.GetFileNameWithoutExtension(titleOutputPath)}.part{number}.mkv");

    /// <summary>The parts for a split, numbered from 1. An episode number already on the title counts up
    /// from there; the season carries over.</summary>
    public static List<TitlePart> CreateParts(ReleaseTitle title, IReadOnlyList<SplitPart> parts) =>
        parts.Select((p, i) => new TitlePart
        {
            Number = i + 1,
            FirstChapter = p.FirstChapter,
            LastChapter = p.LastChapter,
            StartSeconds = p.Start,
            EndSeconds = p.End,
            Type = "Episode",
            Season = title.Season,
            Episode = title.Episode is int e ? e + i : null,
        }).ToList();

    /// <summary>
    /// TheDiscDB stores the whole title as one item, so a split title's own name/type/season/episode
    /// follow its parts: the episode names joined ("Pilot / Metamorphosis"), typed Episode, numbered as
    /// the first one. Left unnamed until every part has a name, so the title still reads as to-do.
    /// </summary>
    public static void SyncTitle(ReleaseTitle title)
    {
        if (!title.IsSplit) return;
        var parts = title.Parts.OrderBy(p => p.Number).ToList();
        title.Type = "Episode";
        title.Season = parts[0].Season;
        title.Episode = parts[0].Episode;
        title.DiscDbName = parts.All(p => !string.IsNullOrWhiteSpace(p.Name))
            ? string.Join(" / ", parts.Select(p => p.Name!.Trim()))
            : null;
    }
}
