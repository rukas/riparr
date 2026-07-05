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
}
