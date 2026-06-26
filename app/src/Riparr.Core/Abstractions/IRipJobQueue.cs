using Riparr.Core.Models;

namespace Riparr.Core.Abstractions;

/// <summary>
/// A producer/consumer queue of rip jobs. The Review UI enqueues; a single background worker
/// dequeues serially (one optical drive). Backed by <c>System.Threading.Channels</c>.
/// </summary>
public interface IRipJobQueue
{
    ValueTask EnqueueAsync(RipJob job, CancellationToken ct = default);
    ValueTask<RipJob> DequeueAsync(CancellationToken ct = default);
}
