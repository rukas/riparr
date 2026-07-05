namespace Riparr.Core.Models;

/// <summary>
/// Metadata scraped from an Amazon product page for a UPC; used by the resolver to bridge to DiscDB
/// via the ASIN or to build a synthetic release. <see cref="Format"/> defaults to "Unknown Format".
/// </summary>
public sealed record AmazonMetadata(
    string Asin,
    string? Title,
    int? Year,
    string? ReleaseDate,
    string? ImageUrl,
    string Format = "Unknown Format");
