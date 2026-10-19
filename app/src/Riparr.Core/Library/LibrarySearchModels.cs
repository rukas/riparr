namespace Riparr.Core.Library;

/// <summary>Whether a search hit is already owned, and whether the product being looked at beats it.</summary>
public enum LibraryVerdict
{
    /// <summary>Neither Riparr nor Plex has it.</summary>
    DontHave,

    /// <summary>Owned, in a format at least as good as the product (or no product to compare against).</summary>
    HaveIt,

    /// <summary>Owned, but the scanned product is a better format (a 4K disc when Plex has 1080p).</summary>
    Upgrade,

    /// <summary>On the wish list (and not yet owned in the way the entry asks for). Outranks the others.</summary>
    OnWishList,
}

/// <summary>A Riparr release that answers the search.</summary>
public sealed record RiparrMatch(
    Guid ReleaseId,
    string Name,
    IReadOnlyList<string> Formats,
    string State,
    string? CoverUrl,
    string? BackCoverUrl,
    string? Upc,
    string? ReleaseTitle = null);

/// <summary>A Plex item that answers the search: the resolutions Plex holds and, for shows, the seasons.</summary>
public sealed record PlexMatch(
    string RatingKey,
    string Title,
    int? Year,
    string? Edition,
    string Library,
    IReadOnlyList<string> Formats,
    int BestRank,
    IReadOnlyList<PlexSeason>? Seasons);

/// <summary>What a scanned or typed barcode is, according to TheDiscDB (or Riparr, when it's been ripped).</summary>
public sealed record ScannedProduct(
    string Title,
    int? Year,
    string? ReleaseTitle,
    IReadOnlyList<string> Formats,
    string? Code,
    string? CoverUrl,
    string Source)
{
    /// <summary>Seasons the product has (a TV set), read from its titles; empty when unknown.</summary>
    public IReadOnlyList<int> Seasons { get; init; } = [];
}

/// <summary>One title in the results, with everything Riparr and Plex know about it merged.</summary>
public sealed record LibraryHit(
    string Title,
    int? Year,
    string? MediaType,
    string? TmdbId,
    IReadOnlyList<RiparrMatch> Riparr,
    IReadOnlyList<PlexMatch> Plex,
    LibraryVerdict Verdict,
    int OwnedRank,
    int ProductRank,
    WishMatch? Wish = null,
    IReadOnlyList<int>? OwnedSeasons = null)
{
    public bool Owned => Riparr.Count > 0 || Plex.Count > 0;
}

/// <summary>The answer to one search: the product a barcode named (if any), the hits, and notes such as
/// "Plex isn't set up" that explain what couldn't be checked.</summary>
public sealed record LibrarySearchResponse(
    LibraryQuery Query,
    ScannedProduct? Product,
    IReadOnlyList<LibraryHit> Hits,
    IReadOnlyList<string> Notes);

/// <summary>The verdict rule, kept apart from the search so it can be tested on its own.</summary>
public static class LibraryVerdicts
{
    /// <param name="owned">Riparr or Plex has the title.</param>
    /// <param name="ownedRank">The best format owned (<see cref="MediaFormats"/> scale); 0 when unknown.</param>
    /// <param name="productRank">The best format of the product being looked at; 0 for a plain title search.</param>
    /// <param name="wish">The wish-list entry that still applies to the title, if any; it outranks everything else.</param>
    public static LibraryVerdict Decide(bool owned, int ownedRank, int productRank, WishMatch? wish = null)
    {
        if (wish is not null) return LibraryVerdict.OnWishList;
        if (!owned) return LibraryVerdict.DontHave;
        if (productRank > MediaFormats.Unknown && ownedRank > MediaFormats.Unknown && productRank > ownedRank)
            return LibraryVerdict.Upgrade;
        return LibraryVerdict.HaveIt;
    }
}
