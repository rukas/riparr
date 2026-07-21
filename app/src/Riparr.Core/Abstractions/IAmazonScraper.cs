using Riparr.Core.Models;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Scrapes Amazon for a UPC to recover an ASIN + basic metadata; the resolver uses the ASIN to
/// bridge back to DiscDB or to build a synthetic release. Returns <c>null</c> when Amazon has
/// nothing (or blocks the request).
/// </summary>
public interface IAmazonScraper
{
    Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default);

    /// <summary>
    /// Scrape a known ASIN's product page directly (no UPC search step) for its cover + basic metadata.
    /// Used when the user supplies/corrects the ASIN on the contribution editor to pull the disc's box
    /// art. Returns <c>null</c> when Amazon has nothing or blocks the request.
    /// </summary>
    Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default);
}
