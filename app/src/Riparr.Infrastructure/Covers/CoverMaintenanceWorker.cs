using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Covers;

/// <summary>
/// Start-up housekeeping for cover photos. Moves covers uploaded before covers were files — inline
/// <c>data:</c> images on the release row, megabytes each, which also rode along in every status API
/// response — into the cover store, and deletes the cover folders of releases that no longer exist.
/// </summary>
public sealed class CoverMaintenanceWorker(
    IReleaseStore releases,
    ICoverStore covers,
    ILogger<CoverMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cover housekeeping failed");
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var all = await releases.GetAllAsync(ct);

        foreach (var release in all)
        {
            foreach (var side in new[] { CoverSide.Front, CoverSide.Back })
            {
                var value = side == CoverSide.Front ? release.CoverUrl : release.BackCoverUrl;
                if (value is null || !value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                if (await covers.ReadAsync(value, ct) is not { } bytes) continue;
                try
                {
                    using var stream = new MemoryStream(bytes);
                    var url = await covers.SaveAsync(release.Id, side, stream, ct);
                    await releases.UpdateAsync(release.Id, r =>
                    {
                        // Only if it's still the same inline image — never undo a newer edit.
                        if (side == CoverSide.Front && r.CoverUrl == value) r.CoverUrl = url;
                        if (side == CoverSide.Back && r.BackCoverUrl == value) r.BackCoverUrl = url;
                    }, ct);
                    logger.LogInformation("Moved the {Side} cover of {Release} into the cover store", side, release.DisplayName);
                }
                catch (InvalidDataException)
                {
                    logger.LogWarning("The {Side} cover of {Release} isn't a readable image; left as is", side, release.DisplayName);
                }
            }
        }

        var known = all.Select(r => r.Id).ToHashSet();
        foreach (var id in covers.ListReleases().Where(id => !known.Contains(id)))
            covers.DeleteAll(id);
    }
}
