using System.Runtime.CompilerServices;
using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Naming;
using Riparr.Core.Parsing;
using Riparr.Core.Util;

namespace Riparr.Core.Releases;

/// <summary>
/// Multi-aspect DVDs on a release Riparr is building itself (not matched to TheDiscDB): telling the
/// widescreen and fullscreen versions of the movie apart for library names, and spotting the release so
/// /contributions can offer TheDiscDB's convention for it. The catalogue names such a release
/// "Multi-Aspect DVD" (slug <c>{year}-multi-aspect-dvd</c>) and each side of a flipper as its own disc,
/// "Side A Widescreen" / "Side B Fullscreen", with the main feature bare-titled on both.
/// </summary>
public static class MultiAspect
{
    public const string ReleaseTitle = "Multi-Aspect DVD";
    public const string ReleaseSlugFormat = "multi-aspect-dvd";

    // A feature-length title, and how far apart two copies of the same feature may run.
    private const int MinFeatureSeconds = 40 * 60;
    private const int SameFeatureSlackSeconds = 3 * 60;

    // Discs persisted before the scan kept aspect ratios: parse it out of the cached MakeMKV log once.
    private static readonly ConditionalWeakTable<string, DiscInfo> Reparsed = new();

    /// <summary>A title's aspect: the scanned video track's ratio, else what its name or its disc's
    /// name says ("Side B Fullscreen"). Null when nothing tells.</summary>
    public static string? Of(ReleaseDisc disc, ReleaseTitle title) =>
        AspectVariant.FromRatio(VideoAspectRatio(disc, title.Index))
        ?? AspectVariant.FromName(title.DiscDbName)
        ?? AspectVariant.FromName(disc.DiscName);

    /// <summary>
    /// The aspect edition tag for each main feature being promoted whose movie the release has in both
    /// aspects at the same format, so the two versions get distinct library filenames.
    /// <paramref name="movieOf"/> keeps a box set's movies apart.
    /// </summary>
    public static Dictionary<ReleaseTitle, string> EditionTags(Release release, Func<ReleaseTitle, object?>? movieOf = null)
    {
        var tags = new Dictionary<ReleaseTitle, string>();
        var features = release.Discs.SelectMany(d => d.Titles
            .Where(t => t.Included && t.PromoteToLibrary && t.Type == "MainMovie")
            .Select(t => (Title: t, Format: ContributionPlanBuilder.FormatCode(d.Format), Movie: movieOf?.Invoke(t), Aspect: Of(d, t))));
        foreach (var group in features.GroupBy(f => (f.Format, f.Movie)))
        {
            if (group.Select(f => f.Aspect).OfType<string>().Distinct().Count() < 2) continue;
            foreach (var f in group)
            {
                if (f.Aspect is { } aspect) tags[f.Title] = aspect;
            }
        }
        return tags;
    }

    /// <summary>Whether the release's DVD carries the movie in both aspects: two sides (or discs) of
    /// a flipper, or both versions on one disc.</summary>
    public static bool IsMultiAspectDvd(Release release) =>
        Features(release).Select(f => f.Aspect).Distinct().Count() > 1;

    /// <summary>
    /// TheDiscDB's names for the two sides of a multi-aspect flipper, "Side A Widescreen" /
    /// "Side B Fullscreen", lettered in disc order. Null unless exactly two DVD discs each carry the
    /// feature in one aspect, and the aspects differ.
    /// </summary>
    public static Dictionary<ReleaseDisc, string>? SideNames(Release release)
    {
        var sides = Features(release)
            .GroupBy(f => f.Disc)
            .Select(g => (Disc: g.Key, Aspects: g.Select(f => f.Aspect).Distinct().ToList()))
            .OrderBy(s => s.Disc.DiscNumber)
            .ToList();
        if (sides.Count != 2 || sides.Any(s => s.Aspects.Count != 1) || sides[0].Aspects[0] == sides[1].Aspects[0])
            return null;
        return new Dictionary<ReleaseDisc, string>
        {
            [sides[0].Disc] = $"Side A {sides[0].Aspects[0]}",
            [sides[1].Disc] = $"Side B {sides[1].Aspects[0]}",
        };
    }

    // The DVD copies of the main feature whose aspect is known: the titles typed Main Movie (or, on a
    // disc nobody has typed yet, the feature-length ones), kept to those running within a few minutes
    // of the longest so a long documentary on a bonus side doesn't count as a version of the movie.
    private static List<(ReleaseDisc Disc, string Aspect)> Features(Release release)
    {
        var candidates = new List<(ReleaseDisc Disc, ReleaseTitle Title, int Seconds)>();
        foreach (var disc in release.Discs.Where(d => ContributionPlanBuilder.FormatCode(d.Format) == "dvd"))
        {
            var typed = disc.Titles.Where(t => t.Type == "MainMovie").ToList();
            var titles = typed.Count > 0
                ? typed
                : disc.Titles.Where(t => DurationParser.ToSeconds(t.Duration) >= MinFeatureSeconds);
            candidates.AddRange(titles.Select(t => (disc, t, DurationParser.ToSeconds(t.Duration) ?? 0)));
        }
        if (candidates.Count == 0) return [];

        var longest = candidates.Max(c => c.Seconds);
        return [.. candidates
            .Where(c => longest - c.Seconds <= SameFeatureSlackSeconds)
            .Select(c => (c.Disc, Aspect: Of(c.Disc, c.Title)))
            .Where(c => c.Aspect is not null)
            .Select(c => (c.Disc, c.Aspect!))];
    }

    private static string? VideoAspectRatio(ReleaseDisc disc, int titleIndex)
    {
        var info = disc.DiscInfo;
        if (!HasAspectRatios(info) && !string.IsNullOrEmpty(disc.RawLog))
            info = Reparsed.GetValue(disc.RawLog, MakeMkvRobotParser.Parse);
        return info.Titles.FirstOrDefault(t => t.Index == titleIndex)?
            .Tracks.FirstOrDefault(t => t.Type == TrackType.Video)?.AspectRatio;
    }

    private static bool HasAspectRatios(DiscInfo info) =>
        info.Titles.Any(t => t.Tracks.Any(tr => !string.IsNullOrEmpty(tr.AspectRatio)));
}
