namespace Riparr.Core.Models;

// Strongly-typed mirror of the DiscDB GraphQL "GetRelease" selection.
// The same shapes are reused for the synthetic Amazon/Label releases (only a few fields set);
// properties are nullable/settable so both JSON deserialization and synthetic construction work.

/// <summary>A DiscDB media item (movie or TV series) plus its matching releases.</summary>
public sealed class DiscDbMediaItem
{
    public long? Id { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? Plot { get; set; }
    public string? ImageUrl { get; set; }

    /// <summary>External catalogue ids for this media item (notably the TMDB id, which a contribution
    /// must carry as its <c>externalId</c> so the release links to the right movie/series).</summary>
    public DiscDbExternalIds? Externalids { get; set; }

    public List<DiscDbRelease> Releases { get; set; } = [];
}

/// <summary>External-provider ids on a DiscDB media item. Only TMDB is needed for contribution.</summary>
public sealed class DiscDbExternalIds
{
    public string? Tmdb { get; set; }
}

/// <summary>A specific physical release (a particular edition/region/format) of a media item.</summary>
public sealed class DiscDbRelease
{
    public long? Id { get; set; }
    public string? Slug { get; set; }
    public string? Title { get; set; }
    public string? Asin { get; set; }
    public string? Upc { get; set; }
    public string? RegionCode { get; set; }
    public string? Locale { get; set; }
    public int? Year { get; set; }
    public string? ReleaseDate { get; set; }
    public string? Type { get; set; }
    public string? FullTitle { get; set; }
    public string? ImageUrl { get; set; }
    public string? BackImageUrl { get; set; }

    /// <summary>Set when this release is a box set (multiple different movies in one release);
    /// <c>null</c> for a normal single-movie/series release.</summary>
    public DiscDbBoxset? Boxset { get; set; }

    public List<DiscDbDisc> Discs { get; set; } = [];
}

/// <summary>DiscDB's box-set marker on a release: a release either has a single
/// <c>mediaItem</c> or a <c>boxset</c> grouping several media items.</summary>
public sealed class DiscDbBoxset
{
    public long? Id { get; set; }
    public string? Title { get; set; }
    public string? Slug { get; set; }
    public string? Type { get; set; }
}

/// <summary>One physical disc within a release.</summary>
public sealed class DiscDbDisc
{
    public long? Id { get; set; }
    public int Index { get; set; }
    public string? Slug { get; set; }
    public string? Name { get; set; }
    public string? Format { get; set; }
    public string? ContentHash { get; set; }
    public List<DiscDbTitle> Titles { get; set; } = [];
}

/// <summary>A DiscDB-catalogued title on a disc, used to resolve a local title to a proper name.</summary>
public sealed class DiscDbTitle
{
    public long? Id { get; set; }
    public int Index { get; set; }
    public string? Comment { get; set; }
    public string? SourceFile { get; set; }
    public string? SegmentMap { get; set; }
    public string? Duration { get; set; }
    public long? Size { get; set; }
    public string? DisplaySize { get; set; }
    public string? Description { get; set; }
    public string? ItemType { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public bool HasItem { get; set; }
    public DiscDbItem? Item { get; set; }
    public List<DiscDbTrack> Tracks { get; set; } = [];
}

/// <summary>The catalogued media item a title maps to (the movie, episode, extra, etc.).</summary>
public sealed class DiscDbItem
{
    public string? Title { get; set; }
    public string? Type { get; set; }
    public string? Description { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
}

/// <summary>An audio/video/subtitle track within a title.</summary>
public sealed class DiscDbTrack
{
    public int Index { get; set; }
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Resolution { get; set; }
    public string? AspectRatio { get; set; }
    public string? AudioType { get; set; }
    public string? LanguageCode { get; set; }
    public string? Language { get; set; }
    public string? Description { get; set; }
}
