using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Io;

namespace Riparr.Infrastructure.Jobs;

/// <summary>
/// Background service that dequeues rip jobs serially (a single optical drive) and, for each job,
/// writes the metadata files, rips each selected title via <see cref="IMakeMkvClient"/> (renaming
/// MakeMKV's <c>title*.mkv</c> output to the resolved Plex name with file-unlock polling), then
/// ejects. Ports the rip half of <c>Invoke-DiscRip</c> / <c>Invoke-MakeMKVRip</c> (Rip-Disc.ps1).
/// </summary>
public sealed class RipJobWorker(
    IRipJobQueue queue,
    IRipJobStore store,
    IReleaseStore releases,
    IMakeMkvClient makeMkv,
    IDriveService drives,
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<RipJobWorker> logger) : BackgroundService
{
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

            // Link app-shutdown with the job's own cancellation (the UI Cancel button).
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
            await ProcessJobAsync(job, linked.Token);
        }
    }

    private async Task ProcessJobAsync(RipJob job, CancellationToken ct)
    {
        store.Add(job); // ensure it's tracked even if enqueued without storing
        job.Status = RipJobStatus.Running;
        var minLength = options.CurrentValue.MakeMkv.MinLengthSeconds;
        var anyFailed = false;

        try
        {
            await WriteArtworkAsync(job, ct);

            foreach (var title in job.Titles)
            {
                ct.ThrowIfCancellationRequested();
                title.Status = RipJobStatus.Running;
                try
                {
                    await foreach (var progress in makeMkv
                        .RipTitleAsync(job.DriveIndex, title.TitleIndex, job.OutputDirectory, minLength,
                            title.SelectionRule, ct)
                        .WithCancellation(ct))
                    {
                        job.Progress = progress;
                    }

                    await FinalizeTitleAsync(job.OutputDirectory, title);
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

        job.CompletedAt = DateTimeOffset.UtcNow;
        await RecordReleaseAsync(job);
        await TryEjectAsync(job.DriveIndex);
    }

    // Write the finished rip's per-title outcomes back onto the persistent Release so it survives a restart
    // and the UI views reflect what ripped (best-effort; never fails the rip).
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

    // Rename MakeMKV's freshly-written title*.mkv to the resolved Plex name (collision-safe), after
    // waiting for the file to be unlocked. Port of the rename block in Invoke-MakeMKVRip.
    private async Task FinalizeTitleAsync(string outDir, RipJobTitle title)
    {
        var newest = new DirectoryInfo(outDir)
            .GetFiles("*.mkv")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();

        if (newest is null)
            throw new InvalidOperationException($"Rip finished but no .mkv file appeared in {outDir}.");

        // OutputFileName is a path relative to the media folder (e.g. "Season 01/Show - S01E01 - Title").
        var relative = title.OutputFileName.Replace('/', Path.DirectorySeparatorChar);
        var target = OutputPathBuilder.NonColliding(Path.Combine(outDir, relative + ".mkv"));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        if (!await FileUnlocker.WaitForUnlockAsync(newest.FullName))
            logger.LogWarning("Output file {File} still locked after waiting; attempting rename anyway.", newest.Name);

        File.Move(newest.FullName, target);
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
        if (string.IsNullOrEmpty(job.CoverUrl)) return;
        var path = Path.Combine(job.OutputDirectory, "front.jpg");
        if (File.Exists(path)) return;

        try
        {
            using var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            var bytes = await client.GetByteArrayAsync(job.CoverUrl, ct);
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
