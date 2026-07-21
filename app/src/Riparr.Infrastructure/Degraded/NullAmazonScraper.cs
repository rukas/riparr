using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Degraded;

/// <summary>Degraded-mode Amazon scraper: never finds anything.</summary>
public sealed class NullAmazonScraper : IAmazonScraper
{
    public Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default) =>
        Task.FromResult<AmazonMetadata?>(null);

    public Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default) =>
        Task.FromResult<AmazonMetadata?>(null);
}
