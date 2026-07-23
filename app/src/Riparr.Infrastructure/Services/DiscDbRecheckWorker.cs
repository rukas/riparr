using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Interval scheduler for <see cref="DiscDbRecheckService"/>: a short startup delay (let the app
/// settle, don't race first paint with network calls), then a re-check every
/// <see cref="DiscDbOptions.RecheckIntervalHours"/>. Options are re-read each cycle so an interval or
/// enable/disable change from /settings applies without a restart. The service itself no-ops when
/// disabled or when there's nothing unidentified to check, so an idle cycle costs zero HTTP calls.
/// </summary>
public sealed class DiscDbRecheckWorker(
    DiscDbRecheckService recheck,
    ContributionImportChecker importChecker,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<DiscDbRecheckWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await recheck.RefreshAsync(force: true, stoppingToken);
                    // Also refresh the review status of the user's own submitted contributions, so a
                    // contribution imported upstream stops reading "Submitted" even if no page is open.
                    await importChecker.RefreshAsync(force: true, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Scheduled DiscDB re-check failed; will retry next cycle");
                }

                var hours = Math.Max(1, options.CurrentValue.DiscDb.RecheckIntervalHours);
                await Task.Delay(TimeSpan.FromHours(hours), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
