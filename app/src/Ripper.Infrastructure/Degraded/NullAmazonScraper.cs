using Ripper.Core.Abstractions;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Degraded;

/// <summary>Degraded-mode Amazon scraper: never finds anything.</summary>
public sealed class NullAmazonScraper : IAmazonScraper
{
    public Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default) =>
        Task.FromResult<AmazonMetadata?>(null);
}
