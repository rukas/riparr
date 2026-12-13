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
/// progress stream <see cref="AgentDriveSource"/> hands back to the rip worker. <see cref="Uploads"/> completes
/// once MakeMKV has exited on the agent and every file the agent announced has finished uploading, with their
/// paths; any error fails both.
/// <para>
/// Normally the progress stream runs until the uploads are done, so the worker finds the file in place when
/// the rip "finishes". In <paramref name="overlap"/> mode (a title-by-title rip whose agent uploads while the
/// next title rips) the stream ends as soon as MakeMKV exits, and upload progress goes to
/// <see cref="UploadReporter"/> while the worker waits on <see cref="Uploads"/> in the background.
/// </para>
/// </summary>
public sealed class AgentOp(Guid id, string agentId, string agentName, string outDir, bool overlap = false)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentFile> _ready = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _uploaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<RipProgress> _progress = Channel.CreateUnbounded<RipProgress>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource<IReadOnlyList<string>> _uploads = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _finished;
    private RipProgress? _last;
    private DateTime _lastUploadReport;

    public Guid Id { get; } = id;
    public string AgentId { get; } = agentId;
    public string OutDir { get; } = outDir;
    public bool Overlap { get; } = overlap;

    /// <summary>True once the op has completed or failed.</summary>
    public bool Done { get; private set; }

    /// <summary>True once MakeMKV has exited on the agent (successfully).</summary>
    public bool RipFinished
    {
        get { lock (_gate) return _finished; }
    }

    /// <summary>MakeMKV progress, then (unless overlapping) upload progress.</summary>
    public ChannelReader<RipProgress> Progress => _progress.Reader;

    /// <summary>Every uploaded file's path in <see cref="OutDir"/>, once all are here.</summary>
    public Task<IReadOnlyList<string>> Uploads => _uploads.Task;

    /// <summary>Where upload progress goes once the progress stream has ended (overlap mode).</summary>
    public Action<RipProgress>? UploadReporter { get; set; }

    public void Report(RipProgress progress)
    {
        lock (_gate)
        {
            if (Done || (Overlap && _finished)) return;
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
        RipProgress progress;
        lock (_gate)
        {
            if (Done || !_finished || DateTime.UtcNow - _lastUploadReport < TimeSpan.FromSeconds(1)) return;
            _lastUploadReport = DateTime.UtcNow;
            var percent = total > 0 ? (int)(received * 100 / total) : 0;
            var waiting = _ready.Count - _uploaded.Count;
            var label = $"Uploading {fileName} from {agentName}: {Gb(received)} of {Gb(total)} GB at {bytesPerSecond / 1e6:0} MB/s";
            var totalOp = waiting > 1 ? $"{waiting} files to upload" : "Uploading";
            progress = new RipProgress(percent, _last?.OverallPercent ?? 100, label, totalOp);
            if (!Overlap)
            {
                _progress.Writer.TryWrite(progress);
                return;
            }
        }
        UploadReporter?.Invoke(progress);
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
            // Overlapping: the rip is done as far as the worker's loop is concerned; uploads finish behind it.
            if (Overlap) _progress.Writer.TryComplete();
            // Otherwise the upload is the progress from here: until its bytes arrive (this agent sends one file
            // at a time, so it may wait behind another rip's), say so rather than leave MakeMKV's "100%" up.
            else if (_ready.Keys.Any(f => !_uploaded.Contains(f)))
                _progress.Writer.TryWrite(new RipProgress(0, _last?.OverallPercent ?? 100,
                    $"Waiting for {agentName} to upload", "Waiting to upload"));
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
        var ex = new InvalidOperationException(error);
        _progress.Writer.TryComplete(ex);
        _uploads.TrySetException(ex);
    }

    private void CompleteIfDoneLocked()
    {
        if (Done || !_finished || _ready.Keys.Any(f => !_uploaded.Contains(f))) return;
        Done = true;
        _progress.Writer.TryComplete();
        _uploads.TrySetResult([.. _ready.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(f => Path.Combine(OutDir, f))]);
    }

    private static string Gb(long bytes) => (bytes / 1e9).ToString("0.0");
}
