using System.Text.RegularExpressions;
using Riparr.Core.Models;

namespace Riparr.Core.Matching;

/// <summary>A disc's resolution as a sortable rank plus a friendly label.</summary>
public sealed record ResolutionRank(int Rank, string Label);

/// <summary>One disc carrying the main feature, with its resolution and whether it also holds extras.</summary>
public sealed record MainFeatureDisc(int DiscIndex, string Label, int Rank, string? MainTitle, bool HasExtras);

/// <summary>A detected cross-disc main-feature duplicate (same feature at different resolutions).</summary>
public sealed record MainFeatureDuplication(IReadOnlyList<MainFeatureDisc> Discs, int MaxRank);

/// <summary>
/// Resolution ranking + cross-disc main-feature duplicate detection. Ports <c>Get-ResolutionRank</c>
/// and <c>Get-MainFeatureDuplication</c> (Rip-Disc.ps1 1330-1388): used to spot a 4K+1080p combo
/// pack and to tag the kept copies so their files don't collide.
/// </summary>
public static partial class ResolutionRanker
{
    /// <summary>
    /// Map a disc's format (falling back to its main feature's video-track resolution) to a numeric
    /// rank + label. First match wins, mirroring the ordered PowerShell switch.
    /// </summary>
    public static ResolutionRank Rank(DiscDbDisc disc)
    {
        var hint = disc.Format ?? "";
        if (!HasDigit().IsMatch(hint))
        {
            // The format string carried no resolution; peek at the main feature's video track.
            var mainTitle = disc.Titles.FirstOrDefault(t => t.HasItem && t.ItemType == "MainMovie");
            if (mainTitle is not null && mainTitle.Tracks.Count > 0)
            {
                var videoTrack = mainTitle.Tracks.FirstOrDefault(
                    t => t.Type == "Video" && !string.IsNullOrEmpty(t.Resolution));
                if (videoTrack is not null) hint = $"{hint} {videoTrack.Resolution}";
            }
        }

        var h = hint.ToLowerInvariant();
        if (FourK().IsMatch(h)) return new ResolutionRank(3, "4K");
        if (TenEighty().IsMatch(h)) return new ResolutionRank(2, "1080p");
        if (SevenTwenty().IsMatch(h)) return new ResolutionRank(1, "720p");
        if (FourEighty().IsMatch(h)) return new ResolutionRank(0, "DVD");

        var label = !string.IsNullOrEmpty(disc.Format) ? disc.Format : "Disc";
        return new ResolutionRank(1, label);
    }

    /// <summary>
    /// Detect when the same main feature appears on more than one disc at *different* resolutions.
    /// Returns <c>null</c> when there's no such duplicate: single disc, no disc list, or every copy
    /// is the same resolution (those are treated as editions and left untouched).
    /// </summary>
    public static MainFeatureDuplication? DetectMainFeatureDuplication(ReleaseResult? releaseData)
    {
        if (releaseData?.Release is null || releaseData.Release.Discs.Count == 0) return null;

        var mainDiscs = new List<MainFeatureDisc>();
        foreach (var disc in releaseData.Release.Discs)
        {
            var mainTitle = disc.Titles.FirstOrDefault(t => t.HasItem && t.ItemType == "MainMovie");
            if (mainTitle is null) continue;

            var res = Rank(disc);
            var mainTitleName = mainTitle.Item is not null ? mainTitle.Item.Title : mainTitle.Description;
            var hasExtras = disc.Titles.Any(t => t.HasItem && t.ItemType != "MainMovie");
            mainDiscs.Add(new MainFeatureDisc(disc.Index, res.Label, res.Rank, mainTitleName, hasExtras));
        }

        if (mainDiscs.Count < 2) return null;

        var distinctRanks = mainDiscs.Select(d => d.Rank).Distinct().Count();
        if (distinctRanks < 2) return null;

        return new MainFeatureDuplication(mainDiscs, mainDiscs.Max(d => d.Rank));
    }

    [GeneratedRegex(@"\d")]
    private static partial Regex HasDigit();

    [GeneratedRegex("2160|4k|uhd|ultra")]
    private static partial Regex FourK();

    [GeneratedRegex("1080|blu-?ray|bd")]
    private static partial Regex TenEighty();

    [GeneratedRegex("720")]
    private static partial Regex SevenTwenty();

    [GeneratedRegex("480|dvd")]
    private static partial Regex FourEighty();
}
