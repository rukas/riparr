using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Degraded;

/// <summary>Degraded-mode DiscDB client: every lookup misses, so the resolver falls through.</summary>
public sealed class NullDiscDbClient : IDiscDbClient
{
    public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
        Task.FromResult<ReleaseResult?>(null);

    public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) =>
        Task.FromResult<ReleaseResult?>(null);

    public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
        Task.FromResult<ReleaseResult?>(null);
}
