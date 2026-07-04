using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Naming;

namespace Riparr.Core.Matching;

/// <summary>How to handle a main feature duplicated across discs at different resolutions.</summary>
public enum MainFeaturePolicy
{
    /// <summary>Keep the main feature only from the highest-res disc; take extras from the rest.</summary>
    HighestOnly,

    /// <summary>Keep every copy, tagging the main feature with its resolution so files don't collide.</summary>
    Both,
}

/// <summary>The result of mapping a disc's local titles to resolved output filenames.</summary>
public sealed class TitleMappingResult
{
    /// <summary>"DiscDB" when matched to a catalogued disc, "Generic" when falling back.</summary>
    public required string Source { get; init; }
    public required IReadOnlyList<MappedTitle> Titles { get; init; }

    /// <summary>The matched DiscDB disc index, or <c>null</c> when there was no release at all.</summary>
    public int? MatchedDiscIndex { get; init; }

    /// <summary>The library folder for the release (e.g. <c>Movie (Year)</c>), under which the title paths sit.</summary>
    public required string MediaFolder { get; init; }
}

/// <summary>
/// Maps a scanned disc's local titles to resolved Plex filenames. Direct port of
/// <c>Get-DiscTitleMapping</c> + <c>New-MappedTitle</c> (Rip-Disc.ps1 1295-1552): finds the matching
/// DiscDB disc (by content hash, else index), applies the resolution-dedup policy, then runs the
/// <see cref="TitleMatcher"/> in two passes (strict 2s tolerance, then a relaxed 5s pass for
/// orphans). Falls back to generic <c>Title_NN</c> names when there's no DiscDB match.
/// </summary>
public static class TitleMapper
{
    public static TitleMappingResult GetDiscTitleMapping(
        DiscInfo discInfo,
        ReleaseResult? releaseData,
        int discIndex,
        MainFeaturePolicy? mainFeaturePolicy = null,
        int mainFeatureMaxRank = 0,
        NamingOptions? namingOptions = null)
    {
        var naming = namingOptions ?? new NamingOptions();
        var mediaFolder = MediaNamer.GetMediaFolderName(releaseData, discInfo.Name, naming);

        // No release / no discs -> generic naming, no matched disc index.
        if (releaseData?.Release is null || releaseData.Release.Discs.Count == 0)
        {
            return new TitleMappingResult
            {
                Source = "Generic",
                Titles = GenericTitles(discInfo),
                MatchedDiscIndex = null,
                MediaFolder = mediaFolder,
            };
        }

        // Find the matching disc in DiscDB: content hash first (most reliable), else by index.
        DiscDbDisc? discDbDisc = null;
        if (!string.IsNullOrEmpty(discInfo.ContentHash))
        {
            discDbDisc = releaseData.Release.Discs.FirstOrDefault(d => d.ContentHash == discInfo.ContentHash);
        }
        discDbDisc ??= releaseData.Release.Discs.FirstOrDefault(d => d.Index == discIndex);

        if (discDbDisc is null || discDbDisc.Titles.Count == 0)
        {
            return new TitleMappingResult
            {
                Source = "Generic",
                Titles = GenericTitles(discInfo),
                MatchedDiscIndex = discIndex,
                MediaFolder = mediaFolder,
            };
        }

        // Identify main features for edition logic.
        var hasMultipleEditions = discDbDisc.Titles.Count(t => t.HasItem && t.ItemType == "MainMovie") > 1;

        // DiscDB titles that have content, ordered by index.
        IEnumerable<DiscDbTitle> targetDbTitles = discDbDisc.Titles.Where(t => t.HasItem).OrderBy(t => t.Index);

        // Resolution-dedup policy. HighestOnly drops this disc's main feature when a higher-res copy
        // lives elsewhere; Both keeps every copy but tags the main feature with its resolution.
        var resolutionEdition = "";
        if (mainFeaturePolicy is not null)
        {
            var discRes = ResolutionRanker.Rank(discDbDisc);
            if (mainFeaturePolicy == MainFeaturePolicy.HighestOnly && discRes.Rank < mainFeatureMaxRank)
            {
                targetDbTitles = targetDbTitles.Where(t => t.ItemType != "MainMovie");
            }
            else if (mainFeaturePolicy == MainFeaturePolicy.Both)
            {
                resolutionEdition = discRes.Label;
            }
        }

        var targetList = targetDbTitles.ToList();
        var claimed = new HashSet<int>();
        var mappedTitles = new List<MappedTitle>();

        // Pass 1: strict matching (2s duration tolerance).
        var unmatched = new List<DiscDbTitle>();
        foreach (var dbTitle in targetList)
        {
            var match = TitleMatcher.FindMatch(dbTitle, discInfo.Titles, claimed, 2);
            if (match is null)
            {
                unmatched.Add(dbTitle);
                continue;
            }
            claimed.Add(match.Title.Index);
            mappedTitles.Add(NewMappedTitle(releaseData, dbTitle, match, hasMultipleEditions, resolutionEdition, naming));
        }

        // Pass 2: relaxed tolerance (5s) for orphaned DiscDB titles. Catches re-presses where the
        // playlist names, segment maps, and indices all shifted but runtimes survived.
        foreach (var dbTitle in unmatched)
        {
            var match = TitleMatcher.FindMatch(dbTitle, discInfo.Titles, claimed, 5);
            if (match is null) continue;
            claimed.Add(match.Title.Index);
            mappedTitles.Add(NewMappedTitle(releaseData, dbTitle, match, hasMultipleEditions, resolutionEdition, naming));
        }

        return new TitleMappingResult
        {
            Source = "DiscDB",
            Titles = mappedTitles,
            MatchedDiscIndex = discDbDisc.Index,
            MediaFolder = mediaFolder,
        };
    }

    // Build one mapped-title entry: resolve the edition tag then the output filename.
    private static MappedTitle NewMappedTitle(
        ReleaseResult releaseData,
        DiscDbTitle dbTitle,
        TitleMatch match,
        bool hasMultipleEditions,
        string resolutionEdition,
        NamingOptions naming)
    {
        var localTitle = match.Title;
        var edition = "";
        if (hasMultipleEditions && dbTitle.ItemType == "MainMovie")
        {
            // Multi-cut disc: the community convention names each cut "Movie Title (Cut)", so lift
            // the parenthetical into the Plex edition tag — the filename's movie title stays clean
            // ("This Is 40 (2012) {edition-Unrated}.mkv"). A bare-titled cut stays untagged (Plex
            // treats it as the default edition) rather than guessing "Theatrical".
            var cut = EditionExtractor.FromTitleName(
                releaseData.MediaItem?.Title, dbTitle.Item?.Title ?? dbTitle.Description);
            if (cut is not null) edition = FileNameSanitizer.SanitizeEdition(cut);
        }
        if (edition.Length == 0 && !string.IsNullOrEmpty(resolutionEdition) && dbTitle.ItemType == "MainMovie")
        {
            // Keeping both resolutions: tag the main feature so 4K/1080p copies don't collide.
            edition = resolutionEdition;
        }

        var fileName = MediaNamer.GetTitleRelativePath(releaseData, dbTitle, localTitle.Index, edition, naming);

        return new MappedTitle
        {
            Index = localTitle.Index,
            FileName = fileName,
            Size = localTitle.Size,
            Duration = localTitle.Duration,
            SourceFile = localTitle.SourceFile,
            DiscDbTitle = dbTitle,
            MatchTier = match.Tier,
        };
    }

    private static List<MappedTitle> GenericTitles(DiscInfo discInfo) =>
        [.. discInfo.Titles.Select(t => new MappedTitle
        {
            Index = t.Index,
            FileName = $"Title_{t.Index:00}",
            Size = t.Size,
            Duration = t.Duration,
            SourceFile = t.SourceFile,
        })];
}
