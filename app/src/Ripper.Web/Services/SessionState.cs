using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;
using Ripper.Core.Util;
using Ripper.Infrastructure.Jobs;
using Ripper.Infrastructure.Services;

namespace Ripper.Web.Services;

/// <summary>
/// Circuit-scoped state for the disc scan/rip flow. Because it's scoped (per Blazor circuit, not per
/// component), an in-progress scan or rip survives navigating between pages (Scan ↔ Jobs) instead of
/// being lost when a page component is disposed. Pages subscribe to <see cref="Changed"/> to re-render.
/// </summary>
public sealed class SessionState : IDisposable
{
    public enum Phase { Idle, Scanning, Review, Error, Ripping }

    private readonly ScanService _scanner;
    private readonly IRipJobQueue _queue;
    private readonly IRipJobStore _store;
    private readonly IOptionsMonitor<RipperOptions> _options;
    private Timer? _pollTimer;

    public SessionState(ScanService scanner, IRipJobQueue queue, IRipJobStore store, IOptionsMonitor<RipperOptions> options)
    {
        _scanner = scanner;
        _queue = queue;
        _store = store;
        _options = options;
    }

    // Resolved fresh each enqueue so a Settings change to the output path applies without a restart.
    private string OutputBase => Path.GetFullPath(_options.CurrentValue.Output.BasePath);

    public Phase Current { get; private set; } = Phase.Idle;
    public int DriveIndex { get; set; }
    public string Upc { get; set; } = "";
    public ScanResult? Result { get; private set; }
    public string? Error { get; private set; }
    public Dictionary<int, bool> Keep { get; } = [];

    /// <summary>Per-title editable destination path (relative to the media folder), seeded from the
    /// naming template and overridable in the Review grid before ripping.</summary>
    public Dictionary<int, string> NameOverride { get; } = [];

    public RipJob? CurrentJob { get; private set; }

    public event Action? Changed;

    private void Notify() => Changed?.Invoke();

    /// <summary>Kick off a scan (fire-and-forget) so it isn't tied to the calling component's lifetime.</summary>
    public void BeginScan()
    {
        if (Current == Phase.Scanning) return;
        Current = Phase.Scanning;
        Error = null;
        Result = null;
        Notify();
        _ = RunScanAsync(DriveIndex, Upc?.Trim() ?? "");
    }

    private async Task RunScanAsync(int driveIndex, string upc)
    {
        try
        {
            var result = await _scanner.ScanAsync(driveIndex, upc);
            Result = result;
            Keep.Clear();
            NameOverride.Clear();
            foreach (var t in result.Titles)
            {
                Keep[t.LocalIndex] = t.SuggestedKeep;
                NameOverride[t.LocalIndex] = t.ResolvedName ?? $"Title_{t.LocalIndex:00}";
            }
            Current = Phase.Review;
        }
        catch (Exception ex)
        {
            Error = ErrorHintProvider.GetHint(ex) ?? ex.Message;
            Current = Phase.Error;
        }
        Notify();
    }

    public Task RipSelectedAsync() =>
        Result is null
            ? Task.CompletedTask
            : EnqueueAsync(Result.Titles.Where(t => Keep.GetValueOrDefault(t.LocalIndex)).Select(t => t.LocalIndex));

    public Task RetryFailedAsync() =>
        CurrentJob is null
            ? Task.CompletedTask
            : EnqueueAsync(CurrentJob.Titles.Where(t => t.Status == RipJobStatus.Failed).Select(t => t.TitleIndex));

    private async Task EnqueueAsync(IEnumerable<int> titleIndices)
    {
        if (Result is null) return;
        CurrentJob = RipJobFactory.Create(Result, DriveIndex, titleIndices, OutputBase, NameOverride);
        _store.Add(CurrentJob);
        await _queue.EnqueueAsync(CurrentJob);
        Current = Phase.Ripping;
        StartPolling();
        Notify();
    }

    public void CancelJob() => CurrentJob?.Cancellation.Cancel();

    public void Reset()
    {
        StopPolling();
        Result = null;
        Error = null;
        CurrentJob = null;
        Current = Phase.Idle;
        Notify();
    }

    /// <summary>Continue a multi-disc release: keep the UPC (so the singleton release cache is reused with
    /// no re-lookup) and immediately re-scan the freshly inserted disc — no return trip through the form.</summary>
    public void ScanNextDisc()
    {
        StopPolling();
        CurrentJob = null;
        BeginScan(); // clears Result/Error, enters Scanning, re-scans with the retained Upc
    }

    /// <summary>Start fresh for an unrelated disc: clear the UPC so the user is prompted for the new barcode.</summary>
    public void ScanAnother()
    {
        Upc = "";
        Reset();
    }

    // How long after a rip finishes we still re-surface its done screen on a fresh circuit.
    private static readonly TimeSpan RecentJobWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Blazor circuits (and this scoped state) are torn down on disconnect, but rips run in an app-wide
    /// background worker and land in the singleton job store. After a reconnect during a long rip the page
    /// would otherwise drop to the blank scan form. Re-attach to the newest job that's still running — or,
    /// for a multi-disc set, just finished — so progress and the "Scan next disc" prompt come back.
    /// </summary>
    public void TryAttachLatestJob()
    {
        if (Current != Phase.Idle || CurrentJob is not null) return;

        var latest = _store.GetAll().FirstOrDefault();
        if (latest is null) return;

        var active = latest.Status is RipJobStatus.Queued or RipJobStatus.Running;
        // Only resurface a *finished* job for multi-disc sets (where there's a next disc to prompt for);
        // a finished single-disc rip should just leave the user on a clean scan form.
        var recentMultiDisc = !active
            && latest.DiscCount > 1
            && latest.CompletedAt is { } done
            && DateTimeOffset.UtcNow - done < RecentJobWindow;

        if (!active && !recentMultiDisc) return;

        CurrentJob = latest;
        Result = null; // the resolved-release context is gone after a reconnect; the job carries what the view needs
        Current = Phase.Ripping;
        if (active) StartPolling();
        Notify();
    }

    // Poll the job (whose Progress the worker mutates) and notify subscribers until it's terminal.
    private void StartPolling()
    {
        StopPolling();
        _pollTimer = new Timer(_ =>
        {
            Notify();
            if (CurrentJob is null || CurrentJob.Status is not (RipJobStatus.Queued or RipJobStatus.Running))
                StopPolling();
        }, null, 500, 500);
    }

    private void StopPolling()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
    }

    public void Dispose() => StopPolling();
}
