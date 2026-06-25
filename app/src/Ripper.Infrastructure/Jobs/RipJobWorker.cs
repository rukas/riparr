using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Jobs;

/// <summary>
/// Background service that dequeues rip jobs serially (a single optical drive) and rips each
/// selected title via <see cref="IMakeMkvClient"/>, updating the job's progress and status. The
/// actual MakeMKV rip + post-rip rename/metadata is fleshed out in Session 11; this worker owns the
/// dequeue loop and per-title status bookkeeping.
/// </summary>
public sealed class RipJobWorker(
    IRipJobQueue queue,
    IRipJobStore store,
    IMakeMkvClient makeMkv,
    IOptions<RipperOptions> options,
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

            await ProcessJobAsync(job, stoppingToken);
        }
    }

    private async Task ProcessJobAsync(RipJob job, CancellationToken ct)
    {
        store.Add(job); // ensure it's tracked even if enqueued without storing
        job.Status = RipJobStatus.Running;
        var minLength = options.Value.MakeMkv.MinLengthSeconds;
        var anyFailed = false;

        try
        {
            foreach (var title in job.Titles)
            {
                ct.ThrowIfCancellationRequested();
                title.Status = RipJobStatus.Running;
                try
                {
                    await foreach (var progress in makeMkv
                        .RipTitleAsync(job.DriveIndex, title.TitleIndex, job.OutputDirectory, minLength, ct)
                        .WithCancellation(ct))
                    {
                        job.Progress = progress;
                    }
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
            logger.LogInformation("Rip job for disc '{DiscName}' canceled", job.DiscName);
        }
    }
}
