using Riparr.Core.Library;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Names the product behind a UPC that TheDiscDB doesn't know, from a general product catalogue (UPCitemdb). The
/// title is a shop listing ("Dune (4K Ultra HD + Blu-ray + Digital)"), so it comes back taken apart as
/// <see cref="TitleHints"/> too. Never throws: a quota or network problem is <see cref="UpcLookupStatus.Unavailable"/>.
/// </summary>
public interface IUpcLookupClient
{
    Task<UpcLookupResult> LookupAsync(string upc, CancellationToken ct = default);
}

public enum UpcLookupStatus
{
    /// <summary>The catalogue has the product.</summary>
    Found,

    /// <summary>The catalogue was asked and doesn't have it.</summary>
    NotFound,

    /// <summary>The catalogue couldn't be asked (rate limit, daily quota, network). Not cached.</summary>
    Unavailable,
}

/// <summary>What a UPC lookup found. <see cref="Hints"/> is the listing title taken apart; its
/// <see cref="TitleHints.Title"/> is what to search TMDB for.</summary>
public sealed record UpcLookupResult(
    UpcLookupStatus Status,
    string? Title,
    string? Brand,
    string? ImageUrl,
    string? Error = null)
{
    public TitleHints? Hints => Title is { Length: > 0 } t ? TitleHints.Parse(t) : null;

    public static UpcLookupResult NotFound() => new(UpcLookupStatus.NotFound, null, null, null);
    public static UpcLookupResult Unavailable(string error) => new(UpcLookupStatus.Unavailable, null, null, null, error);
}
