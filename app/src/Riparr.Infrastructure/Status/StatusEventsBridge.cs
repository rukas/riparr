using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Status;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Turns drive-board changes into status-API events (disc inserted, scan ready, drive stuck, …) by diffing
/// each new board against the last, watches library free space for the <c>disk_space_low</c> event, and
/// reports release background work starting and finishing (<c>task_started</c> / <c>task_finished</c>).
/// Rip-job events come straight from <see cref="Jobs.RipJobWorker"/>.
/// </summary>
public sealed class StatusEventsBridge(
    DriveMonitor monitor,
    RiparrEventHub hub,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<StatusEventsBridge> logger,
    IEnumerable<IReleaseTaskSource>? taskSources = null,
    IReleaseStore? releases = null) : BackgroundService
{
    private readonly IReadOnlyList<IReleaseTaskSource> _taskSources = taskSources?.ToList() ?? [];
    private readonly List<(IReleaseTaskSource Source, Action<Guid> Handler)> _taskHandlers = [];
    // Running tasks by (kind, release), with when each started (for the finished event's duration).
    private readonly Dictionary<(string Kind, Guid Release), DateTimeOffset> _runningTasks = [];
    // Task events are published in order from one chain: each needs the release's name, an async lookup.
    private Task _taskChain = Task.CompletedTask;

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
        foreach (var source in _taskSources)
        {
            lock (_lock)
                foreach (var id in source.RunningTasks.Keys)
                    _runningTasks[(source.TaskKind, id)] = DateTimeOffset.UtcNow;
            Action<Guid> handler = id => OnTaskChanged(source, id);
            source.Changed += handler;
            _taskHandlers.Add((source, handler));
        }
        // The first pass is the baseline: a library already low at startup isn't news.
        CheckDiskSpace(announce: false);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        monitor.Changed -= OnBoardChanged;
        // The host can be stopped twice at once (the web tests' host is): each handler is taken off once.
        List<(IReleaseTaskSource Source, Action<Guid> Handler)> handlers;
        lock (_lock)
        {
            handlers = [.. _taskHandlers];
            _taskHandlers.Clear();
        }
        foreach (var (source, handler) in handlers) source.Changed -= handler;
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

    /// <summary>A release's background work started, progressed or finished. Public so tests can drive it.</summary>
    public void OnTaskChanged(IReleaseTaskSource source, Guid releaseId)
    {
        try
        {
            var running = source.RunningTasks.ContainsKey(releaseId);
            var key = (source.TaskKind, releaseId);
            var now = DateTimeOffset.UtcNow;
            string? type = null;
            DateTimeOffset started = now;
            lock (_lock)
            {
                if (running && _runningTasks.TryAdd(key, now))
                    type = RiparrEventTypes.TaskStarted;
                else if (!running && _runningTasks.Remove(key, out started))
                    type = RiparrEventTypes.TaskFinished;

                if (type is null)
                {
                    // Progress only: the status changes, nothing worth an event.
                    hub.MarkChanged();
                    return;
                }
                var kind = source.TaskKind;
                var eventType = type;
                var duration = type == RiparrEventTypes.TaskFinished ? (int?)Math.Round((now - started).TotalSeconds) : null;
                _taskChain = _taskChain.ContinueWith(
                    _ => PublishTaskAsync(eventType, kind, releaseId, now, duration),
                    TaskScheduler.Default).Unwrap();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish a release task event");
        }
    }

    private async Task PublishTaskAsync(string type, string kind, Guid releaseId, DateTimeOffset at, int? durationSeconds)
    {
        try
        {
            var release = releases is null ? null : await releases.GetAsync(releaseId);
            var e = new RiparrEvent(type, at);
            e.Data["releaseId"] = releaseId;
            e.Data["release"] = release is null ? null : StatusComposer.DisplayName(release);
            e.Data["kind"] = kind;
            if (durationSeconds is not null) e.Data["durationSeconds"] = durationSeconds;
            hub.Publish(e);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish {Type} for release {ReleaseId}", type, releaseId);
        }
    }

    /// <summary>Waits for task events still being published (tests).</summary>
    public Task FlushTaskEventsAsync()
    {
        lock (_lock) return _taskChain;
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
