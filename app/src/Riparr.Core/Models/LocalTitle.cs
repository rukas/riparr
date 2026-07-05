namespace Riparr.Core.Models;

/// <summary>
/// A single playable title parsed from MakeMKV's robot output. Built incrementally by the
/// robot parser (Session 2), so the properties are mutable. Ports the title hashtable shape
/// created in <c>Parse-MakeMKVOutput</c> (Rip-Disc.ps1).
/// </summary>
public sealed class LocalTitle
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Duration { get; set; } = "";

    /// <summary>Size in bytes (TINFO code 11). NOT the human-readable string (code 10).</summary>
    public long Size { get; set; }

    /// <summary>Human-readable size string, e.g. "65.7 GB" (TINFO code 10).</summary>
    public string DisplaySize { get; set; } = "";

    public int Chapters { get; set; }

    /// <summary>Actual source file, e.g. "00001.mpls" (TINFO code 16).</summary>
    public string SourceFile { get; set; } = "";

    /// <summary>Segment map (TINFO code 33).</summary>
    public string SegmentMap { get; set; } = "";

    /// <summary>Source description, e.g. "Movie - 20 chapters, 34.6 GB" (TINFO code 30).</summary>
    public string SourceDescription { get; set; } = "";

    /// <summary>The title's streams (video/audio/subtitle tracks) parsed from SINFO lines, in
    /// MakeMKV's stream order. Empty for scans captured before track parsing existed.</summary>
    public List<LocalTrack> Tracks { get; set; } = [];
}
