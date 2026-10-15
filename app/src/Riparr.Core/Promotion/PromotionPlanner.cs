using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Naming;
using Riparr.Core.Releases;

namespace Riparr.Core.Promotion;

/// <summary>
/// Computes the move plan for "Promote to library": every included, completed identify rip of a release
/// gets a library-layout destination rendered by <see cref="MediaNamer"/> from the names the user entered
/// on /contributions. Pure — the file system is only consulted through the injectable file-exists probe,
/// so the planner is unit-testable and cheap enough to run at render time (with a stubbed probe) to gate
/// the Promote button.
/// </summary>
public static class PromotionPlanner
{
    public static PromotionPlan Build(
        Release release,
        NamingOptions naming,
        string libraryRootPath,
        string identifyRootPath,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var identifyRoot = NormalizeDir(identifyRootPath);

        // Synthetic DiscDB shapes so the existing namer renders from the user-corrected identity — the
        // DTOs have settable props precisely for synthetic construction (same as the Amazon/label bridge).
        var media = new DiscDbMediaItem { Title = release.MediaTitle, Year = release.Year, Type = release.MediaType };
        var result = new ReleaseResult { Source = release.Source ?? ReleaseSource.Label, MediaItem = media };
        var folder = MediaNamer.GetMediaFolderName(result, release.MediaFolder, naming);

        // User-asserted box set: each movie gets its own library folder directly under the root; the
        // set-level folder only catches unassigned extras.
        var isBoxset = release.IsBoxset && !release.IsSeries;
        var movies = isBoxset ? BoxsetMovies.Movies(release) : [];
        var destinationDir = isBoxset ? libraryRootPath : Path.Combine(libraryRootPath, folder);

        // Which movie a title lands in: its explicit MovieId assignment, falling back to the legacy name
        // match (MainMovie base name, else an extra's MovieName, else the sole movie). Null → set folder.
        BoxsetMovie? ResolveMovie(ReleaseTitle title)
        {
            if (title.MovieId is { } mid && movies.FirstOrDefault(m => m.Id == mid) is { } byId)
                return byId;
            if (title.Type == "MainMovie")
                return string.IsNullOrWhiteSpace(title.DiscDbName)
                    ? null
                    : movies.FirstOrDefault(m => m.Name.Equals(BoxsetMovies.BaseName(title.DiscDbName!), StringComparison.OrdinalIgnoreCase));
            return title.MovieName is { Length: > 0 } assigned
                ? movies.FirstOrDefault(m => m.Name.Equals(assigned, StringComparison.OrdinalIgnoreCase))
                : movies.Count == 1 ? movies[0] : null;
        }

        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(release.MediaTitle))
            problems.Add("The release needs a title before promoting.");
        // Only movies that actually receive a library folder (a promoted title routes to them) need a year —
        // an unused "Add movie" placeholder shouldn't block the promote.
        var foldersInUse = release.Discs.SelectMany(d => d.Titles)
            .Where(t => t.Included && t.PromoteToLibrary)
            .Select(ResolveMovie)
            .Where(m => m is not null)
            .Select(m => m!.Id)
            .ToHashSet();
        foreach (var m in movies.Where(m => m.Year is null && foldersInUse.Contains(m.Id)))
            problems.Add($"Box set movie \"{m.Name}\" needs a year (set it in the Movies panel) — it names the movie's folder.");

        // Per-title blockers are counted, not listed one-by-one: a 30-title disc would otherwise emit
        // "Disc N title X isn't named yet." thirty times. Summarized after the loop into one line each.
        var unnamedCount = 0;
        var missingSeasonEpisodeCount = 0;

        var moves = new List<PromotionMove>();
        var cleanupFiles = new List<string>();
        var stagingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Case-insensitive dedup within the plan: multi-disc "Disc NN" staging folders collapse into one
        // flat library folder, so two discs can each plan e.g. "Trailer-trailer.mkv".
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Track every staging folder we touch (plus a "Disc NN" folder's parent, so a multi-disc set's
        // shared staging folder goes too once its disc folders empty out) for the post-promote cleanup.
        void AddStagingDir(string? dir)
        {
            if (dir is null || !IsStaged(dir, identifyRoot)) return;
            var full = Path.GetFullPath(dir);
            stagingDirs.Add(full);
            var parent = Path.GetDirectoryName(full);
            if (parent is not null
                && Path.GetFileName(full).StartsWith("Disc ", StringComparison.OrdinalIgnoreCase)
                && IsStaged(parent, identifyRoot))
            {
                stagingDirs.Add(parent);
            }
        }

        void AddMove(int discNumber, int titleIndex, string source, string relative, int? part)
        {
            if (seen.TryGetValue(relative, out var count))
            {
                seen[relative] = count + 1;
                relative = relative[..^".mkv".Length] + $" ({count + 1}).mkv";
            }
            else
            {
                seen[relative] = 1;
            }

            var destination = Path.Combine(destinationDir, relative.Replace('/', Path.DirectorySeparatorChar));
            moves.Add(new PromotionMove(
                discNumber, titleIndex, source, relative, destination, SourceMissing: !fileExists(source), part));
        }

        // Multi-aspect DVD: a movie the release has in both widescreen and fullscreen (a flipper's two
        // sides, typically both named with the bare title) is tagged by aspect so the versions don't collide.
        var aspectTags = MultiAspect.EditionTags(release, isBoxset ? t => ResolveMovie(t)?.Id : null);

        foreach (var disc in release.Discs.OrderBy(d => d.DiscNumber))
        {
            AddStagingDir(disc.OutputDirectory);

            foreach (var title in disc.Titles.OrderBy(t => t.Index))
            {
                if (title.RipStatus != RipJobStatus.Completed || title.OutputPath is not { } source) continue;
                if (!IsStaged(source, identifyRoot)) continue; // already in the library (or never staged) — idempotent re-runs

                // Also from the file itself: after a partial promote the disc's recorded directory may
                // already point at the library while leftovers still sit in staging.
                AddStagingDir(Path.GetDirectoryName(source));

                // Excluded, or included-for-contribution-only (not promoted to the library): the staged
                // file is a leftover to clean up, not a move. Skip the naming/season checks below — those
                // gate the library move, which this title doesn't get. A split title's library choice is
                // made per episode (its own box is hidden), so only leaving it out of the contribution counts.
                if (!title.Included || (!title.PromoteToLibrary && !title.IsSplit))
                {
                    foreach (var file in title.RippedFiles.Where(f => IsStaged(f, identifyRoot)))
                        if (fileExists(file)) cleanupFiles.Add(file);
                    continue;
                }

                // Split into episodes: each part is promoted as an episode of its own, and the whole file
                // (only the source of the parts) is cleaned up.
                if (title.IsSplit)
                {
                    if (fileExists(source)) cleanupFiles.Add(source);
                    foreach (var part in title.Parts.OrderBy(p => p.Number))
                    {
                        if (part.OutputPath is not { } partSource || !IsStaged(partSource, identifyRoot)) continue;
                        if (!part.PromoteToLibrary)
                        {
                            if (fileExists(partSource)) cleanupFiles.Add(partSource);
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(part.Name))
                        {
                            unnamedCount++;
                            continue;
                        }
                        if (release.IsSeries && part.Type == "Episode" && (part.Season is null || part.Episode is null))
                        {
                            missingSeasonEpisodeCount++;
                            continue;
                        }
                        var partTitle = new DiscDbTitle
                        {
                            Index = title.Index,
                            HasItem = true,
                            Item = new DiscDbItem
                            {
                                Title = part.Name!.Trim(),
                                Type = MapItemType(part.Type),
                                Season = part.Season,
                                Episode = part.Episode,
                            },
                        };
                        AddMove(disc.DiscNumber, title.Index, partSource,
                            MediaNamer.GetTitleRelativePath(result, partTitle, title.Index, "", naming, null) + ".mkv",
                            part.Number);
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(title.DiscDbName))
                {
                    unnamedCount++;
                    continue;
                }
                if (release.IsSeries && title.Type == "Episode" && (title.Season is null || title.Episode is null))
                {
                    missingSeasonEpisodeCount++;
                    continue;
                }

                // Box set: which movie does this title belong to? (Its MovieId assignment, with a legacy
                // name-match fallback — see ResolveMovie.)
                BoxsetMovie? movie = isBoxset ? ResolveMovie(title) : null;
                var attributed = movie is null
                    ? null
                    : new DiscDbMediaItem { Title = movie.Name, Year = movie.Year, Type = "Movie" };

                // The contribution "(Cut)" convention rides in the Plex {edition-…} tag; the library
                // title stays clean. Only main features carry editions. In a box set the cut is
                // relative to the title's own movie, not the set name.
                var cut = title.Type == "MainMovie"
                    ? EditionExtractor.FromTitleName(attributed?.Title ?? release.MediaTitle, title.DiscDbName)
                    : null;
                var edition = aspectTags.TryGetValue(title, out var aspect) ? AspectVariant.WithCut(cut, aspect) : cut ?? "";
                var synthetic = new DiscDbTitle
                {
                    Index = title.Index,
                    HasItem = true,
                    // The namer's TV branch reads Season/Episode off the Item; its type vocabulary uses
                    // DiscDB's lowercase "episode" where /contributions stores "Episode".
                    Item = new DiscDbItem
                    {
                        Title = StripEdition(title.DiscDbName, cut),
                        Type = MapItemType(title.Type),
                        Season = title.Season,
                        Episode = title.Episode,
                    },
                };

                var relative = MediaNamer.GetTitleRelativePath(result, synthetic, title.Index, edition, naming, attributed) + ".mkv";
                if (isBoxset)
                {
                    // Destination is the library root, so every path leads with its movie's folder
                    // (or the set-level folder for unassigned extras).
                    var titleFolder = attributed is not null ? MediaNamer.GetMovieFolderName(attributed, naming) : folder;
                    relative = $"{titleFolder}/{relative}";
                }
                AddMove(disc.DiscNumber, title.Index, source, relative, null);
            }
        }

        // Summarize the counted blockers (one line each) rather than per-title spam.
        if (unnamedCount > 0)
            problems.Add(unnamedCount == 1
                ? "1 title isn't named yet — name it to promote."
                : $"{unnamedCount} titles aren't named yet — name them to promote.");
        if (missingSeasonEpisodeCount > 0)
            problems.Add(missingSeasonEpisodeCount == 1
                ? "1 episode needs a Season and Episode number."
                : $"{missingSeasonEpisodeCount} episodes need a Season and Episode number.");

        if (moves.Count == 0 && problems.Count == 0)
            problems.Add("No ripped titles in staging to promote.");

        return new PromotionPlan
        {
            MediaFolderName = folder,
            DestinationDirectory = destinationDir,
            IsBoxset = isBoxset,
            Moves = moves,
            CleanupFiles = cleanupFiles,
            // Deepest-first so "Disc NN" folders empty out before their parent is tried.
            StagingDirectories = [.. stagingDirs.OrderByDescending(d => d.Length)],
            Problems = problems,
        };
    }

    /// <summary>Whether a path is inside the identify staging area: under the configured identify root,
    /// or (legacy rips staged by older builds) containing a literal <c>_identify</c> segment.</summary>
    public static bool IsStaged(string path, string identifyRootPath)
    {
        var full = NormalizeDir(path);
        var root = NormalizeDir(identifyRootPath);
        if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return full.Split(Path.DirectorySeparatorChar)
            .Any(s => s.Equals("_identify", StringComparison.OrdinalIgnoreCase));
    }

    // /contributions stores "Episode"; the namer matches DiscDB's lowercase "episode". Everything else
    // passes through (MainMovie, Extra, Trailer, DeletedScene, Featurette, Interview, Short, Other).
    private static string MapItemType(string type) => type == "Episode" ? "episode" : type;

    // A lifted edition ("This Is 40 (Unrated)" → "Unrated") means the DiscDB name is title + cut; the
    // namer's tokens want the clean title, which the media item already supplies. For extras/episodes the
    // DiscDB name is used verbatim.
    private static string StripEdition(string? discDbName, string? edition)
    {
        if (string.IsNullOrEmpty(edition) || discDbName is null) return discDbName ?? "";
        var suffix = $"({edition})";
        var trimmed = discDbName.Trim();
        return trimmed.EndsWith(suffix, StringComparison.Ordinal)
            ? trimmed[..^suffix.Length].Trim()
            : trimmed;
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
}
