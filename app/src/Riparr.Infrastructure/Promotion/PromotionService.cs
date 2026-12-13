using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;
using Riparr.Core.Status;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Status;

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

/// <summary>Progress tick for a promote run: the destination (library-layout) file name currently being
/// written and its position in the plan (<see cref="Current"/> of <see cref="Total"/>), plus bytes across the
/// whole run. A same-volume move is a rename, so its bytes count as done at once; <see cref="BytesPerSecond"/>
/// is the average rate of the cross-volume copying so far (null until there's been a second of it).</summary>
public sealed record PromotionProgress(
    int Current, int Total, string FileName, long BytesDone = 0, long BytesTotal = 0, long? BytesPerSecond = null)
{
    /// <summary>0-100 by bytes, or by files when the sizes aren't known.</summary>
    public int Percent => BytesTotal > 0
        ? (int)Math.Clamp(BytesDone * 100 / BytesTotal, 0, 100)
        : Total > 0 ? (Current - 1) * 100 / Total : 0;

    /// <summary>Seconds left at the current rate, or null without one.</summary>
    public int? EtaSeconds => BytesPerSecond is > 0 && BytesTotal > 0
        ? (int)Math.Ceiling(Math.Max(0, BytesTotal - BytesDone) / (double)BytesPerSecond.Value)
        : null;
}

/// <summary>Outcome of removing a single disc from a release. <see cref="ReleaseDeleted"/> is true when the
/// disc was the release's last one (the whole release is dropped rather than left empty).</summary>
public sealed record DiscRemovalResult(
    bool Success,
    int DeletedFiles,
    bool ReleaseDeleted,
    IReadOnlyList<string> Errors);

/// <summary>
/// Executes "Promote to library": moves a release's named identify rips from the staging folder into the
/// movie/TV library layout (per <see cref="PromotionPlanner"/>), records the new paths on the release, and
/// cleans up the staging leftovers. Per-move failures are recorded and skipped - partial progress is kept
/// and persisted, and a re-run only plans the titles still in staging. Also owns the inverse operation,
/// <see cref="RemoveDiscAsync"/>: dropping a disc from a release and deleting its ripped files from disk.
/// </summary>
public sealed class PromotionService(
    IReleaseStore releases,
    IRipJobStore jobs,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<PromotionService> logger) : IReleaseTaskSource
{
    // Releases with a promote currently in flight. The moves run on a detached Task.Run that outlives the
    // UI component that started them, and that component is disposed + recreated whenever its release moves
    // between the Rips page's sections (a background DiscDB re-check flipping it to "submitted") or the user
    // navigates away and back - each time re-enabling the Promote button. Without this guard a second click
    // starts a concurrent run over the same source files: the two loops race File.Move, so NonColliding
    // writes " (2)" duplicates and one side throws "used by another process". Single-flight per release
    // closes that race (the PromotedAt check below only catches an already-finished promote, not a live one).
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();

    // Latest progress tick per in-flight release, so a UI that didn't start the promote (a row re-created
    // after the user navigated away and back) can still show it copying. Cleared when the run ends.
    private readonly ConcurrentDictionary<Guid, PromotionProgress> _progress = new();

    /// <summary>Raised (with the affected release id) whenever a promote starts, ticks, or ends. The
    /// singleton service outlives the UI component that started the run, so subscribers reflect an in-flight
    /// promote across navigation; the id lets a subscriber ignore ticks for other releases.</summary>
    public event Action<Guid>? Changed;

    public string TaskKind => "promote";

    public IReadOnlyDictionary<Guid, string> RunningTasks => _inFlight.Keys.ToDictionary(
        id => id,
        id => _progress.TryGetValue(id, out var p) && p.Total > 0
            ? $"Copying file {p.Current} of {p.Total} ({p.Percent}%)"
            : "Copying to the library");

    public StatusTaskBytes? BytesFor(Guid releaseId) =>
        _progress.TryGetValue(releaseId, out var p) && p.BytesTotal > 0
            ? new StatusTaskBytes(p.Percent, p.BytesDone, p.BytesTotal, p.BytesPerSecond, p.EtaSeconds)
            : null;

    /// <summary>True while a promote for this release is running (started on any circuit).</summary>
    public bool IsPromoting(Guid releaseId) => _inFlight.ContainsKey(releaseId);

    /// <summary>The latest progress tick for an in-flight promote, or null when none is running.</summary>
    public PromotionProgress? ProgressFor(Guid releaseId) =>
        _progress.TryGetValue(releaseId, out var p) ? p : null;

    public async Task<PromotionResult> PromoteAsync(
        Guid releaseId, IProgress<PromotionProgress>? progress = null, CancellationToken ct = default)
    {
        if (!_inFlight.TryAdd(releaseId, 0))
            return Fail("", "A promotion for this release is already in progress.");
        Changed?.Invoke(releaseId);

        // Record each tick on the service (for any observing circuit) and forward it to the caller's sink.
        // Runs inline on the move worker thread; ExecuteMoves guards the call so a throwing sink can't abort.
        var tracking = new ForwardingProgress(p =>
        {
            _progress[releaseId] = p;
            Changed?.Invoke(releaseId);
            progress?.Report(p);
        });
        try
        {
            return await PromoteCoreAsync(releaseId, tracking, ct);
        }
        finally
        {
            _inFlight.TryRemove(releaseId, out _);
            _progress.TryRemove(releaseId, out _);
            Changed?.Invoke(releaseId);
        }
    }

    private async Task<PromotionResult> PromoteCoreAsync(
        Guid releaseId, IProgress<PromotionProgress>? progress, CancellationToken ct)
    {
        // Plan from the freshest stored copy - never a UI-passed one (same re-apply-your-own-intent
        // discipline as every other Release writer).
        var release = await releases.GetAsync(releaseId, ct);
        if (release is null)
            return Fail("", "Release not found.");
        if (release.PromotedAt is not null)
            return Fail("", "Release is already promoted.");
        // A set ripped a few discs at a time can be named and submitted while the rest rip, but promoting moves
        // the release's files (and repoints its folder) while a rip is still writing into it. The editor
        // disables Promote then; this holds for any other caller too.
        if (ReleaseRipActivity.For(release, jobs.GetAll()) is { } ripping)
            return Fail("", ripping.PromoteBlockedReason);

        var output = options.CurrentValue.Output;
        var libraryRoot = Path.GetFullPath(release.IsSeries ? output.SeriesPath : output.MoviesPath);
        var identifyRoot = Path.GetFullPath(output.IdentifyPath);
        var plan = PromotionPlanner.Build(release, options.CurrentValue.Naming, libraryRoot, identifyRoot);

        if (!plan.CanPromote)
            return Fail(plan.DestinationDirectory, [.. plan.Problems.DefaultIfEmpty("Nothing to promote.")]);

        // Library roots are never auto-created - a typo'd path would silently build a library the media
        // server never sees. (Subfolders under the verified root are created as needed.)
        if (!Directory.Exists(libraryRoot))
        {
            return Fail(plan.DestinationDirectory,
                $"{(release.IsSeries ? "TV" : "Movie")} library folder not found: {libraryRoot}. " +
                "Create it or fix the path in Settings.");
        }

        // The moves are sync file I/O (potentially slow across volumes) - keep them off the caller's
        // (Blazor circuit) thread, same pattern as the MediaLinks File.Exists checks.
        var (moved, skippedMissing, errors) = await Task.Run(() => ExecuteMoves(plan, progress), ct);

        var fullSuccess = errors.Count == 0;

        // Persist partial progress too: titles that moved must point at their new files even if a later
        // move failed. Re-applies only this operation's intent onto the fresh copy.
        if (moved.Count > 0 || fullSuccess)
        {
            var updated = await releases.UpdateAsync(releaseId, fresh =>
            {
                fresh.MediaFolder = plan.MediaFolderName;
                foreach (var (discNumber, titleIndex, part, newPath) in moved)
                {
                    var disc = fresh.Discs.FirstOrDefault(d => d.DiscNumber == discNumber);
                    var title = disc?.Titles.FirstOrDefault(t => t.Index == titleIndex);
                    if (part is int number && title?.Parts.FirstOrDefault(p => p.Number == number) is { } split)
                        split.OutputPath = newPath;
                    else if (part is null && title is not null)
                        title.OutputPath = newPath;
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

    /// <summary>
    /// Remove one disc from a release: delete its ripped files from disk (each title's output file, plus
    /// orphaned cover art / now-empty folders), then drop the disc from the aggregate - or delete the whole
    /// release if it was the last disc. File deletes are best-effort and reported; the store is only updated
    /// after the deletes run.
    /// </summary>
    public async Task<DiscRemovalResult> RemoveDiscAsync(Guid releaseId, string contentHash, CancellationToken ct = default)
    {
        // Same guards as DeleteReleaseAsync: never delete files a live promote is moving or a live rip is
        // still writing (the rip's write-back would then find no disc and its files would be orphaned).
        if (BusyReason(releaseId) is { } busy)
            return new DiscRemovalResult(false, 0, false, [busy]);

        var release = await releases.GetAsync(releaseId, ct);
        if (release is null)
            return new DiscRemovalResult(false, 0, false, ["Release not found."]);

        var disc = release.FindDisc(contentHash);
        if (disc is null)
            return new DiscRemovalResult(false, 0, false, ["Disc not found in this release."]);

        // File I/O off the caller's (Blazor circuit) thread, same as the promote moves.
        var (deleted, errors) = await Task.Run(() => DeleteDiscFiles(disc), ct);

        var wasLastDisc = release.Discs.Count <= 1;
        if (wasLastDisc)
        {
            // Nothing left to keep the release around for - drop it rather than leave a disc-less shell.
            await releases.DeleteAsync(releaseId, ct);
        }
        else
        {
            await releases.UpdateAsync(releaseId, fresh =>
            {
                if (fresh.FindDisc(contentHash) is { } target)
                {
                    fresh.Discs.Remove(target);
                    fresh.RecomputeStatus();
                }
            }, ct);
        }

        logger.LogInformation(
            "Removed disc {Hash} from release {ReleaseId}: {Deleted} file(s) deleted, {Errors} error(s){ReleaseDeleted}",
            contentHash, releaseId, deleted, errors.Count, wasLastDisc ? " (release deleted)" : "");

        return new DiscRemovalResult(errors.Count == 0, deleted, wasLastDisc, errors);
    }

    /// <summary>
    /// Delete a whole release and the ripped files it still has in the identify staging area - for
    /// discarding a rip the user doesn't want to keep, contribute, or promote, so nothing is left orphaned
    /// under <c>_identify</c>. Files that already live in the media library (outside the identify root) are
    /// never touched. File deletes are best-effort and reported; the release record is removed regardless.
    /// </summary>
    public async Task<DiscRemovalResult> DeleteReleaseAsync(Guid releaseId, CancellationToken ct = default)
    {
        // A promote for this release is moving these very staged files right now - deleting them from under
        // the move loop would make File.Move throw "used by another process" or leave the promote half-done
        // with files split across staging and the library. The promote's single-flight guard only blocks a
        // second promote; block delete against a live promote here too.
        //
        // Likewise a rip still writing into staging: deleting the release now would leave its finished files
        // orphaned under _identify with no release pointing at them.
        if (BusyReason(releaseId) is { } busy)
            return new DiscRemovalResult(false, 0, false, [busy]);

        var release = await releases.GetAsync(releaseId, ct);
        if (release is null)
            return new DiscRemovalResult(false, 0, false, ["Release not found."]);

        var identifyRoot = Path.GetFullPath(options.CurrentValue.Output.IdentifyPath);
        var (deleted, errors) = await Task.Run(() => DeleteStagedFiles(release, identifyRoot), ct);
        await releases.DeleteAsync(releaseId, ct);

        logger.LogInformation(
            "Deleted release {ReleaseId}: removed {Deleted} staged file(s), {Errors} error(s)",
            releaseId, deleted, errors.Count);
        return new DiscRemovalResult(errors.Count == 0, deleted, true, errors);
    }

    // Why files of this release can't be deleted right now (a promote or rip is touching them), or null.
    private string? BusyReason(Guid releaseId)
    {
        if (_inFlight.ContainsKey(releaseId))
            return "This release is already being promoted. Try again once that finishes.";
        if (jobs.GetAll().Any(j => j.ReleaseId == releaseId && j.Status is RipJobStatus.Queued or RipJobStatus.Running))
            return "A disc from this release is still ripping. Cancel the rip or wait for it to finish.";
        return null;
    }

    // Delete a disc's ripped files (each included/ripped title's OutputPath), then tidy the directories
    // they lived in: an orphaned front.jpg (the only survivor) and the folder itself when it's now empty.
    // Empty-only guards mean a shared library folder that still holds other discs' files is left intact.
    private (int Deleted, List<string> Errors) DeleteDiscFiles(ReleaseDisc disc)
    {
        var errors = new List<string>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(disc.OutputDirectory)) dirs.Add(disc.OutputDirectory);

        var files = disc.Titles
            .SelectMany(t => t.RippedFiles)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var deleted = DeleteFiles(files, d => { if (d is { } dir) dirs.Add(dir); }, "Remove-disc", errors);

        foreach (var dir in dirs)
            TidyEmptyDir(dir);

        return (deleted, errors);
    }

    // Delete every ripped file of a release that still sits in the identify staging area, then tidy the
    // folders they lived in (an orphaned front.jpg, then now-empty dirs, deepest first). The identify-root
    // guard means a title already promoted into the library is left untouched, and the identify root itself
    // is never removed.
    private (int Deleted, List<string> Errors) DeleteStagedFiles(Release release, string identifyRoot)
    {
        var deleted = 0;
        var errors = new List<string>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TrackDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var full = Path.GetFullPath(dir);
            // Staging subfolders only - never the identify root itself.
            if (PromotionPlanner.IsStaged(full, identifyRoot)
                && !full.Equals(identifyRoot, StringComparison.OrdinalIgnoreCase))
            {
                dirs.Add(full);
            }
        }

        foreach (var disc in release.Discs)
        {
            TrackDir(disc.OutputDirectory);

            var files = disc.Titles
                .SelectMany(t => t.RippedFiles)
                .Where(p => PromotionPlanner.IsStaged(p, identifyRoot))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            deleted += DeleteFiles(files, TrackDir, "Delete-release", errors);
        }

        // A multi-disc set's shared folder empties out once its per-disc folders go - include the parents.
        foreach (var dir in dirs.ToList())
            TrackDir(Path.GetDirectoryName(dir));

        // Deepest-first so child folders are gone before a parent is checked for emptiness.
        foreach (var dir in dirs.OrderByDescending(d => d.Length))
            TidyEmptyDir(dir);

        return (deleted, errors);
    }

    // Delete a set of files, collecting a per-file error (logged under logContext) rather than aborting on
    // one. Each deleted file's directory is handed to trackDir so the caller can tidy it afterwards. Shared
    // by the remove-disc and delete-release paths so both delete/report identically.
    private int DeleteFiles(IEnumerable<string> files, Action<string?> trackDir, string logContext, List<string> errors)
    {
        var deleted = 0;
        foreach (var file in files)
        {
            try
            {
                if (!File.Exists(file)) continue;
                trackDir(Path.GetDirectoryName(file));
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
                logger.LogError(ex, "{Context}: failed to delete {File}", logContext, file);
            }
        }
        return deleted;
    }

    // Tidy a directory whose files were just deleted: drop an orphaned front.jpg (the only survivor) and
    // remove the folder once it's empty. The empty-only guard leaves a shared folder that still holds other
    // discs' files intact. Best-effort via TryDelete. Shared by the remove-disc and delete-release paths so
    // the front.jpg / empty-dir policy lives in one place.
    private void TidyEmptyDir(string dir) => TryDelete(() =>
    {
        if (!Directory.Exists(dir)) return;
        var remaining = Directory.EnumerateFileSystemEntries(dir).ToList();
        if (remaining is [var only] && string.Equals(Path.GetFileName(only), "front.jpg", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(only);
            remaining = [];
        }
        if (remaining.Count == 0) Directory.Delete(dir);
    }, dir);

    private (List<(int DiscNumber, int TitleIndex, int? Part, string NewPath)> Moved, List<string> SkippedMissing, List<string> Errors)
        ExecuteMoves(PromotionPlan plan, IProgress<PromotionProgress>? progress)
    {
        var moved = new List<(int, int, int?, string)>();
        var skippedMissing = new List<string>();
        var errors = new List<string>();

        var total = plan.Moves.Count;
        var current = 0;
        var bytesTotal = plan.Moves.Sum(m => SizeOf(m.SourcePath));
        long bytesBefore = 0;   // bytes of the files already handled
        long copied = 0;        // bytes actually copied across volumes (the rate's numerator)
        var copyClock = new System.Diagnostics.Stopwatch();
        var lastTick = TimeSpan.Zero;
        string fileName = "";

        // A progress sink bound to the Blazor circuit's sync context can throw on this worker thread
        // once that circuit is torn down (the user navigated away mid-promote). Never let a cosmetic
        // progress tick abort the move loop - a half-finished promote leaves files split across staging
        // and the library. The moves themselves run to completion regardless of who's watching.
        void Report(long bytesDone)
        {
            long? rate = copyClock.Elapsed.TotalSeconds >= 1 ? (long)(copied / copyClock.Elapsed.TotalSeconds) : null;
            try { progress?.Report(new PromotionProgress(current, total, fileName, bytesDone, bytesTotal, rate)); }
            catch { /* progress is advisory only */ }
        }

        foreach (var move in plan.Moves)
        {
            current++;
            // Report the library-layout destination name (what the file becomes), not the staging source.
            fileName = Path.GetFileName(move.DestinationPath);
            Report(bytesBefore);
            var size = SizeOf(move.SourcePath);

            // Re-check at execution time - the plan's probe result may be stale.
            var sourceExists = File.Exists(move.SourcePath);
            var destExists = File.Exists(move.DestinationPath);

            // Resume an interrupted promote without re-copying. If a prior run (killed before it could
            // persist the new paths) already put this title at its destination, adopt it rather than making
            // a " (2)" duplicate. Two cases: the source is already gone (a same-volume move completed), or
            // the source is still around beside an identical destination (a cross-volume copy finished but
            // its source delete / store update never ran).
            if (destExists && (!sourceExists || SameExistingFile(move.SourcePath, move.DestinationPath)))
            {
                if (sourceExists)
                    TryDelete(() => File.Delete(move.SourcePath), move.SourcePath);
                moved.Add((move.DiscNumber, move.TitleIndex, move.PartNumber, move.DestinationPath));
                bytesBefore += size;
                continue;
            }

            if (!sourceExists)
            {
                skippedMissing.Add(move.SourcePath);
                continue;
            }
            try
            {
                // NonColliding + CreateDirectory make merging into an existing library folder from a
                // genuinely different previous rip just work (an identical one was adopted above).
                var target = OutputPathBuilder.NonColliding(move.DestinationPath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                long copiedBefore = copied;
                copyClock.Start();
                ProgressFileMover.Move(move.SourcePath, target,
                    onBytes: written =>
                    {
                        copied = copiedBefore + written;
                        // Throttled: a block lands every few ms on a fast disk, and each tick recomposes the status.
                        if (copyClock.Elapsed - lastTick < ProgressInterval) return;
                        lastTick = copyClock.Elapsed;
                        Report(bytesBefore + written);
                    },
                    sourceDeleteFailed: ex => logger.LogWarning(ex,
                        "Promoted {Destination} but couldn't delete the staged copy {Source}", target, move.SourcePath));
                copyClock.Stop();
                moved.Add((move.DiscNumber, move.TitleIndex, move.PartNumber, target));
            }
            catch (Exception ex)
            {
                copyClock.Stop();
                errors.Add($"{Path.GetFileName(move.SourcePath)}: {ex.Message}");
                logger.LogError(ex, "Promote move failed: {Source} -> {Destination}", move.SourcePath, move.DestinationPath);
            }
            bytesBefore += size;
        }
        Report(bytesTotal);

        return (moved, skippedMissing, errors);
    }

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path) is { Exists: true } f ? f.Length : 0; }
        catch { return 0; }
    }

    // Whether two existing files hold the same bytes: cheap length check first, then a block-wise byte
    // compare that bails at the first differing block (only reached when a destination file already exists -
    // the uncommon merge / resume path). Only equality matters here, so there's no need to hash: comparing
    // detects "different" after ~one block instead of reading both multi-GB files end-to-end (SHA256 hashed
    // all of A then all of B before it could answer). Any I/O error answers "not the same" so a copy is
    // attempted rather than a source wrongly deleted.
    private static bool SameExistingFile(string a, string b)
    {
        try
        {
            var infoA = new FileInfo(a);
            var infoB = new FileInfo(b);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
                return false;

            using var streamA = File.OpenRead(a);
            using var streamB = File.OpenRead(b);

            const int BufferSize = 1 << 20; // 1 MiB blocks
            var bufferA = new byte[BufferSize];
            var bufferB = new byte[BufferSize];
            while (true)
            {
                var readA = ReadBlock(streamA, bufferA);
                var readB = ReadBlock(streamB, bufferB);
                if (readA != readB) return false; // equal lengths make this only bite on a truncated read
                if (readA == 0) return true;       // both reached EOF with every block matching
                if (!bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    // Fill the buffer from the stream, tolerating short reads so a block compare lines up across both files.
    private static int ReadBlock(Stream stream, byte[] buffer)
    {
        var total = 0;
        int read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            total += read;
        return total;
    }

    // A synchronous IProgress whose Report runs inline on the caller (the move worker thread), unlike
    // Progress&lt;T&gt; which posts to a captured sync context - so the service's own tracking never touches
    // a Blazor circuit thread.
    private sealed class ForwardingProgress(Action<PromotionProgress> report) : IProgress<PromotionProgress>
    {
        public void Report(PromotionProgress value) => report(value);
    }

    // Only after a fully successful promote: delete the excluded titles' staged files, carry the cover
    // art over, and remove the now-empty staging folders. Best-effort - a cleanup hiccup never fails the
    // promote (the library already has the files). Every delete is confined to the staging directories
    // the planner vetted.
    private void CleanUpStaging(PromotionPlan plan)
    {
        foreach (var file in plan.CleanupFiles)
            TryDelete(() => File.Delete(file), file);

        // A box set has no single release folder for the poster - dropping front.jpg at the library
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
