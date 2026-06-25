using Ripper.Core.Models;

namespace Ripper.Core.Abstractions;

/// <summary>
/// Caches resolved <see cref="ReleaseResult"/>s keyed by UPC/ASIN for the lifetime of the process, so
/// scanning the next disc of a multi-disc set reuses the release already fetched for the first disc
/// (no repeat DiscDB/Amazon lookups, and a consistent disc list to map each disc against). Ports the
/// cross-disc <c>releaseData</c> reuse from Rip-Disc.ps1.
/// </summary>
public interface IReleaseCache
{
    /// <summary>The cached release for this UPC (or ASIN), or <c>null</c> if not yet resolved.</summary>
    ReleaseResult? Get(string? upc, string? asin = null);

    /// <summary>Cache a resolved release under the looked-up UPC plus the release's own UPC/ASIN.</summary>
    void Put(string? lookupUpc, ReleaseResult release);
}
