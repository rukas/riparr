using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Core.Parsing;
using Riparr.Core.Util;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Watches the optical drives for disc insertion and drives the per-drive pipeline the scan page's
/// drive board renders: detect → identify (content-hash lookup, seconds) → full MakeMKV scan
/// (minutes, auto when <c>Riparr:Monitor:AutoScan</c>) → a cached <see cref="ScanResult"/> ready to
/// adopt into a session for review. Singleton so every circuit sees the same board and a disc is
/// never scanned twice; <see cref="DriveMonitorWorker"/> drives <see cref="PollOnceAsync"/> on the
/// configured interval. Drives with an active rip are left alone, and scans are serialized per machine
/// (this server, or each Riparr Agent) so two insertions don't run two MakeMKV scans at once on one
/// machine, while a scan on an agent never holds up one on this server (rips continue unaffected, as before).
/// </summary>
public sealed class DriveMonitor(
    IDriveService drives,
    IDiscDbClient discDb,
    IRipJobStore jobs,
    IServiceScopeFactory scopes,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<DriveMonitor> logger,
    IDriveAliasStore? aliases = null,
    IDriveOrderStore? order = null)
{
    private readonly object _lock = new();
    // Serializes read-merge-write of the saved drive order, so two pages reordering at once don't lose a move.
    private readonly object _orderLock = new();
    private readonly Dictionary<int, Slot> _slots = [];
    // One scan at a time per machine (OpticalDrive.Source); created on first use.
    private readonly Dictionary<string, SemaphoreSlim> _scanGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Grace period between media appearing and the first read, so a still-settling tray
    /// doesn't produce a failed scan. Tests shorten it.</summary>
    public TimeSpan SettleDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a drive may go without answering before the board calls it stuck. A freshly
    /// inserted disc keeps Windows waiting on the drive while it spins up and mounts (several seconds, longer
    /// for a Blu-ray), which is not a stuck drive. Tests shorten it.</summary>
    public TimeSpan StuckAfter { get; set; } = TimeSpan.FromSeconds(30);

    private sealed class Slot
    {
        public required OpticalDrive Drive;
        public DriveDiscState State = DriveDiscState.NoDisc;
        // When the drive stopped answering (null while it answers), so a disc spinning up isn't called stuck.
        public DateTime? UnresponsiveSince;
        public string? MatchLabel;
        public ScanResult? Scan;
        // The disc's own (unidentified) scan while Scan holds a UPC match, so a cleared or corrected UPC
        // can fall back to it.
        public ScanResult? UnmatchedScan;

        // Scan holds the accepted title-layout suggestion (UnmatchedScan is the disc's own scan).
        public bool MatchedBySuggestion;
        public string? Error;
        // Why a scan found no titles (Error is its message), for the board's details and report link.
        public DiscScanFailure? ScanFailure;
        public CancellationTokenSource? Cts;
    }

    /// <summary>Raised on any board change (insertion, state advance, scan done, removal).</summary>
    public event Action? Changed;

    private void Notify() => Changed?.Invoke();

    /// <summary>
    /// The current drive board, in the user's saved order (see <see cref="MoveDrive"/>); drives without a
    /// saved place follow by drive index. The scan page's board and the status API both list it this way.
    /// </summary>
    public IReadOnlyList<DriveStatus> GetStatuses()
    {
        var names = aliases?.GetAll() ?? new Dictionary<string, string>();
        var saved = order?.GetOrder() ?? [];
        List<DriveStatus> board;
        lock (_lock)
        {
            board = _slots.Values
                .Select(s => new DriveStatus(
                    s.Drive.Index, s.Drive.Name, s.Drive.Description, s.State, s.MatchLabel, s.Scan, s.Error,
                    ScanFailure: s.ScanFailure,
                    MatchedByUpc: s.UnmatchedScan is not null && !s.MatchedBySuggestion,
                    MatchedBySuggestion: s.UnmatchedScan is not null && s.MatchedBySuggestion,
                    HardwareId: s.Drive.HardwareId,
                    Alias: s.Drive.HardwareId is { } id ? names.GetValueOrDefault(id) : null,
                    Hardware: s.Drive.Hardware,
                    Source: s.Drive.Source,
                    SourceName: s.Drive.SourceName))
                .ToList();
        }
        return DriveOrder.Sort(board, d => d.HardwareId, d => d.Index, saved);
    }

    /// <summary>
    /// Move the drive at <paramref name="driveIndex"/> to <paramref name="toPosition"/> on the board (0 =
    /// top; clamped). The order is saved by hardware id, so it survives restarts and replugging; drives
    /// that aren't plugged in keep their saved places. False when there's no order store, or the drive is
    /// gone or has no hardware id to key a place by. Raises <see cref="Changed"/> so every page re-sorts.
    /// </summary>
    public bool MoveDrive(int driveIndex, int toPosition)
    {
        if (order is null) return false;
        lock (_orderLock)
        {
            var board = GetStatuses();
            var from = board.ToList().FindIndex(d => d.Index == driveIndex);
            if (from < 0 || board[from].HardwareId is null) return false;

            var moved = DriveOrder.Move(board, from, toPosition);
            order.SetOrder(DriveOrder.Merge(order.GetOrder(), [.. moved.Select(d => d.HardwareId).OfType<string>()]));
        }
        Notify();
        return true;
    }

    /// <summary>
    /// Name the drive at <paramref name="driveIndex"/> (a null or blank alias clears it). The alias is
    /// stored against the drive's hardware id, so it follows the drive when its letter or node changes.
    /// False when the drive is gone or reported no hardware id to key it by.
    /// </summary>
    public bool SetAlias(int driveIndex, string? alias)
    {
        if (aliases is null) return false;
        string? hardwareId;
        lock (_lock) hardwareId = _slots.GetValueOrDefault(driveIndex)?.Drive.HardwareId;
        if (hardwareId is null) return false;
        aliases.Set(hardwareId, alias);
        Notify();
        return true;
    }

    /// <summary>
    /// One reconciliation pass: refresh the drive list, mark ripping drives, notice insertions and
    /// removals, and kick the pipeline for newly inserted discs. Cheap - no disc is read here; reads
    /// happen in the spawned pipeline tasks.
    /// </summary>
    public async Task PollOnceAsync(CancellationToken ct = default)
    {
        var list = await drives.ListDrivesAsync(ct);
        var busy = BusyDriveIndices();
        List<(Slot Slot, string? Upc)> toStart = [];
        var changed = false;

        lock (_lock)
        {
            // Drop slots whose drive is no longer listed, cancelling their work. (An unplugged drive still is,
            // marked disconnected; this is a removed agent's, or one with nothing to recognise it by.)
            foreach (var gone in _slots.Keys.Except(list.Select(d => d.Index)).ToList())
            {
                _slots[gone].Cts?.Cancel();
                _slots.Remove(gone);
                changed = true;
            }

            foreach (var drive in list)
            {
                if (!_slots.TryGetValue(drive.Index, out var slot))
                {
                    _slots[drive.Index] = slot = new Slot { Drive = drive };
                    changed = true;
                }
                else if (slot.Drive != drive)
                {
                    slot.Drive = drive;
                    changed = true;
                }

                if (drive.Offline || drive.Disconnected)
                {
                    // Its agent isn't connected, or it's unplugged: nothing can be done with the drive until it's back.
                    var away = drive.Offline ? DriveDiscState.Offline : DriveDiscState.Disconnected;
                    slot.UnresponsiveSince = null;
                    if (slot.State != away)
                    {
                        slot.Cts?.Cancel();
                        slot.State = away;
                        slot.MatchLabel = null;
                        slot.Scan = null;
                        slot.UnmatchedScan = null;
                        slot.Error = null;
                        slot.ScanFailure = null;
                        changed = true;
                    }
                    continue;
                }

                if (slot.State is DriveDiscState.Offline or DriveDiscState.Disconnected)
                {
                    // Back: start over as if the disc were just inserted.
                    slot.State = DriveDiscState.NoDisc;
                    changed = true;
                }

                if (!drive.Responding)
                {
                    // Riparr's own reads (a scan, a rip) can keep a drive busy for minutes: leave those be.
                    // Otherwise start nothing on it until it answers again, and once it has been silent past
                    // StuckAfter (not just spinning up a new disc), say it's stuck.
                    var now = DateTime.UtcNow;
                    slot.UnresponsiveSince ??= now;
                    if (slot.State is not (DriveDiscState.Reading or DriveDiscState.Scanning or DriveDiscState.Ripping or DriveDiscState.NotResponding)
                        && !busy.Contains(drive.Index)
                        && now - slot.UnresponsiveSince.Value >= StuckAfter)
                    {
                        slot.Cts?.Cancel();
                        slot.State = DriveDiscState.NotResponding;
                        changed = true;
                    }
                    continue;
                }

                slot.UnresponsiveSince = null;
                if (slot.State == DriveDiscState.NotResponding)
                {
                    // Answering again (disc ejected or finally read): start over as if it were just inserted.
                    slot.State = DriveDiscState.NoDisc;
                    slot.MatchLabel = null;
                    slot.Scan = null;
                    slot.UnmatchedScan = null;
                    slot.Error = null;
                    slot.ScanFailure = null;
                    changed = true;
                }

                if (busy.Contains(drive.Index))
                {
                    // A rip owns the drive: park the slot (keeping the scan it came from) and make
                    // sure no pipeline is poking the disc mid-rip.
                    if (slot.State != DriveDiscState.Ripping)
                    {
                        slot.Cts?.Cancel();
                        slot.State = DriveDiscState.Ripping;
                        changed = true;
                    }
                    continue;
                }

                if (!drive.HasMedia)
                {
                    if (slot.State != DriveDiscState.NoDisc)
                    {
                        slot.Cts?.Cancel();
                        slot.State = DriveDiscState.NoDisc;
                        slot.MatchLabel = null;
                        slot.Scan = null;
                        slot.UnmatchedScan = null;
                        slot.Error = null;
                        slot.ScanFailure = null;
                        changed = true;
                    }
                    continue;
                }

                switch (slot.State)
                {
                    case DriveDiscState.NoDisc:
                        // Insertion. (Also the startup case: a disc already sitting in the tray.)
                        toStart.Add((slot, null));
                        break;
                    case DriveDiscState.Ripping:
                        // Rip finished with the disc still in the tray: back to its scan if we have
                        // one, else treat it as a fresh insertion.
                        if (slot.Scan is not null) slot.State = DriveDiscState.Scanned;
                        else toStart.Add((slot, null));
                        changed = true;
                        break;
                }
            }

            foreach (var (slot, upc) in toStart) BeginPipelineLocked(slot, upc);
        }

        if (changed || toStart.Count > 0) Notify();
    }

    /// <summary>
    /// Manually (re)start a drive's pipeline: the board's "Scan disc" button when auto-scan is off, and
    /// "Retry" after a failure. Ignored when the drive is empty, ripping, or already mid-pipeline.
    /// </summary>
    public void RequestScan(int driveIndex, string? upc = null)
    {
        lock (_lock)
        {
            if (!_slots.TryGetValue(driveIndex, out var slot)) return;
            if (!slot.Drive.HasMedia || !slot.Drive.Responding || BusyDriveIndices().Contains(driveIndex)) return;
            if (slot.State is DriveDiscState.Reading or DriveDiscState.Scanning) return;
            BeginPipelineLocked(slot, upc, forceScan: true);
        }
        Notify();
    }

    /// <summary>
    /// Identify a scanned disc by the UPC typed on its card: TheDiscDB is queried by UPC and the cached
    /// scan is recomposed against the release, with no MakeMKV re-scan. A null UPC, or one TheDiscDB
    /// doesn't know, restores the disc's own scan. Returns whether the disc is now UPC-matched; a lookup
    /// overtaken by an eject or re-scan changes nothing.
    /// </summary>
    public async Task<bool> MatchUpcAsync(int driveIndex, string? upc, CancellationToken ct = default)
    {
        ScanResult? unmatched;
        lock (_lock)
        {
            if (!_slots.TryGetValue(driveIndex, out var slot) || slot.State != DriveDiscState.Scanned) return false;
            unmatched = slot.UnmatchedScan ?? (slot.Scan is { Identified: false } s ? s : null);
        }
        if (unmatched is null) return false;

        var matched = string.IsNullOrEmpty(upc)
            ? null
            : await ScanService.MatchByUpcAsync(unmatched, upc, discDb, options.CurrentValue, ct);

        lock (_lock)
        {
            if (ct.IsCancellationRequested
                || !_slots.TryGetValue(driveIndex, out var slot)
                || slot.State != DriveDiscState.Scanned
                || !ReferenceEquals(slot.UnmatchedScan ?? slot.Scan, unmatched))
                return false;

            slot.Scan = matched ?? unmatched;
            slot.UnmatchedScan = matched is null ? null : unmatched;
            slot.MatchedBySuggestion = false;
            slot.MatchLabel = matched is null ? null
                : matched.Year is { } y ? $"{matched.MediaTitle} ({y})" : matched.MediaTitle;
        }
        Notify();
        return matched is not null;
    }

    /// <summary>
    /// Accept a scanned disc's <see cref="MatchSuggestion"/> (TheDiscDB release it lines up with by its
    /// titles): the cached scan is recomposed against that release, no re-scan. Undone like a UPC match
    /// (<see cref="MatchUpcAsync"/> with no UPC restores the disc's own scan). Returns the matched scan.
    /// </summary>
    public ScanResult? UseSuggestion(int driveIndex)
    {
        ScanResult matched;
        lock (_lock)
        {
            if (!_slots.TryGetValue(driveIndex, out var slot) || slot.State != DriveDiscState.Scanned) return null;
            var unmatched = slot.UnmatchedScan ?? (slot.Scan is { Identified: false } s ? s : null);
            if (unmatched?.Suggestion is not { } suggestion) return null;

            matched = ScanService.Recompose(unmatched, suggestion.Release, options.CurrentValue, discIndex: suggestion.DiscIndex);
            slot.Scan = matched;
            slot.UnmatchedScan = unmatched;
            slot.MatchedBySuggestion = true;
            slot.MatchLabel = matched.Year is { } y ? $"{matched.MediaTitle} ({y})" : matched.MediaTitle;
        }
        Notify();
        return matched;
    }

    // A job still uploading from an agent after ejecting its disc doesn't hold the drive: the next disc can go in.
    private HashSet<int> BusyDriveIndices() =>
        [.. jobs.GetAll()
            .Where(j => j.HoldsDrive)
            .Select(j => j.DriveIndex)];

    // Caller holds the lock. Marks the slot Reading and spawns the pipeline task. forceScan runs the
    // full MakeMKV scan even when auto-scan is off (an explicit button press asked for it).
    private void BeginPipelineLocked(Slot slot, string? upc, bool forceScan = false)
    {
        slot.Cts?.Cancel();
        var cts = new CancellationTokenSource();
        slot.Cts = cts;
        slot.State = DriveDiscState.Reading;
        slot.Scan = null;
        slot.UnmatchedScan = null;
        slot.Error = null;
        slot.ScanFailure = null;
        _ = RunPipelineAsync(slot, upc, forceScan, cts.Token);
    }

    // The per-disc pipeline: settle → quick identify → (auto) full scan. Any state it writes is
    // guarded by the token so a cancelled run (disc ejected, superseded) never clobbers the slot.
    private async Task RunPipelineAsync(Slot slot, string? upc, bool forceScan, CancellationToken ct)
    {
        var driveIndex = slot.Drive.Index;
        try
        {
            await Task.Delay(SettleDelay, ct);

            // Quick identify: structure read + content hash + DiscDB lookup. Seconds, no MakeMKV.
            // Best-effort - an unreadable structure (audio CD, not-yet-mounted Docker disc) just
            // means no early label; the MakeMKV scan below is still authoritative.
            try
            {
                var structure = await drives.ReadDiscStructureAsync(driveIndex, ct);
                if (structure is { Files.Count: > 0 })
                {
                    var hash = DiscContentHasher.ComputeHash(structure.Files);
                    var found = await discDb.GetByContentHashAsync(hash, ct);
                    if (found?.MediaItem is { } m)
                    {
                        SetState(slot, ct, s =>
                            s.MatchLabel = m.Year is { } y ? $"{m.Title} ({y})" : m.Title);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Quick identify failed for drive {Drive}", driveIndex);
            }

            if (!forceScan && !options.CurrentValue.Monitor.AutoScan)
            {
                SetState(slot, ct, s => s.State = DriveDiscState.Detected);
                return;
            }

            var gate = ScanGate(slot.Drive.Source);
            await gate.WaitAsync(ct);
            try
            {
                SetState(slot, ct, s => s.State = DriveDiscState.Scanning);

                // ScanService is scoped (it rides the per-circuit graph in the UI), so give this
                // background scan its own scope.
                using var scope = scopes.CreateScope();
                var scanner = scope.ServiceProvider.GetRequiredService<ScanService>();
                var result = await scanner.ScanAsync(driveIndex, upc, ct: ct);

                SetState(slot, ct, s =>
                {
                    s.Scan = result;
                    s.State = DriveDiscState.Scanned;
                    s.MatchLabel = result.Identified
                        ? result.Year is { } y ? $"{result.MediaTitle} ({y})" : result.MediaTitle
                        : s.MatchLabel;
                });
                logger.LogInformation(
                    "Auto-scanned disc in drive {Drive}: {Disc} ({Status})",
                    driveIndex, result.MediaTitle ?? result.DiscName,
                    result.Identified ? "identified" : "not in TheDiscDB");
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Disc ejected / drive re-polled / shutdown - the poll loop owns the slot's next state.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Auto-scan failed for drive {Drive}", driveIndex);
            SetState(slot, ct, s =>
            {
                s.State = DriveDiscState.ScanFailed;
                s.Error = ex is DiscScanException ? ex.Message : ErrorHintProvider.GetHint(ex) ?? ex.Message;
                s.ScanFailure = (ex as DiscScanException)?.Failure;
            });
        }
    }

    private SemaphoreSlim ScanGate(string source)
    {
        lock (_lock)
        {
            if (!_scanGates.TryGetValue(source, out var gate))
                _scanGates[source] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    // Apply a mutation to the slot unless this pipeline run has been superseded, then notify.
    private void SetState(Slot slot, CancellationToken ct, Action<Slot> mutate)
    {
        lock (_lock)
        {
            if (ct.IsCancellationRequested) return;
            mutate(slot);
        }
        Notify();
    }
}
