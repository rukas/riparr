using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Drives <see cref="DriveMonitor.PollOnceAsync"/> on the configured interval
/// (<c>Riparr:Monitor:PollSeconds</c>) so disc insertion/removal is noticed within seconds of the
/// tray closing. The poll itself is cheap (a drive enumeration, no disc reads), and the monitor
/// spawns any actual disc work on its own tasks, so a slow scan never delays detection on the
/// other drives.
/// </summary>
public sealed class DriveMonitorWorker(
    DriveMonitor monitor,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<DriveMonitorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Enabled=false only stops this background polling - the scan page still polls
                    // the monitor while someone is looking at it.
                    if (options.CurrentValue.Monitor.Enabled)
                        await monitor.PollOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Drive poll failed; will retry next cycle");
                }

                var seconds = Math.Max(1, options.CurrentValue.Monitor.PollSeconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
