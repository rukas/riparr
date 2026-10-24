using System.Threading.Channels;
using Riparr.Core.Agents;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Agents;

/// <summary>
/// Calls a connected agent over its hub connection. Implemented in the web host over SignalR's
/// <c>IHubContext</c>; tests substitute an in-memory agent.
/// </summary>
public interface IAgentInvoker
{
    /// <summary>Call the agent and wait for its answer.</summary>
    Task<T> InvokeAsync<T>(string connectionId, string method, object?[] args, CancellationToken ct = default);

    /// <summary>Tell the agent something; no answer.</summary>
    Task SendAsync(string connectionId, string method, object?[] args, CancellationToken ct = default);
}

/// <summary>The invoker while agents are off (<c>Agents:Enabled</c>): no agent can be connected to call.</summary>
public sealed class NullAgentInvoker : IAgentInvoker
{
    public Task<T> InvokeAsync<T>(string connectionId, string method, object?[] args, CancellationToken ct = default) =>
        throw new InvalidOperationException("Riparr Agents are turned off.");

    public Task SendAsync(string connectionId, string method, object?[] args, CancellationToken ct = default) =>
        throw new InvalidOperationException("Riparr Agents are turned off.");
}

/// <summary>
/// One rip running on an agent, as the server sees it: where its files go (the job's staging folder) and the
/// progress stream <see cref="AgentDriveSource"/> hands back to the rip worker. It completes once MakeMKV has
/// exited on the agent and every file the agent announced has finished uploading, and fails on any error.
/// </summary>
public sealed class AgentOp(Guid id, string agentId, string agentName, string outDir)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentFile> _ready = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _uploaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<RipProgress> _progress = Channel.CreateUnbounded<RipProgress>(
        new UnboundedChannelOptions { SingleReader = true });
    private bool _finished;
    private RipProgress? _last;
    private DateTime _lastUploadReport;

    public Guid Id { get; } = id;
    public string AgentId { get; } = agentId;
    public string OutDir { get; } = outDir;

    /// <summary>True once the op has completed or failed.</summary>
    public bool Done { get; private set; }

    /// <summary>MakeMKV progress, then upload progress; completes when the op does.</summary>
    public ChannelReader<RipProgress> Progress => _progress.Reader;

    public void Report(RipProgress progress)
    {
        lock (_gate)
        {
            if (Done) return;
            _last = progress;
            _progress.Writer.TryWrite(progress);
        }
    }

    /// <summary>The agent finished writing a file and will upload it.</summary>
    public void FileReady(AgentFile file)
    {
        lock (_gate) _ready[file.FileName] = file;
    }

    /// <summary>The announced file with this name, or null when the agent never announced it.</summary>
    public AgentFile? ReadyFile(string fileName)
    {
        lock (_gate) return _ready.GetValueOrDefault(fileName);
    }

    /// <summary>
    /// Bytes of a file have arrived. While MakeMKV is still running (a one-pass rip uploads as it goes) its
    /// progress stays on show; once it has finished, the upload is the progress (at most once a second).
    /// </summary>
    public void UploadProgress(string fileName, long received, long total, double bytesPerSecond)
    {
        lock (_gate)
        {
            if (Done || !_finished || DateTime.UtcNow - _lastUploadReport < TimeSpan.FromSeconds(1)) return;
            _lastUploadReport = DateTime.UtcNow;
            var percent = total > 0 ? (int)(received * 100 / total) : 0;
            var waiting = _ready.Count - _uploaded.Count;
            var label = $"Uploading {fileName} from {agentName}: {Gb(received)} of {Gb(total)} GB at {bytesPerSecond / 1e6:0} MB/s";
            var totalOp = waiting > 1 ? $"{waiting} files to upload" : "Uploading";
            _progress.Writer.TryWrite(new RipProgress(percent, _last?.OverallPercent ?? 100, label, totalOp));
        }
    }

    /// <summary>A file finished uploading and sits under its own name in <see cref="OutDir"/>.</summary>
    public void FileUploaded(string fileName)
    {
        lock (_gate)
        {
            _uploaded.Add(fileName);
            CompleteIfDoneLocked();
        }
    }

    /// <summary>MakeMKV exited on the agent.</summary>
    public void Finished(bool success, string? error)
    {
        lock (_gate)
        {
            if (!success)
            {
                FailLocked(error ?? "MakeMKV failed on the agent.");
                return;
            }
            _finished = true;
            CompleteIfDoneLocked();
        }
    }

    public void Fail(string error)
    {
        lock (_gate) FailLocked(error);
    }

    private void FailLocked(string error)
    {
        if (Done) return;
        Done = true;
        _progress.Writer.TryComplete(new InvalidOperationException(error));
    }

    private void CompleteIfDoneLocked()
    {
        if (Done || !_finished || _ready.Keys.Any(f => !_uploaded.Contains(f))) return;
        Done = true;
        _progress.Writer.TryComplete();
    }

    private static string Gb(long bytes) => (bytes / 1e9).ToString("0.0");
}
