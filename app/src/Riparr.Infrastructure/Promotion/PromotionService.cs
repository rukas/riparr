using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Promotion;
using Riparr.Infrastructure.Io;

namespace Riparr.Infrastructure.Promotion;

/// <summary>Outcome of a promote run. <see cref="Success"/> means every planned move either completed or
/// was skipped because the source file had disappeared (a manually deleted file must not block promotion
/// forever), and the release state was persisted.</summary>
public sealed record PromotionResult(
    bool Success,
    string DestinationDirectory,
    int MovedCount,
    IReadOnlyList<string> SkippedMissing,
    IReadOnlyList<string> Errors);

/// <summary>
/// Executes "Promote to library": moves a release's named identify rips from the staging folder into the
/// movie/TV library layout (per <see cref="PromotionPlanner"/>), records the new paths on the release, and
/// cleans up the staging leftovers. Per-move failures are recorded and skipped — partial progress is kept
/// and persisted, and a re-run only plans the titles still in staging.
/// </summary>
public sealed class PromotionService(
    IReleaseStore releases,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<PromotionService> logger)
{
    public async Task<PromotionResult> PromoteAsync(Guid releaseId, CancellationToken ct = default)
    {
        // Plan from the freshest stored copy — never a UI-passed one (same re-apply-your-own-intent
        // discipline as every other Release writer).
        var release = await releases.GetAsync(releaseId, ct);
        if (release is null)
            return Fail("", "Release not found.");
        if (release.PromotedAt is not null)
            return Fail("", "Release is already promoted.");

        var output = options.CurrentValue.Output;
        var libraryRoot = Path.GetFullPath(release.IsSeries ? output.SeriesPath : output.MoviesPath);
        var identifyRoot = Path.GetFullPath(output.IdentifyPath);
        var plan = PromotionPlanner.Build(release, options.CurrentValue.Naming, libraryRoot, identifyRoot);

        if (!plan.CanPromote)
            return Fail(plan.DestinationDirectory, [.. plan.Problems.DefaultIfEmpty("Nothing to promote.")]);

        // Library roots are never auto-created — a typo'd path would silently build a library the media
        // server never sees. (Subfolders under the verified root are created as needed.)
        if (!Directory.Exists(libraryRoot))
        {
            return Fail(plan.DestinationDirectory,
                $"{(release.IsSeries ? "TV" : "Movie")} library folder not found: {libraryRoot} — " +
                "create it or fix the path in Settings.");
        }

        // The moves are sync file I/O (potentially slow across volumes) — keep them off the caller's
        // (Blazor circuit) thread, same pattern as the MediaLinks File.Exists checks.
        var (moved, skippedMissing, errors) = await Task.Run(() => ExecuteMoves(plan), ct);

        var fullSuccess = errors.Count == 0;

        // Persist partial progress too: titles that moved must point at their new files even if a later
        // move failed. Re-applies only this operation's intent onto the fresh copy.
        if (moved.Count > 0 || fullSuccess)
        {
            var updated = await releases.UpdateAsync(releaseId, fresh =>
            {
                fresh.MediaFolder = plan.MediaFolderName;
                foreach (var (discNumber, titleIndex, newPath) in moved)
                {
                    var disc = fresh.Discs.FirstOrDefault(d => d.DiscNumber == discNumber);
                    var title = disc?.Titles.FirstOrDefault(t => t.Index == titleIndex);
                    if (title is not null) title.OutputPath = newPath;
                    // Repoint the disc only once everything moved: after a partial run, leftovers still
                    // live in the staging directory, and a re-run finds them through it.
                    if (disc is not null && fullSuccess) disc.OutputDirectory = plan.DestinationDirectory;
                }
                if (fullSuccess) fresh.PromotedAt = DateTimeOffset.UtcNow;
            }, ct);
            if (updated is null)
                errors.Add("Could not persist the new file locations (release no longer in the store).");
        }

        if (fullSuccess && errors.Count == 0)
            await Task.Run(() => CleanUpStaging(plan), ct);

        logger.LogInformation(
            "Promoted release {ReleaseId}: {Moved} moved, {Missing} missing, {Errors} errors -> {Destination}",
            releaseId, moved.Count, skippedMissing.Count, errors.Count, plan.DestinationDirectory);

        return new PromotionResult(errors.Count == 0, plan.DestinationDirectory, moved.Count, skippedMissing, errors);
    }

    private (List<(int DiscNumber, int TitleIndex, string NewPath)> Moved, List<string> SkippedMissing, List<string> Errors)
        ExecuteMoves(PromotionPlan plan)
    {
        var moved = new List<(int, int, string)>();
        var skippedMissing = new List<string>();
        var errors = new List<string>();

        foreach (var move in plan.Moves)
        {
            // Re-check at execution time — the plan's probe result may be stale.
            if (!File.Exists(move.SourcePath))
            {
                skippedMissing.Add(move.SourcePath);
                continue;
            }
            try
            {
                // NonColliding + CreateDirectory make merging into an existing library folder from a
                // previous rip of the same release just work.
                var target = OutputPathBuilder.NonColliding(move.DestinationPath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(move.SourcePath, target);
                moved.Add((move.DiscNumber, move.TitleIndex, target));
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(move.SourcePath)}: {ex.Message}");
                logger.LogError(ex, "Promote move failed: {Source} -> {Destination}", move.SourcePath, move.DestinationPath);
            }
        }

        return (moved, skippedMissing, errors);
    }

    // Only after a fully successful promote: delete the excluded titles' staged files, carry the cover
    // art over, and remove the now-empty staging folders. Best-effort — a cleanup hiccup never fails the
    // promote (the library already has the files). Every delete is confined to the staging directories
    // the planner vetted.
    private void CleanUpStaging(PromotionPlan plan)
    {
        foreach (var file in plan.CleanupFiles)
            TryDelete(() => File.Delete(file), file);

        // A box set has no single release folder for the poster — dropping front.jpg at the library
        // root would be wrong, so the staged covers are deleted (they'd otherwise keep the staging
        // dirs non-empty and undeletable).
        if (plan.IsBoxset)
        {
            foreach (var cover in plan.StagingDirectories.Select(d => Path.Combine(d, "front.jpg")).Where(File.Exists))
                TryDelete(() => File.Delete(cover), cover);
        }
        else
        {
            PromoteCoverArt(plan);
        }

        foreach (var dir in plan.StagingDirectories) // deepest-first
        {
            TryDelete(() =>
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }, dir);
        }
    }

    // Identify rips download front.jpg into each staging disc folder; keep one copy beside the promoted
    // files (Plex/Jellyfin poster convention) and drop the rest with the staging dirs.
    private void PromoteCoverArt(PromotionPlan plan)
    {
        var destination = Path.Combine(plan.DestinationDirectory, "front.jpg");
        foreach (var dir in plan.StagingDirectories)
        {
            var cover = Path.Combine(dir, "front.jpg");
            if (!File.Exists(cover)) continue;
            TryDelete(() =>
            {
                if (!File.Exists(destination)) File.Move(cover, destination);
                else File.Delete(cover);
            }, cover);
        }
    }

    private void TryDelete(Action action, string path)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Staging cleanup failed for {Path}", path);
        }
    }

    private static PromotionResult Fail(string destination, params string[] errors) =>
        new(false, destination, 0, [], errors);
}
