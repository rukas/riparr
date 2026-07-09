namespace Riparr.Core.Models;

/// <summary>
/// One local title mapped to its resolved Plex output filename, carrying the source-title metadata
/// the rip + rename step needs.
/// </summary>
public sealed class MappedTitle
{
    public int Index { get; init; }
    public string FileName { get; init; } = "";
    public long Size { get; init; }
    public string Duration { get; init; } = "";
    public string SourceFile { get; init; } = "";
    public DiscDbTitle? DiscDbTitle { get; init; }

    /// <summary>Which matcher tier produced this mapping (SourceFile/SegmentMap/Duration/Index), or null for generic.</summary>
    public string? MatchTier { get; init; }

    /// <summary>Box set only: the library folder of the movie this title belongs to (e.g.
    /// <c>Daddy's Home (2015)</c>), or the boxset-level folder when unattributable. Kept separate
    /// from <see cref="FileName"/> so the user can opt out of per-movie folder splitting.</summary>
    public string? MovieFolder { get; init; }
}
