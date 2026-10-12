using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Riparr.Infrastructure.Evidence;

/// <summary>Prunes evidence (contact sheets) of deleted or promoted releases at startup and hourly,
/// so every path that removes or promotes a release doesn't need its own cleanup hook.</summary>
public sealed class EvidenceJanitor(ContactSheetService sheets, ILogger<EvidenceJanitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                var removed = await sheets.PruneAsync(stoppingToken);
                if (removed > 0) logger.LogInformation("Removed evidence of {Count} promoted/deleted release(s)", removed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Evidence prune failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
