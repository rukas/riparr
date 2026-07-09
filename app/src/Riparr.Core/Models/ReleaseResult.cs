namespace Riparr.Core.Models;

/// <summary>
/// A resolved release, normalized regardless of where it came from (DiscDB, Amazon, or disc label).
/// Consumers branch on <see cref="Source"/>. <see cref="ImageUrl"/> is mutable because the
/// Amazon-bridge tier backfills it from the Amazon cover when DiscDB has none.
/// </summary>
public sealed class ReleaseResult
{
    public required ReleaseSource Source { get; init; }
    public DiscDbMediaItem? MediaItem { get; init; }
    public DiscDbRelease? Release { get; init; }
    public string? ImageUrl { get; set; }

    /// <summary>Every media item the release contains. A single-movie release has one entry
    /// (same as <see cref="MediaItem"/>); a box set has one per movie. Empty for synthetic
    /// Amazon/label releases.</summary>
    public List<DiscDbMediaItem> MediaItems { get; init; } = [];

    /// <summary>Box set: multiple different movies in one release, each needing its own
    /// library folder (vs. one movie in multiple versions, which shares a folder).
    /// Detected by the release matching several media items — TheDiscDB leaves
    /// <c>release.boxset</c> null on the mediaItems→releases query path, so the boxset
    /// object can't be the signal.</summary>
    public bool IsBoxset => MediaItems.Count > 1;
}
