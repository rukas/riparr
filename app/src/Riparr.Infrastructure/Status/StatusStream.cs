using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Riparr.Core.Status;

namespace Riparr.Infrastructure.Status;

/// <summary>One item on the event stream: an SSE event name and its JSON payload.</summary>
public sealed record StreamItem(string Event, string Json)
{
    public const string StatusEvent = "status";
    public const string PingEvent = "ping";
}

/// <summary>
/// The loop behind one <c>/api/v1/events</c> connection. Sends the status on connect, every event as it
/// happens, and the status again whenever it changed - at most once per <see cref="Throttle"/>, so rip
/// progress doesn't flood the client. While a rip runs it recomposes every <see cref="Throttle"/> (progress
/// has no event of its own); otherwise every <see cref="KeepAlive"/>, sending a <c>ping</c> when nothing
/// changed so the client can tell a quiet server from a dead connection.
/// </summary>
public sealed class StatusStream(StatusSnapshotService snapshots, RiparrEventHub hub)
{
    public TimeSpan Throttle { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);

    public async IAsyncEnumerable<StreamItem> RunAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        using var subscription = hub.Subscribe();
        string? lastJson = null;
        var lastComposed = DateTimeOffset.MinValue;
        var lastWrite = DateTimeOffset.UtcNow;
        var dirty = true;
        var running = false;

        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (dirty && now - lastComposed >= Throttle)
            {
                var status = await snapshots.GetAsync(ct);
                running = status.Queue.Running > 0;
                var json = StatusJson.Serialize(status);
                if (json != lastJson)
                {
                    yield return new StreamItem(StreamItem.StatusEvent, json);
                    lastWrite = now;
                }
                else if (now - lastWrite >= KeepAlive)
                {
                    yield return new StreamItem(StreamItem.PingEvent, "{}");
                    lastWrite = now;
                }
                lastJson = json;
                lastComposed = now;
                dirty = false;
            }

            var wait = dirty ? Throttle - (now - lastComposed)
                : running ? Throttle
                : KeepAlive;
            var read = await ReadAsync(subscription.Reader, wait, ct);
            if (read.Canceled) yield break;
            if (read.Item is { } e)
            {
                yield return new StreamItem(e.Type, StatusJson.Serialize(WithSignedCover(e)));
                lastWrite = DateTimeOffset.UtcNow;
            }
            dirty = true;
        }
    }

    private readonly record struct ReadResult(bool TimedOut, bool Canceled, RiparrEvent? Item);

    // Next hub item within the wait, without throwing: an iterator can't yield from inside a try/catch.
    private static async Task<ReadResult> ReadAsync(ChannelReader<RiparrEvent?> reader, TimeSpan wait, CancellationToken ct)
    {
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            return new ReadResult(false, false, await reader.ReadAsync(timeout.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ReadResult(true, false, null);
        }
        catch (OperationCanceledException)
        {
            return new ReadResult(false, true, null);
        }
        catch (ChannelClosedException)
        {
            return new ReadResult(false, true, null);
        }
    }

    // An event's cover, signed as in the status (a copy: the same event goes to every subscriber).
    private RiparrEvent WithSignedCover(RiparrEvent e)
    {
        if (!e.Data.TryGetValue("coverUrl", out var value) || value is not string cover) return e;
        var signed = snapshots.ApiCover(cover);
        return signed == cover ? e : e with { Data = new Dictionary<string, object?>(e.Data) { ["coverUrl"] = signed } };
    }
}
