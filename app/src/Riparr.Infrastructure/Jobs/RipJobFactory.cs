using Riparr.Core.Models;
using Riparr.Core.Naming;
using Riparr.Infrastructure.Io;

namespace Riparr.Infrastructure.Jobs;

/// <summary>
/// Release-grouping context for a rip job, computed by the caller (SessionState) from the persistent
/// <c>Release</c> + the disc-number planner. <b>Authoritative</b> — the factory does no derivation of disc
/// number/count, so a matched multi-disc release's count is never clobbered (the old bug).
/// </summary>
public sealed record RipJobContext(
    Guid? ReleaseId = null,
    string? ReleaseKey = null,
    string? ReleaseTitle = null,
    int? DiscNumber = null,
    int DiscCount = 1,
    bool Identified = false,
    string? MediaFolderOverride = null,
    bool IdentifyMode = false,
    // Box-set folder splitting: null follows the scan's detection; the Review checkbox passes an
    // explicit user choice (unchecked = keep everything in one folder like a normal release).
    bool? SplitBoxset = null);

/// <summary>
/// Builds a <see cref="RipJob"/> from a completed scan + the user's title selection + a
/// <see cref="RipJobContext"/>: resolves the output folder, maps selected local titles to their output
/// filenames, and carries the metadata (raw output, cover, disc info) for the worker to write back.
/// A dumb builder — all release/disc policy is decided by the caller.
/// </summary>
public static class RipJobFactory
{
    public static RipJob Create(
        ScanResult scan, int driveIndex, IEnumerable<int> selectedLocalIndices, string outputRootPath,
        IReadOnlyDictionary<int, string>? nameOverrides = null, RipJobContext? context = null,
        IReadOnlyDictionary<int, string?>? selectionRules = null,
        IReadOnlyDictionary<int, string>? trackSummaries = null)
    {
        var ctx = context ?? new RipJobContext();
        var identifyMode = ctx.IdentifyMode;
        var selected = selectedLocalIndices.ToHashSet();

        // A Track-B shared-folder override lets every disc of an unmatched set land together; otherwise the
        // release's own media folder. The caller routes outputRootPath (movie/TV library root, or the
        // identify staging root for identify rips — title-number filenames there, so a wrong-name guess
        // never pollutes the media library).
        var baseFolder = ctx.MediaFolderOverride is { Length: > 0 } mf ? mf : scan.MediaFolder;
        // Identified box set with folder splitting on: each title path leads with its own
        // "Movie (Year)" folder, so the job writes straight under the library root — nesting them
        // in a set-level folder would hide the movies from Plex/Jellyfin.
        var splitBoxset = (ctx.SplitBoxset ?? scan.IsBoxset) && scan.IsBoxset && ctx.Identified && !identifyMode;
        if (splitBoxset)
        {
            baseFolder = "";
        }
        // Discs of an unmatched/identify multi-disc set each get their own "Disc NN" subfolder — the
        // generic title-number filenames repeat per disc, so a shared flat folder would collide (the old
        // "Title_00 (2).mkv" bug). Matched (Track A) rips keep the flat Plex/Jellyfin library layout:
        // their template filenames are unique per title, so nesting would only break the library shape.
        var multiDiscSet = ctx.DiscNumber is not null && (ctx.MediaFolderOverride is { Length: > 0 } || ctx.DiscCount > 1);
        if (multiDiscSet && (identifyMode || !ctx.Identified))
        {
            baseFolder = Path.Combine(baseFolder, $"Disc {ctx.DiscNumber:00}");
        }
        var outputDir = OutputPathBuilder.EnsureMediaDirectory(outputRootPath, baseFolder);

        var segByIndex = scan.DiscInfo.Titles.ToDictionary(lt => lt.Index, lt => lt.SegmentMap);

        // Name overrides are ignored in identify mode — the title number is the only safe handle for a
        // disc whose titles the user hasn't watched yet.
        var titles = scan.Titles
            .Where(t => selected.Contains(t.LocalIndex))
            .Select(t => new RipJobTitle
            {
                TitleIndex = t.LocalIndex,
                OutputFileName = identifyMode
                    ? IdentifyOutputName(t.LocalIndex, t.Duration, segByIndex.GetValueOrDefault(t.LocalIndex, ""))
                    : ResolveOutputName(t, nameOverrides, splitBoxset),
                SourceFile = t.SourceFile,
                Duration = t.Duration,
                DisplaySize = t.DisplaySize,
                Size = t.Size,
                SelectionRule = selectionRules?.GetValueOrDefault(t.LocalIndex),
                TrackSummary = trackSummaries?.GetValueOrDefault(t.LocalIndex) ?? "",
            })
            .ToList();

        return new RipJob
        {
            DriveIndex = driveIndex,
            DiscName = scan.DiscName,
            OutputDirectory = outputDir,
            Titles = titles,
            ReleaseId = ctx.ReleaseId,
            // Release grouping so the UI can show "Disc N of M" instead of standalone jobs.
            ReleaseKey = ctx.ReleaseKey ?? scan.MediaFolder,
            ReleaseTitle = ctx.ReleaseTitle ?? scan.ReleaseFullTitle ?? scan.MediaTitle ?? scan.DiscName,
            DiscNumber = ctx.DiscNumber,
            DiscCount = ctx.DiscCount > 0 ? ctx.DiscCount : 1,
            Identified = ctx.Identified,
            IdentifyMode = ctx.IdentifyMode,
            CoverUrl = scan.CoverUrl,
            DiscInfo = scan.DiscInfo,
        };
    }

    /// <summary>
    /// Build a re-enqueueable job holding only the failed titles of a finished job, for the Rips
    /// page's "Retry failed": same drive/output/release grouping/mode, fresh id (→ fresh staging
    /// folder), fresh un-canceled <see cref="RipJob.Cancellation"/> and Queued statuses.
    /// Returns <c>null</c> when the source has no failed titles.
    /// </summary>
    public static RipJob? CreateRetry(RipJob source)
    {
        var failed = source.Titles
            .Where(t => t.Status == RipJobStatus.Failed)
            .Select(t => new RipJobTitle
            {
                TitleIndex = t.TitleIndex,
                OutputFileName = t.OutputFileName,
                SourceFile = t.SourceFile,
                Duration = t.Duration,
                DisplaySize = t.DisplaySize,
                Size = t.Size,
                SelectionRule = t.SelectionRule,
                TrackSummary = t.TrackSummary,
            })
            .ToList();
        if (failed.Count == 0) return null;

        return new RipJob
        {
            DriveIndex = source.DriveIndex,
            DiscName = source.DiscName,
            OutputDirectory = source.OutputDirectory,
            Titles = failed,
            ReleaseId = source.ReleaseId,
            ReleaseKey = source.ReleaseKey,
            ReleaseTitle = source.ReleaseTitle,
            DiscNumber = source.DiscNumber,
            DiscCount = source.DiscCount,
            Identified = source.Identified,
            IdentifyMode = source.IdentifyMode,
            CoverUrl = source.CoverUrl,
            DiscInfo = source.DiscInfo,
        };
    }

    // Prefer a user-supplied override (sanitized per path segment); otherwise the template name,
    // falling back to a generic Title_NN so the output filename is never empty. Box-set splitting
    // leads the fallback with the title's own movie folder (overrides already carry theirs).
    private static string ResolveOutputName(ScanTitle title, IReadOnlyDictionary<int, string>? overrides, bool splitBoxset = false)
    {
        var fallback = title.ResolvedName ?? $"Title_{title.LocalIndex:00}";
        if (splitBoxset && title.MovieFolder is { Length: > 0 } movieFolder)
            fallback = $"{movieFolder}/{fallback}";

        if (overrides is not null
            && overrides.TryGetValue(title.LocalIndex, out var raw)
            && SanitizeRelativePath(raw) is { Length: > 0 } cleaned)
        {
            return cleaned;
        }

        return fallback;
    }

    // Identify-rip filename: lead with the MakeMKV title number, then duration + segment count, so the
    // user can map "the file I just watched" → "title 05" with no guessing. e.g. "title05 (1.23.45, 1 seg)".
    private static string IdentifyOutputName(int index, string duration, string segmentMap)
    {
        var segCount = string.IsNullOrWhiteSpace(segmentMap)
            ? 0
            : segmentMap.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        var raw = $"title{index:00} ({duration}, {segCount} seg)";
        return FileNameSanitizer.SanitizePathSegment(raw);
    }

    // Sanitize a "Season 01/Episode"-style relative path: clean each segment, keep '/' separators,
    // drop empty segments. Returns "" when nothing usable remains.
    private static string SanitizeRelativePath(string value) =>
        string.Join('/', value
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(FileNameSanitizer.SanitizePathSegment)
            .Where(s => !string.IsNullOrWhiteSpace(s)));
}
