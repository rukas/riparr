using Riparr.Core.Models;

namespace Riparr.Core.Abstractions;

/// <summary>
/// DiscDB lookups, one round-trip per tier: by content hash, by UPC, and by ASIN. Each returns
/// <c>null</c> on a miss so the resolver waterfall keeps degrading.
/// </summary>
public interface IDiscDbClient
{
    Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default);
    Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default);
    Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default);

    /// <summary>Every catalogued release of the media items whose title contains <paramref name="title"/>
    /// (case-insensitive), for recognizing a disc by its layout when its hash and UPC both miss.</summary>
    Task<IReadOnlyList<ReleaseResult>> SearchByTitleAsync(string title, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ReleaseResult>>([]);
}
