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
    /// A name for every chapter of a split title, chapter 1 first, so the next person ripping the disc
    /// can see where each episode starts: the chapter an episode starts at carries its name
    /// ("S01E05 Pikachu's Goodbye"), the chapters after it "(continued)". TheDiscDB has no split field;
    /// its maintainer suggested chapter names for this (TheDiscDb/data#112), and every chapter is named
    /// because the site loses the place of unnamed gaps (TheDiscDb/web#102).
    /// <para>
    /// The parts' chapter numbers count the cleaned chapter list the split was planned on, which drops
    /// zero-length end marks and near-duplicates the disc still counts, so chapters are placed by time
    /// when the title's own chapter starts are known. Null when the title isn't split or its chapters
    /// can't be lined up with the disc's.
    /// </para>
    /// </summary>
    public static IReadOnlyList<string>? ChapterNames(ReleaseTitle title)
    {
        if (!title.IsSplit || title.Chapters <= 0) return null;
        var parts = title.Parts.OrderBy(p => p.Number).ToList();

        int[] owner; // the part (index into parts) each disc chapter belongs to
        if (title.ChapterStarts is { } starts && starts.Count == title.Chapters)
        {
            owner = starts.Select(s =>
            {
                var i = parts.FindLastIndex(p => s >= p.StartSeconds - 0.5);
                return i < 0 ? 0 : i;
            }).ToArray();
        }
        else if (parts[0].FirstChapter == 1 && parts[^1].LastChapter == title.Chapters
            && parts.Zip(parts.Skip(1)).All(x => x.Second.FirstChapter == x.First.LastChapter + 1))
        {
            owner = Enumerable.Range(1, title.Chapters)
                .Select(c => parts.FindIndex(p => c >= p.FirstChapter && c <= p.LastChapter)).ToArray();
        }
        else return null;

        // Every episode has to start somewhere, or the names would say a split the disc doesn't have.
        if (owner.Distinct().Count() != parts.Count) return null;

        return owner.Select((o, i) => i == 0 || owner[i - 1] != o
            ? Label(parts[o])
            : $"{Label(parts[o])} (continued)").ToList();
    }

    private static string Label(TitlePart part)
    {
        var number = (part.Season, part.Episode) switch
        {
            (int s, int e) => $"S{s:00}E{e:00}",
            (null, int e) => $"Episode {e}",
            _ => null,
        };
        var name = string.IsNullOrWhiteSpace(part.Name) ? null : part.Name.Trim();
        return (number, name) switch
        {
            (not null, not null) => $"{number} {name}",
            (not null, null) => number,
            (null, not null) => name,
            _ => $"Episode {part.Number}",
        };
    }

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
