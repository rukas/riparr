using System.Threading.Channels;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Jobs;

/// <summary>Unbounded single-reader channel backing the rip job queue.</summary>
public sealed class ChannelRipJobQueue : IRipJobQueue
{
    private readonly Channel<RipJob> _channel =
        Channel.CreateUnbounded<RipJob>(new UnboundedChannelOptions { SingleReader = true });

    public ValueTask EnqueueAsync(RipJob job, CancellationToken ct = default) =>
        _channel.Writer.WriteAsync(job, ct);

    public ValueTask<RipJob> DequeueAsync(CancellationToken ct = default) =>
        _channel.Reader.ReadAsync(ct);
}
