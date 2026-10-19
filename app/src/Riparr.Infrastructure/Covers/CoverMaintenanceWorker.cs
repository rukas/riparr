using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Covers;

/// <summary>
/// Start-up housekeeping for cover photos. Moves covers uploaded before covers were files — inline
/// <c>data:</c> images on the release row, megabytes each, which also rode along in every status API
/// response — into the cover store, and deletes stored photos nothing points at any more: the folders of
/// releases that no longer exist, and a photo its release has since replaced (e.g. by TheDiscDB's cover when
/// the release was identified).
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

        // Re-read: the loop above may have pointed releases at newly stored files.
        var current = (await releases.GetAllAsync(ct)).ToDictionary(r => r.Id);
        foreach (var id in covers.ListReleases())
        {
            if (!current.TryGetValue(id, out var release))
            {
                covers.DeleteAll(id);
                continue;
            }
            foreach (var side in new[] { CoverSide.Front, CoverSide.Back })
            {
                var value = side == CoverSide.Front ? release.CoverUrl : release.BackCoverUrl;
                var inUse = CoverUrls.TryParseLocal(value, out var owner, out var usedSide) && owner == id && usedSide == side;
                if (!inUse) covers.Delete(id, side);
            }
        }
    }
}
