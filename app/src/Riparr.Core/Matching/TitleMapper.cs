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

    /// <summary>The library folder for the release (e.g. <c>Movie (Year)</c>), under which the title paths sit.
    /// For a box set this is only a display/grouping key — each title path already starts with its own
    /// per-movie folder, and the rip lands directly under the library root.</summary>
    public required string MediaFolder { get; init; }

    /// <summary>Box set: title paths carry their own <c>Movie (Year)/</c> folder prefix.</summary>
    public bool IsBoxset { get; init; }

    /// <summary>Non-fatal mapping problems to surface in the Review UI (e.g. a box-set title that
    /// couldn't be attributed to one of the set's movies).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Maps a scanned disc's local titles to resolved Plex filenames: finds the matching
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

        // Find the matching disc in DiscDB: content hash first (most reliable), then by its title layout
        // (another pressing of the disc hashes differently), else by index.
        DiscDbDisc? discDbDisc = null;
        var layoutNote = (string?)null;
        if (!string.IsNullOrEmpty(discInfo.ContentHash))
        {
            discDbDisc = releaseData.Release.Discs.FirstOrDefault(d => d.ContentHash == discInfo.ContentHash);
        }
        if (discDbDisc is null && DiscLayoutMatcher.BestStrongMatch(discInfo.Titles, releaseData.Release.Discs) is { } layout)
        {
            discDbDisc = layout.Disc;
            layoutNote = $"Matched to TheDiscDB's disc {layout.Disc.Index}{(layout.Disc.Format is { } f ? $" ({f})" : "")} by its " +
                         $"titles ({layout.Describe()}): its disc fingerprint differs, probably a different pressing.";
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

        // Box set: attribute each title to one of the set's movies so it can land in that movie's
        // own library folder. Unattributable titles fall back to the boxset-level folder.
        var isBoxset = releaseData.IsBoxset;
        var warnings = new List<string>();
        if (layoutNote is not null) warnings.Add(layoutNote);
        var attribution = new Dictionary<DiscDbTitle, DiscDbMediaItem?>();
        if (isBoxset)
        {
            foreach (var t in discDbDisc.Titles.Where(t => t.HasItem))
                attribution[t] = AttributeMediaItem(t, releaseData.MediaItems);

            // An extra that names no movie belongs to the disc's sole feature (a per-movie bonus
            // disc); on a shared disc with several features it stays at the boxset level.
            var discMovies = attribution
                .Where(kv => kv.Key.ItemType == "MainMovie" && kv.Value is not null)
                .Select(kv => kv.Value!).Distinct().ToList();
            foreach (var t in attribution.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            {
                if (t.ItemType == "MainMovie")
                {
                    warnings.Add(
                        $"Box set: couldn't tell which movie \"{t.Item?.Title ?? t.Description}\" belongs to — " +
                        "it will be placed in the box set folder instead of a movie folder.");
                }
                else if (discMovies.Count == 1)
                {
                    attribution[t] = discMovies[0];
                }
            }
        }

        // Identify main features for edition logic. In a box set, editions are per movie: two cuts of
        // the *same* movie on one disc get edition tags; two different movies don't.
        bool HasMultipleEditions(DiscDbTitle title) => isBoxset
            ? discDbDisc.Titles.Count(t =>
                t.HasItem && t.ItemType == "MainMovie" && attribution.GetValueOrDefault(t) == attribution.GetValueOrDefault(title)) > 1
            : discDbDisc.Titles.Count(t => t.HasItem && t.ItemType == "MainMovie") > 1;

        // Multi-aspect DVD (a widescreen side and a fullscreen side, catalogued as two discs, or both
        // versions on one disc): when the release has this movie's main feature in both aspects at this
        // disc's resolution, the aspect becomes the edition tag. Otherwise two bare-titled sides would
        // rip to the same filename. Compared within one resolution so a Blu-ray in a BD + flipper-DVD
        // combo isn't tagged.
        var discRank = ResolutionRanker.Rank(discDbDisc).Rank;
        string? AspectEdition(DiscDbTitle title)
        {
            if (title.ItemType != "MainMovie") return null;
            var movie = isBoxset ? AttributeMediaItem(title, releaseData.MediaItems) : null;
            var aspects = releaseData.Release.Discs
                .Where(d => ResolutionRanker.Rank(d).Rank == discRank)
                .SelectMany(d => d.Titles
                    .Where(t => t.HasItem && t.ItemType == "MainMovie"
                                && (!isBoxset || AttributeMediaItem(t, releaseData.MediaItems) == movie))
                    .Select(t => AspectOf(d, t)))
                .OfType<string>()
                .Distinct()
                .Count();
            return aspects > 1 ? AspectOf(discDbDisc, title) : null;
        }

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
            mappedTitles.Add(NewMappedTitle(
                releaseData, dbTitle, match, HasMultipleEditions(dbTitle), AspectEdition(dbTitle), resolutionEdition, naming,
                isBoxset, attribution.GetValueOrDefault(dbTitle), mediaFolder));
        }

        // Pass 2: relaxed tolerance (5s) for orphaned DiscDB titles. Catches re-presses where the
        // playlist names, segment maps, and indices all shifted but runtimes survived.
        foreach (var dbTitle in unmatched)
        {
            var match = TitleMatcher.FindMatch(dbTitle, discInfo.Titles, claimed, 5);
            if (match is null) continue;
            claimed.Add(match.Title.Index);
            mappedTitles.Add(NewMappedTitle(
                releaseData, dbTitle, match, HasMultipleEditions(dbTitle), AspectEdition(dbTitle), resolutionEdition, naming,
                isBoxset, attribution.GetValueOrDefault(dbTitle), mediaFolder));
        }

        return new TitleMappingResult
        {
            Source = "DiscDB",
            Titles = mappedTitles,
            MatchedDiscIndex = discDbDisc.Index,
            MediaFolder = mediaFolder,
            IsBoxset = isBoxset,
            Warnings = warnings,
        };
    }

    // Match a title's catalogued item name to one of the box set's movies. Longest movie title
    // first, so "Daddy's Home 2" is never swallowed by its "Daddy's Home" prefix; the prefix pass
    // survives cut parentheticals like "Movie (Extended)".
    private static DiscDbMediaItem? AttributeMediaItem(DiscDbTitle dbTitle, IReadOnlyList<DiscDbMediaItem> mediaItems)
    {
        var name = (dbTitle.Item?.Title ?? dbTitle.Description)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;

        var candidates = mediaItems
            .Where(m => !string.IsNullOrWhiteSpace(m.Title))
            .OrderByDescending(m => m.Title!.Trim().Length)
            .ToList();

        return candidates.FirstOrDefault(m => name.Equals(m.Title!.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(m => name.StartsWith(m.Title!.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    // A catalogued title's aspect: its video track's ratio (TheDiscDB records 16:9 / 4:3 per side), else
    // what its name or its disc's name says ("Side B Fullscreen").
    private static string? AspectOf(DiscDbDisc disc, DiscDbTitle title) =>
        AspectVariant.FromRatio(title.Tracks.FirstOrDefault(t => t.Type == "Video")?.AspectRatio)
        ?? AspectVariant.FromName(title.Item?.Title ?? title.Description)
        ?? AspectVariant.FromName(disc.Name);

    // Build one mapped-title entry: resolve the edition tag then the output filename.
    private static MappedTitle NewMappedTitle(
        ReleaseResult releaseData,
        DiscDbTitle dbTitle,
        TitleMatch match,
        bool hasMultipleEditions,
        string? aspectEdition,
        string resolutionEdition,
        NamingOptions naming,
        bool isBoxset = false,
        DiscDbMediaItem? attributedMedia = null,
        string? boxsetFolder = null)
    {
        var localTitle = match.Title;
        var edition = "";
        if ((hasMultipleEditions || aspectEdition is not null) && dbTitle.ItemType == "MainMovie")
        {
            // Multi-cut disc: the community convention names each cut "Movie Title (Cut)", so lift
            // the parenthetical into the Plex edition tag — the filename's movie title stays clean
            // ("This Is 40 (2012) {edition-Unrated}.mkv"). A bare-titled cut stays untagged (Plex
            // treats it as the default edition) rather than guessing "Theatrical".
            var cut = EditionExtractor.FromTitleName(
                (attributedMedia ?? releaseData.MediaItem)?.Title, dbTitle.Item?.Title ?? dbTitle.Description);
            // A multi-aspect version is tagged by its aspect whether or not the catalogue's name says so
            // (most flippers name both sides' feature with the bare title).
            if (aspectEdition is not null) cut = AspectVariant.WithCut(cut, aspectEdition);
            if (cut is not null) edition = FileNameSanitizer.SanitizeEdition(cut);
        }
        if (edition.Length == 0 && !string.IsNullOrEmpty(resolutionEdition) && dbTitle.ItemType == "MainMovie")
        {
            // Keeping both resolutions: tag the main feature so 4K/1080p copies don't collide.
            edition = resolutionEdition;
        }

        var fileName = MediaNamer.GetTitleRelativePath(
            releaseData, dbTitle, localTitle.Index, edition, naming, attributedMedia);
        // Box set: carry each title's per-movie folder (or the boxset-level fallback) separately —
        // the caller decides whether to split (user checkbox), composing "{MovieFolder}/{FileName}".
        var movieFolder = !isBoxset ? null
            : attributedMedia is not null ? MediaNamer.GetMovieFolderName(attributedMedia, naming)
            : boxsetFolder;

        return new MappedTitle
        {
            Index = localTitle.Index,
            FileName = fileName,
            Size = localTitle.Size,
            Duration = localTitle.Duration,
            SourceFile = localTitle.SourceFile,
            DiscDbTitle = dbTitle,
            MatchTier = match.Description,
            MovieFolder = movieFolder,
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
