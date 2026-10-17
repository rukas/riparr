using System.Threading.Channels;
using Riparr.Core.Status;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Fans Riparr's events out to every open <c>/api/v1/events</c> stream. Each subscriber gets its own
/// bounded channel (a stalled client drops its oldest items rather than holding memory or slowing the
/// publisher). A <c>null</c> item means "the status changed, recompose it" with no event of its own.
/// </summary>
public sealed class RiparrEventHub
{
    private const int Capacity = 256;
    private readonly object _lock = new();
    private readonly List<Channel<RiparrEvent?>> _subscribers = [];

    public int SubscriberCount
    {
        get { lock (_lock) return _subscribers.Count; }
    }

    /// <summary>Raised for every published event, for in-process listeners (the snapshot service's caches).</summary>
    public event Action<RiparrEvent>? Published;

    /// <summary>Send an event (which also marks the status changed) to every subscriber.</summary>
    public void Publish(RiparrEvent e)
    {
        Published?.Invoke(e);
        Write(e);
    }

    /// <summary>Tell subscribers the status changed without an event (a drive moved on, a job was queued).</summary>
    public void MarkChanged() => Write(null);

    public Subscription Subscribe()
    {
        var channel = Channel.CreateBounded<RiparrEvent?>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_lock) _subscribers.Add(channel);
        return new Subscription(this, channel);
    }

    private void Write(RiparrEvent? item)
    {
        lock (_lock)
            foreach (var s in _subscribers) s.Writer.TryWrite(item);
    }

    private void Remove(Channel<RiparrEvent?> channel)
    {
        lock (_lock) _subscribers.Remove(channel);
        channel.Writer.TryComplete();
    }

    public sealed class Subscription(RiparrEventHub hub, Channel<RiparrEvent?> channel) : IDisposable
    {
        public ChannelReader<RiparrEvent?> Reader => channel.Reader;

        public void Dispose() => hub.Remove(channel);
    }
}
