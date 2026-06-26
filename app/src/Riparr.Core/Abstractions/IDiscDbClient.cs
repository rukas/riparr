using Riparr.Core.Models;

namespace Riparr.Core.Abstractions;

/// <summary>
/// DiscDB lookups, one round-trip per tier. Mirrors the three DiscDB entry points in Rip-Disc.ps1
/// (<c>Get-ReleaseByContentHash</c> / <c>Get-ReleaseByUpc</c> / <c>Get-ReleaseFromDiscDB</c> by ASIN);
/// each returns <c>null</c> on a miss so the resolver waterfall keeps degrading.
/// </summary>
public interface IDiscDbClient
{
    Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default);
    Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default);
    Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default);
}
