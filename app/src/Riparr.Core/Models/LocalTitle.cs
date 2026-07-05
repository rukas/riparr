using Riparr.Core.Util;

namespace Riparr.Core.Models;

/// <summary>
/// A single playable title parsed from MakeMKV's robot output. Built incrementally by the
/// robot parser, so the properties are mutable.
/// </summary>
public sealed class LocalTitle
{
    public int Index { get; set; }
    public string Name { get; set; } = "";

    private string _duration = "";

    /// <summary>Raw duration string as MakeMKV reports it (e.g. "1:55:00"). Used for display,
    /// hashing, and serialization. Assigning this also refreshes <see cref="DurationSeconds"/>.</summary>
    public string Duration
    {
        get => _duration;
        set
        {
            _duration = value;
            DurationSeconds = DurationParser.ToSeconds(value);
        }
    }

    /// <summary>The duration parsed to whole seconds (computed once when <see cref="Duration"/> is
    /// set), or <c>null</c> if unparseable. Avoids re-parsing the string in the matching hot loop.</summary>
    public int? DurationSeconds { get; private set; }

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
