using System.Runtime.CompilerServices;
using Riparr.Core.Abstractions;
using Riparr.Core.Agents;
using Riparr.Core.Models;
using Riparr.Core.Parsing;

namespace Riparr.Infrastructure.Agents;

/// <summary>
/// One Riparr Agent's drives and MakeMKV, as a drive source for the <see cref="Drives.DriveRouter"/>. Drive
/// lists come from what the agent last pushed (so listing never waits on the network or a stuck drive);
/// structure reads, scans, ejects and rips are calls to the agent. Scans come back as MakeMKV's raw output and
/// are parsed here, exactly as for a local drive. Rips write into the job's staging folder on this server: the
/// agent rips into its own staging, then uploads each file, and the rip only finishes once they're all here.
/// <para>
/// While the agent is offline its drives stay listed, marked <see cref="OpticalDrive.Offline"/>, and every
/// call fails (or reads nothing) with a message naming the agent.
/// </para>
/// </summary>
public sealed class AgentDriveSource(string id, AgentRegistry registry, IAgentInvoker invoker)
    : IDriveService, IMakeMkvClient
{
    private readonly object _gate = new();
    private IReadOnlyList<OpticalDrive> _drives = [];
    // The last scan per drive (the agent's index), for the expected size of a rip.
    private readonly Dictionary<int, DiscInfo> _scans = [];
    // Title rips that finished on the agent and are still uploading, until the worker collects them.
    private readonly Dictionary<(int Drive, string Title, string OutDir), AgentOp> _deferred = [];

    /// <summary>How long a quick call (structure, eject, space) may take before it's given up on.</summary>
    public static readonly TimeSpan QuickCallTimeout = TimeSpan.FromSeconds(90);

    public string Id { get; } = id;

    /// <summary>The name the agent reports (its PC's name unless set in the agent).</summary>
    public string Name { get; private set; } = "Agent";

    /// <summary>The live connection, or null while offline.</summary>
    public string? ConnectionId { get; private set; }

    public bool Connected => ConnectionId is not null;

    /// <summary>What the agent said about itself when it last connected.</summary>
    public AgentHello? Hello { get; private set; }

    /// <summary>The agent's staging space as last reported.</summary>
    public AgentSpace? Space { get; private set; }

    public DateTimeOffset? LastSeen { get; private set; }

    /// <summary>The agent's drives as it last reported them (its own indexes), without the offline mark.</summary>
    public IReadOnlyList<OpticalDrive> ReportedDrives
    {
        get { lock (_gate) return _drives; }
    }

    internal void Connect(string connectionId, AgentHello hello)
    {
        lock (_gate)
        {
            ConnectionId = connectionId;
            Hello = hello;
            Name = hello.Name;
            Space = hello.Space ?? Space;
            LastSeen = DateTimeOffset.UtcNow;
        }
    }

    internal void Disconnect()
    {
        lock (_gate)
        {
            ConnectionId = null;
            LastSeen = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>Set the name from the pairing before the agent has connected (after a server restart).</summary>
    internal void SetName(string name)
    {
        lock (_gate) Name = name;
    }

    internal void SetDrives(IReadOnlyList<OpticalDrive> drives)
    {
        lock (_gate) _drives = [.. drives];
    }

    internal void SetSpace(AgentSpace space)
    {
        lock (_gate) Space = space;
    }

    private string RequireConnection() =>
        ConnectionId ?? throw new InvalidOperationException($"{Name} isn't connected.");

    public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<OpticalDrive> list = Connected
                ? _drives
                : [.. _drives.Select(d => d with { Offline = true, HasMedia = false })];
            return Task.FromResult(list);
        }
    }

    public async Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default)
    {
        if (ConnectionId is not { } conn) return null;
        return await QuickAsync<DiscStructure?>(conn, AgentProtocol.ToAgent.ReadStructure, [driveIndex], ct);
    }

    public async Task EjectAsync(int driveIndex, CancellationToken ct = default)
    {
        if (ConnectionId is not { } conn) return;
        await QuickAsync<bool>(conn, AgentProtocol.ToAgent.Eject, [driveIndex], ct);
    }

    /// <summary>A fresh reading of the agent's staging space, or the last one reported when the agent can't
    /// be asked; null when nothing is known.</summary>
    public async Task<AgentSpace?> GetSpaceAsync(CancellationToken ct = default)
    {
        if (ConnectionId is not { } conn) return Space;
        try
        {
            var space = await QuickAsync<AgentSpace>(conn, AgentProtocol.ToAgent.GetSpace, [], ct, TimeSpan.FromSeconds(10));
            SetSpace(space);
            return space;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Space;
        }
    }

    private async Task<T> QuickAsync<T>(string conn, string method, object?[] args, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? QuickCallTimeout);
        return await invoker.InvokeAsync<T>(conn, method, args, limit.Token);
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        Task.FromResult(Connected && Hello?.MakeMkvPresent == true);

    public async Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
    {
        var scan = await invoker.InvokeAsync<AgentScan>(
            RequireConnection(), AgentProtocol.ToAgent.Scan, [driveIndex, minLengthSec], ct);
        var disc = scan.Disc ?? MakeMkvRobotParser.Parse(scan.RawOutput);
        // Timed on the agent: the server's own clock would include the network.
        disc.ScanSeconds = scan.ScanSeconds;
        lock (_gate) _scans[driveIndex] = disc;
        return new MakeMkvScanResult(disc, scan.RawOutput);
    }

    public bool SupportsRipAll => true;

    /// <summary>The agent uploads each title while the next one rips (its own setting).</summary>
    public bool DefersOutput(int driveIndex) => Hello?.OverlapUploads == true;

    public Task<string>? WaitForOutputAsync(
        int driveIndex, int titleIndex, string outDir, Action<RipProgress>? progress, CancellationToken ct = default)
    {
        AgentOp? op;
        lock (_gate)
        {
            var key = (driveIndex, titleIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), outDir);
            if (!_deferred.Remove(key, out op)) return null;
        }
        return AwaitUploadAsync(op, progress, ct);
    }

    private async Task<string> AwaitUploadAsync(AgentOp op, Action<RipProgress>? progress, CancellationToken ct)
    {
        op.UploadReporter = progress;
        try
        {
            var files = await op.Uploads.WaitAsync(ct);
            return files.FirstOrDefault() ?? throw new InvalidOperationException($"{Name} didn't send this title's file.");
        }
        catch (OperationCanceledException)
        {
            op.Fail("Canceled.");
            CancelOnAgent(op);
            throw;
        }
        finally
        {
            registry.EndOp(op);
        }
    }

    private void CancelOnAgent(AgentOp op)
    {
        if (ConnectionId is { } live)
            _ = invoker.InvokeAsync<bool>(live, AgentProtocol.ToAgent.CancelRip, [op.Id], CancellationToken.None)
                .ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, CancellationToken ct = default) =>
        RipAsync(driveIndex, titleIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ExpectedBytes(driveIndex, titleIndex), outDir, minLengthSec, selectionRule, ct);

    public IAsyncEnumerable<RipProgress> RipAllAsync(
        int driveIndex, string outDir, int minLengthSec, string? selectionRule = null, CancellationToken ct = default) =>
        RipAsync(driveIndex, "all", ExpectedBytes(driveIndex, null), outDir, minLengthSec, selectionRule, ct);

    // What the rip will write, from the drive's last scan (0 when it hasn't been scanned through this server).
    private long ExpectedBytes(int driveIndex, int? titleIndex)
    {
        lock (_gate)
        {
            if (!_scans.TryGetValue(driveIndex, out var disc)) return 0;
            return titleIndex is { } t
                ? disc.Titles.FirstOrDefault(x => x.Index == t)?.Size ?? 0
                : disc.Titles.Sum(x => x.Size);
        }
    }

    private async IAsyncEnumerable<RipProgress> RipAsync(
        int driveIndex, string titleId, long expectedBytes, string outDir, int minLengthSec, string? selectionRule,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var conn = RequireConnection();
        Directory.CreateDirectory(outDir);
        // A title rip on an overlapping agent ends when MakeMKV does; its upload is collected afterwards.
        var overlap = titleId != "all" && Hello?.OverlapUploads == true;
        var op = registry.BeginOp(this, outDir, overlap);
        var handedOff = false;
        try
        {
            var request = new AgentRipRequest(op.Id, driveIndex, titleId, minLengthSec, selectionRule, expectedBytes);
            var start = await invoker.InvokeAsync<AgentRipStart>(conn, AgentProtocol.ToAgent.StartRip, [request], ct);
            if (!start.Started)
                throw new InvalidOperationException(start.Error ?? $"{Name} couldn't start the rip.");

            await foreach (var progress in op.Progress.ReadAllAsync(ct))
                yield return progress;

            if (overlap && op.RipFinished && !op.Done)
            {
                lock (_gate) _deferred[(driveIndex, titleId, outDir)] = op;
                handedOff = true;
            }
        }
        finally
        {
            if (!handedOff)
            {
                registry.EndOp(op);
                // Canceled, failed, or abandoned mid-way: stop the agent's side too (it clears its staging).
                if (!op.Done) CancelOnAgent(op);
            }
        }
    }
}
