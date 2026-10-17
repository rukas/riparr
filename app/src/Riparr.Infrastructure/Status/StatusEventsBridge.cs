using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Status;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Turns drive-board changes into status-API events (disc inserted, scan ready, drive stuck, …) by diffing
/// each new board against the last, and watches library free space for the <c>disk_space_low</c> event.
/// Rip-job events come straight from <see cref="Jobs.RipJobWorker"/>.
/// </summary>
public sealed class StatusEventsBridge(
    DriveMonitor monitor,
    RiparrEventHub hub,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<StatusEventsBridge> logger) : BackgroundService
{
    private static readonly TimeSpan DiskCheckInterval = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private IReadOnlyList<DriveStatus> _board = [];
    private readonly HashSet<string> _lowLibraries = [];

    // Subscribed here rather than in ExecuteAsync, which .NET runs on a background thread: board changes
    // between host start and that thread getting going would otherwise be missed.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lock) _board = monitor.GetStatuses();
        monitor.Changed += OnBoardChanged;
        // The first pass is the baseline: a library already low at startup isn't news.
        CheckDiskSpace(announce: false);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        monitor.Changed -= OnBoardChanged;
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(DiskCheckInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                CheckDiskSpace(announce: true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Diff the board and publish what changed. Public so tests can drive it without the host loop.</summary>
    public void OnBoardChanged()
    {
        try
        {
            IReadOnlyList<RiparrEvent> events;
            lock (_lock)
            {
                var current = monitor.GetStatuses();
                events = RiparrEvents.ForDrives(_board, current, DateTimeOffset.UtcNow);
                _board = current;
            }
            foreach (var e in events) hub.Publish(e);
            if (events.Count == 0) hub.MarkChanged();
        }
        catch (Exception ex)
        {
            // Raised from the monitor's own code path: never let a status listener break it.
            logger.LogWarning(ex, "Failed to publish drive status events");
        }
    }

    private void CheckDiskSpace(bool announce)
    {
        try
        {
            foreach (var lib in StatusSnapshotService.Libraries(options.CurrentValue))
            {
                bool newlyLow;
                lock (_lock)
                {
                    if (!lib.Low)
                    {
                        _lowLibraries.Remove(lib.Name);
                        continue;
                    }
                    newlyLow = _lowLibraries.Add(lib.Name);
                }
                if (!newlyLow || !announce) continue;

                var e = new RiparrEvent(RiparrEventTypes.DiskSpaceLow, DateTimeOffset.UtcNow);
                e.Data["library"] = lib.Name;
                e.Data["path"] = lib.Path;
                e.Data["freeBytes"] = lib.FreeBytes;
                e.Data["minFreeBytes"] = lib.MinFreeBytes;
                hub.Publish(e);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check library free space");
        }
    }
}
