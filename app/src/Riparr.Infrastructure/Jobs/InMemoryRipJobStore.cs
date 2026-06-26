using System.Collections.Concurrent;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Jobs;

/// <summary>In-memory rip job store (most-recent first). Swappable for SQLite history later.</summary>
public sealed class InMemoryRipJobStore : IRipJobStore
{
    private readonly ConcurrentDictionary<Guid, RipJob> _jobs = new();

    public void Add(RipJob job) => _jobs[job.Id] = job;

    public RipJob? Get(Guid id) => _jobs.TryGetValue(id, out var job) ? job : null;

    public IReadOnlyList<RipJob> GetAll() =>
        [.. _jobs.Values.OrderByDescending(j => j.CreatedAt)];
}
