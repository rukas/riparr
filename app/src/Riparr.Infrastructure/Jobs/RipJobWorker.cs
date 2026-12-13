using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Metadata;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Status;
using Riparr.Core.Status;

namespace Riparr.Infrastructure.Jobs;

/// <summary>
/// Background service that dispatches rip jobs with per-drive serialization: jobs targeting the
/// same drive run FIFO (a drive reads one disc at a time) while different drives rip in parallel.
/// For each job it writes the metadata files, rips each selected title via
/// <see cref="IMakeMkvClient"/> into a per-job staging folder (moving MakeMKV's
/// <c>title*.mkv</c> output to the resolved Plex name with file-unlock polling), then ejects.
/// A job lets go of its drive as soon as the disc is out: when a Riparr Agent is still uploading the last titles
/// after ejecting, the next job on that drive starts ripping while those uploads finish.
/// </summary>
public sealed partial class RipJobWorker(
    IRipJobQueue queue,
    IRipJobStore store,
    IReleaseStore releases,
    IMakeMkvClient makeMkv,
    IDriveService drives,
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<RipJobWorker> logger,
    ContactSheetService? contactSheets = null,
    AiIdentifyService? aiIdentify = null,
    EpisodeSplitService? episodeSplits = null,
    RiparrEventHub? events = null,
    RipQueuePause? pause = null,
    ICoverStore? covers = null) : BackgroundService
{
    // Per drive index, when the last job queued for it lets go of the drive; touched only from the dispatcher loop.
    private readonly Dictionary<int, Task> _driveTails = [];

    // Every job not yet finished, uploads included (a job can outlive its hold on the drive); dispatcher loop only.
    private readonly List<Task> _running = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            RipJob job;
            try
            {
                job = await queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var tail = _driveTails.GetValueOrDefault(job.DriveIndex, Task.CompletedTask);
            var driveFree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(RunAfterAsync(tail, job, driveFree, stoppingToken));
            _driveTails[job.DriveIndex] = driveFree.Task;
        }

        // Drain in-flight rips on shutdown (bounded: stoppingToken flows into every rip).
        await Task.WhenAll(_running);
    }

    /// <summary>
    /// Run <paramref name="job"/> once the job before it on the drive has let go of the drive. <paramref name="driveFree"/>
    /// completes when this one does: as soon as its disc is out (an agent still uploading), else when it ends.
    /// </summary>
    private async Task RunAfterAsync(Task previous, RipJob job, TaskCompletionSource driveFree, CancellationToken stoppingToken)
    {
        try
        {
            await RunJobAsync(previous, job, driveFree, stoppingToken);
        }
        finally
        {
            driveFree.TrySetResult();
        }
    }

    private async Task RunJobAsync(Task previous, RipJob job, TaskCompletionSource driveFree, CancellationToken stoppingToken)
    {
        // The drive's chain must never break: a job that faulted is already recorded (below), and the next
        // one still gets its turn.
        try { await previous; }
        catch (Exception ex) { logger.LogDebug(ex, "Previous rip job on drive {DriveIndex} faulted", job.DriveIndex); }

        // Link app-shutdown with the job's own cancellation (the UI Cancel button).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);

        // A paused queue holds the job here, still Queued, until it's resumed. Canceling it meanwhile falls
        // through to ProcessJobAsync, which records the cancel without touching the drive.
        if (pause is not null)
        {
            try { await pause.WaitUntilResumedAsync(linked.Token); }
            catch (OperationCanceledException) { }
        }

        try
        {
            await ProcessJobAsync(job, driveFree, linked.Token);
        }
        catch (Exception ex)
        {
            // Nothing in ProcessJobAsync is meant to throw, but a job left "Running" forever would hold its
            // drive (no scan, no eject, no further rip) until a restart.
            logger.LogError(ex, "Rip job for disc '{DiscName}' ended unexpectedly", job.DiscName);
            if (job.Status is RipJobStatus.Queued or RipJobStatus.Running)
            {
                FailUnfinished(job, ex);
                job.CompletedAt ??= DateTimeOffset.UtcNow;
            }
        }
    }

    private static void FailUnfinished(RipJob job, Exception ex)
    {
        job.Status = RipJobStatus.Failed;
        job.Error = ex.Message;
        foreach (var t in job.Titles.Where(t => t.Status is RipJobStatus.Running or RipJobStatus.Queued))
        {
            t.Status = RipJobStatus.Failed;
            t.Error ??= ex.Message;
        }
    }

    private async Task ProcessJobAsync(RipJob job, TaskCompletionSource driveFree, CancellationToken ct)
    {
        store.Add(job); // ensure it's tracked even if enqueued without storing

        // Canceled while still queued (waiting for its drive): mark it terminal without ever
        // launching MakeMKV - and don't eject a drive this job never used.
        if (ct.IsCancellationRequested)
        {
            job.Status = RipJobStatus.Canceled;
            foreach (var t in job.Titles.Where(t => t.Status == RipJobStatus.Queued))
                t.Status = RipJobStatus.Canceled;
            job.CompletedAt = DateTimeOffset.UtcNow;
            await RecordAndAnnounceAsync(job);
            return;
        }

        job.Status = RipJobStatus.Running;
        job.StartedAt = DateTimeOffset.UtcNow;
        events?.Publish(RiparrEvents.ForJob(RiparrEventTypes.RipStarted, job, job.StartedAt.Value));
        var minLength = options.CurrentValue.MakeMkv.MinLengthSeconds;
        var anyFailed = false;
        var ejected = false;

        try
        {
            await WriteArtworkAsync(job, ct);

            var plan = PlanRip(job);
            if (plan is not null) logger.LogInformation("Rip plan for '{DiscName}': {Mode} ({Reason})", job.DiscName, plan.Mode, plan.Reason);
            if (plan is { Mode: RipMode.OnePass })
            {
                logger.LogInformation("Ripping {Count} titles of '{DiscName}' in one MakeMKV pass: {Reason}",
                    job.Titles.Count, job.DiscName, plan.Reason);
                job.OnePass = true;
                anyFailed = !await RipOnePassAsync(job, minLength, plan.SelectionRule, ct);
            }
            else
            {
                // A Riparr Agent that uploads each title while the next one rips hands back a finished rip before
                // its file is here: the file is collected in the background and the next title starts at once.
                var deferring = makeMkv.DefersOutput(job.DriveIndex);
                var arriving = new List<Task<bool>>();
                var ripping = true;
                foreach (var title in job.Titles)
                {
                    ct.ThrowIfCancellationRequested();
                    title.Status = RipJobStatus.Running;
                    try
                    {
                        // An agent's files land whole (uploaded as .part, renamed when complete), and earlier titles'
                        // may still be landing: nothing in staging is a stale partial then.
                        if (!deferring) ClearStalePartials(job.StagingDirectory);
                        await foreach (var progress in makeMkv
                            .RipTitleAsync(job.DriveIndex, title.TitleIndex, job.StagingDirectory, minLength,
                                title.SelectionRule, ct)
                            .WithCancellation(ct))
                        {
                            job.Progress = progress;
                        }

                        // Upload progress shows once nothing is ripping (MakeMKV's own progress wins until then).
                        if (makeMkv.WaitForOutputAsync(job.DriveIndex, title.TitleIndex, job.StagingDirectory,
                                p => { if (!ripping) job.Progress = p; }, ct) is { } upload)
                        {
                            arriving.Add(FinalizeArrivingAsync(job, title, upload));
                            continue;
                        }
                        await FinalizeTitleAsync(job.StagingDirectory, job.OutputDirectory, title);
                        title.Status = RipJobStatus.Completed;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        title.Status = RipJobStatus.Failed;
                        title.Error = ex.Message;
                        anyFailed = true;
                        logger.LogError(ex, "Rip failed for title {TitleIndex} of disc '{DiscName}'", title.TitleIndex, job.DiscName);
                    }
                }
                ripping = false;

                if (arriving.Count > 0)
                {
                    // Until the agent's next bytes arrive (it sends one file at a time, so this disc's may wait
                    // behind another's), say so rather than leave MakeMKV's last "100%" looking stuck.
                    if (arriving.Any(a => !a.IsCompleted))
                        job.Progress = new RipProgress(0, job.Progress?.OverallPercent ?? 100,
                            "Waiting for the agent to upload", "Waiting to upload");
                    // Every title has been read: the disc can come out and the next one go in and rip while the
                    // last files upload. A failed title keeps the disc in, as below, for "Retry failed".
                    if (!anyFailed)
                    {
                        await TryEjectAsync(job.DriveIndex);
                        ejected = true;
                        job.DiscReleased = true;
                        driveFree.TrySetResult();
                    }
                    if ((await Task.WhenAll(arriving)).Contains(false)) anyFailed = true;
                }
            }

            job.Status = anyFailed ? RipJobStatus.Failed : RipJobStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            job.Status = RipJobStatus.Canceled;
            // Normalize the in-flight/queued titles so a half-ripped disc doesn't persist as "Ripping"
            // forever (a re-scan preserves the old RipStatus, so nothing else would ever reset it).
            foreach (var t in job.Titles.Where(t => t.Status is RipJobStatus.Running or RipJobStatus.Queued))
                t.Status = RipJobStatus.Canceled;
            logger.LogInformation("Rip job for disc '{DiscName}' canceled", job.DiscName);
        }
        catch (Exception ex)
        {
            // Outside any one title's rip (planning, staging, an agent hand-off): fail the job like a failed
            // title would, so it's recorded, the disc stays in for "Retry failed" and the drive's queue moves on.
            FailUnfinished(job, ex);
            logger.LogError(ex, "Rip job for disc '{DiscName}' failed", job.DiscName);
        }

        TryCleanupStaging(job);
        job.CompletedAt = DateTimeOffset.UtcNow;
        await RecordAndAnnounceAsync(job);

        // Keep the disc in on failure so "Retry failed" from the Rips page can re-rip it.
        if (job.Status is RipJobStatus.Completed or RipJobStatus.Canceled && !ejected)
            await TryEjectAsync(job.DriveIndex);

        // Identify rips get contact sheets for naming, and a check for titles holding several episodes. Off
        // the drive's queue (the next disc can start ripping) and best-effort: the services never throw, and
        // a rip never waits on or fails by them.
        var sheetsWanted = contactSheets is not null && options.CurrentValue.Features.ContactSheets;
        var splitsWanted = episodeSplits is { Enabled: true };
        if (job.IdentifyMode && job.ReleaseId is Guid releaseId && (sheetsWanted || splitsWanted)
            && job.Titles.Any(t => t.Status == RipJobStatus.Completed))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (sheetsWanted) await contactSheets!.GenerateAsync(releaseId);
                    // Before naming: a split title's episodes are named part by part. The AI only looks at
                    // the marks when the user opted into automatic suggestions (frames leave the machine).
                    if (splitsWanted) await episodeSplits!.DetectAsync(releaseId, askAi: options.CurrentValue.Ai.AutoSuggest);
                    // Opt-in only (AI enabled + automatic suggestions): name this disc's titles straight away.
                    if (sheetsWanted && aiIdentify is not null) await aiIdentify.AutoSuggestAsync(releaseId, job.DiscNumber);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Post-rip evidence step failed for release {ReleaseId}", releaseId);
                }
            });
        }
    }

    // A title whose rip finished on an agent while its file was still uploading: finalize it once it's here.
    // False when it didn't arrive; a cancel propagates (the job is canceled).
    private async Task<bool> FinalizeArrivingAsync(RipJob job, RipJobTitle title, Task<string> upload)
    {
        try
        {
            var file = await upload;
            await FinalizeFileAsync(new FileInfo(file), job.OutputDirectory, title);
            title.Status = RipJobStatus.Completed;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            title.Status = RipJobStatus.Failed;
            title.Error = ex.Message;
            logger.LogError(ex, "Title {TitleIndex} of disc '{DiscName}' didn't arrive", title.TitleIndex, job.DiscName);
            return false;
        }
    }

    // One makemkvcon run per title rescans the disc each time; one "all" run scans once but also reads the
    // titles nobody picked. RipBatchPlanner decides from the timed scan, the titles' sizes and free space.
    private RipPlan? PlanRip(RipJob job)
    {
        if (!options.CurrentValue.Features.OnePassRipping || !makeMkv.SupportsRipAllFor(job.DriveIndex) || job.DiscInfo is not { } disc)
            return null;
        return RipBatchPlanner.Plan(
            disc.Titles,
            job.Titles.Select(t => t.TitleIndex).ToList(),
            job.Titles.ToDictionary(t => t.TitleIndex, t => t.SelectionRule),
            disc.ScanSeconds,
            DiskSpace.FreeBytes(job.OutputDirectory));
    }

    // Rip every title in one run, keep the selected ones (MakeMKV names files "..._tNN.mkv" by title number,
    // the same numbering as the scan since the min length matches) and leave the rest for staging cleanup.
    // Returns false when any selected title didn't come out.
    private async Task<bool> RipOnePassAsync(RipJob job, int minLength, string? selectionRule, CancellationToken ct)
    {
        foreach (var t in job.Titles) t.Status = RipJobStatus.Running;
        ClearStalePartials(job.StagingDirectory);
        try
        {
            var lastCheck = DateTime.MinValue;
            await foreach (var progress in makeMkv
                .RipAllAsync(job.DriveIndex, job.StagingDirectory, minLength, selectionRule, ct)
                .WithCancellation(ct))
            {
                job.Progress = progress;
                if (DateTime.UtcNow - lastCheck > TimeSpan.FromSeconds(2))
                {
                    lastCheck = DateTime.UtcNow;
                    await FinalizeFinishedOnePassTitlesAsync(job);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "One-pass rip failed for disc '{DiscName}'", job.DiscName);
            foreach (var t in job.Titles.Where(t => t.Status != RipJobStatus.Completed))
            {
                t.Status = RipJobStatus.Failed;
                t.Error = ex.Message;
            }
            return false;
        }

        var outputs = OnePassOutputs(job.StagingDirectory);

        var allOk = true;
        foreach (var title in job.Titles)
        {
            if (title.Status == RipJobStatus.Completed) continue; // finalized mid-pass
            if (outputs.TryGetValue(title.TitleIndex, out var file))
            {
                try
                {
                    await FinalizeFileAsync(file, job.OutputDirectory, title);
                    title.Status = RipJobStatus.Completed;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    title.Error = ex.Message;
                }
            }
            else
            {
                title.Error = "MakeMKV didn't write this title.";
            }
            title.Status = RipJobStatus.Failed;
            allOk = false;
        }
        return allOk;
    }

    // MakeMKV saves a one-pass rip's titles one after another in title order, so once a higher-numbered
    // file shows up every lower-numbered one is closed. Move those out now so the Rips view shows each
    // title complete as it lands, not all at once when the whole pass ends. Anything that can't be moved
    // yet is left for the end-of-pass sweep.
    private async Task FinalizeFinishedOnePassTitlesAsync(RipJob job)
    {
        if (!Directory.Exists(job.StagingDirectory)) return;
        var outputs = OnePassOutputs(job.StagingDirectory);
        if (outputs.Count == 0) return;
        var writing = outputs.Keys.Max();

        foreach (var title in job.Titles)
        {
            if (title.Status != RipJobStatus.Running || title.TitleIndex >= writing) continue;
            if (!outputs.TryGetValue(title.TitleIndex, out var file)) continue;
            try
            {
                await FinalizeFileAsync(file, job.OutputDirectory, title);
                title.Status = RipJobStatus.Completed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Title {TitleIndex} not movable yet; retrying after the pass", title.TitleIndex);
            }
        }
    }

    // A one-pass run's files in staging, keyed by the title number in MakeMKV's "..._tNN.mkv" name.
    private static Dictionary<int, FileInfo> OnePassOutputs(string stagingDir) =>
        new DirectoryInfo(stagingDir).GetFiles("*.mkv")
            .Select(f => (File: f, Match: TitleSuffix().Match(f.Name)))
            .Where(x => x.Match.Success)
            .GroupBy(x => int.Parse(x.Match.Groups[1].Value))
            .ToDictionary(g => g.Key, g => g.First().File);

    [System.Text.RegularExpressions.GeneratedRegex(@"_t(\d+)\.mkv$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TitleSuffix();

    // Best-effort: anything left in staging is a canceled/failed partial - worthless.
    private void TryCleanupStaging(RipJob job)
    {
        try
        {
            if (Directory.Exists(job.StagingDirectory))
                Directory.Delete(job.StagingDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove staging folder {Staging}", job.StagingDirectory);
        }
    }

    // A completed title's file is moved out of staging right away, so any .mkv still there is the partial
    // of an earlier title that failed. Remove it before the next rip so FinalizeTitleAsync can't mistake it
    // for this title's output (e.g. when MakeMKV exits 0 without writing a file).
    private void ClearStalePartials(string stagingDir)
    {
        if (!Directory.Exists(stagingDir)) return;
        foreach (var partial in Directory.EnumerateFiles(stagingDir, "*.mkv"))
        {
            try
            {
                File.Delete(partial);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove stale partial {File}", partial);
            }
        }
    }

    // Write the finished rip's per-title outcomes back onto the persistent Release so it survives a restart
    // and the UI views reflect what ripped (best-effort; never fails the rip).
    // Write the outcome onto the release, then tell status-API listeners: the job's terminal event, and
    // release_completed when this disc was the last one a multi-disc release needed.
    private async Task RecordAndAnnounceAsync(RipJob job)
    {
        var wasRipped = events is not null && await ReleaseStatusAsync(job) == ReleaseStatus.Ripped;
        await RecordReleaseAsync(job);
        if (events is null) return;

        var now = job.CompletedAt ?? DateTimeOffset.UtcNow;
        events.Publish(RiparrEvents.ForJob(RiparrEvents.TerminalType(job.Status), job, now));

        if (job.Status != RipJobStatus.Completed || wasRipped || job.ReleaseId is not Guid releaseId) return;
        try
        {
            var release = await releases.GetAsync(releaseId);
            if (release is not { Status: ReleaseStatus.Ripped } || release.DiscCount < 2) return;
            var e = new RiparrEvent(RiparrEventTypes.ReleaseCompleted, now);
            e.Data["releaseId"] = release.Id;
            e.Data["release"] = StatusComposer.ReleaseName(job);
            e.Data["discCount"] = release.DiscCount;
            e.Data["coverUrl"] = CoverUrls.ForApi(release.CoverUrl ?? job.CoverUrl);
            events.Publish(e);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check release completion for disc '{DiscName}'", job.DiscName);
        }
    }

    private async Task<ReleaseStatus?> ReleaseStatusAsync(RipJob job)
    {
        if (job.ReleaseId is not Guid id) return null;
        try { return (await releases.GetAsync(id))?.Status; }
        catch { return null; }
    }

    private async Task RecordReleaseAsync(RipJob job)
    {
        if (job.ReleaseId is not Guid releaseId) return;
        try
        {
            // Atomic read-modify-write: apply just this rip's outcomes onto the freshest release copy so a
            // concurrent SessionState write (enqueue next disc, log upload, page Save) can't erase them.
            await releases.UpdateAsync(releaseId, r =>
                r.ApplyRipResults(job.DiscInfo?.ContentHash, job.OutputDirectory, job.Titles, job.DiscNumber));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record release result for disc '{DiscName}'", job.DiscName);
        }
    }

    // Move MakeMKV's freshly-written title*.mkv from this job's private staging folder to the
    // resolved Plex name (collision-safe), after waiting for the file to be unlocked. Staging holds
    // at most one mkv at a time (moved per-title), and only this job writes there - so parallel
    // jobs sharing a final folder can't grab each other's output.
    private async Task FinalizeTitleAsync(string stagingDir, string finalDir, RipJobTitle title)
    {
        var newest = new DirectoryInfo(stagingDir)
            .GetFiles("*.mkv")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();

        if (newest is null)
            throw new InvalidOperationException($"Rip finished but no .mkv file appeared in {stagingDir}.");

        await FinalizeFileAsync(newest, finalDir, title);
    }

    private async Task FinalizeFileAsync(FileInfo newest, string finalDir, RipJobTitle title)
    {
        // OutputFileName is a path relative to the media folder (e.g. "Season 01/Show - S01E01 - Title").
        var relative = title.OutputFileName.Replace('/', Path.DirectorySeparatorChar);
        var target = OutputPathBuilder.NonColliding(Path.Combine(finalDir, relative + ".mkv"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        if (!await FileUnlocker.WaitForUnlockAsync(newest.FullName))
            logger.LogWarning("Output file {File} still locked after waiting; attempting rename anyway.", newest.Name);

        File.Move(newest.FullName, target);
        title.OutputPath = target;
        logger.LogInformation("Renamed '{Old}' -> '{New}'", newest.Name, Path.GetFileName(target));
    }

    // Disc metadata (raw log + parsed structure) lives on the persistent Release now, not on disk. Only the
    // cover art is written beside the rip (Plex/Jellyfin poster convention).
    private async Task WriteArtworkAsync(RipJob job, CancellationToken ct)
    {
        try
        {
            await TryDownloadCoverAsync(job, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write cover art for disc '{DiscName}'", job.DiscName);
        }
    }

    private async Task TryDownloadCoverAsync(RipJob job, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(job.CoverUrl) || options.CurrentValue.Output.SkipCoverImageCopy) return;
        var path = Path.Combine(job.OutputDirectory, "front.jpg");
        if (File.Exists(path)) return;

        try
        {
            // A cover Riparr holds (a stored photo, or an older inline data: image) is copied; http(s) covers
            // (Amazon/DiscDB) are downloaded.
            byte[]? bytes = covers is not null ? await covers.ReadAsync(job.CoverUrl, ct) : null;
            if (bytes is null && DataUri.TryDecodeBase64(job.CoverUrl, out var inline))
            {
                bytes = inline;
            }
            else if (bytes is null)
            {
                if (!job.CoverUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
                using var client = httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(30);
                bytes = await client.GetByteArrayAsync(job.CoverUrl, ct);
            }
            await File.WriteAllBytesAsync(path, bytes, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to download cover art for disc '{DiscName}'", job.DiscName);
        }
    }

    private async Task TryEjectAsync(int driveIndex)
    {
        try
        {
            await drives.EjectAsync(driveIndex);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to eject drive {DriveIndex}", driveIndex);
        }
    }
}
