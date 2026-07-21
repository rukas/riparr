using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Mock-mode Amazon scraper: never returns anything, so release resolution stays deterministic and
/// offline. The DiscDB match (or its absence) is decided entirely by <see cref="MockDiscDbClient"/>.
/// </summary>
public sealed class MockAmazonScraper : IAmazonScraper
{
    public Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default) =>
        Task.FromResult<AmazonMetadata?>(null);

    public Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default) =>
        Task.FromResult<AmazonMetadata?>(null);
}
