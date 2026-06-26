namespace Riparr.Core.Models;

/// <summary>
/// One local title mapped to its resolved Plex output filename, carrying the source-title metadata
/// the rip + rename step needs. Ports the hashtable returned by <c>New-MappedTitle</c> (Rip-Disc.ps1).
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
}
