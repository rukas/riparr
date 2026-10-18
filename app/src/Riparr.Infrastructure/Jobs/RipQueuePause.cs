namespace Riparr.Infrastructure.Jobs;

/// <summary>
/// Holds the rip queue: while paused, a rip that is waiting for its drive stays queued instead of starting.
/// Rips already running carry on. Set from Home Assistant (say, while a movie is streaming over the same
/// Wi-Fi) or the Rips page. In memory: a restart resumes the queue.
/// </summary>
public sealed class RipQueuePause
{
    private readonly object _lock = new();
    private TaskCompletionSource _resumed = NewResumed(completed: true);

    public bool IsPaused
    {
        get { lock (_lock) return !_resumed.Task.IsCompleted; }
    }

    /// <summary>Raised when the queue is paused or resumed.</summary>
    public event Action? Changed;

    public void Pause()
    {
        lock (_lock)
        {
            if (!_resumed.Task.IsCompleted) return;
            _resumed = NewResumed(completed: false);
        }
        Changed?.Invoke();
    }

    public void Resume()
    {
        TaskCompletionSource resumed;
        lock (_lock)
        {
            resumed = _resumed;
            if (resumed.Task.IsCompleted) return;
        }
        resumed.TrySetResult();
        Changed?.Invoke();
    }

    /// <summary>Completes at once when not paused, otherwise when the queue is resumed.</summary>
    public Task WaitUntilResumedAsync(CancellationToken ct)
    {
        Task resumed;
        lock (_lock) resumed = _resumed.Task;
        return resumed.WaitAsync(ct);
    }

    private static TaskCompletionSource NewResumed(bool completed)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed) tcs.SetResult();
        return tcs;
    }
}
