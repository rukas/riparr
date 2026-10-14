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

    /// <summary>Segment map (TINFO code 26, <c>ap_iaSegmentsMap</c>): the title's clips in play order.
    /// Blu-ray: comma-separated m2ts clip ids, e.g. "667,676" (same format TheDiscDB stores). DVD: cell
    /// numbers within the title's program chain, e.g. "1-12" or "1", so DVD maps are NOT comparable
    /// across titles.</summary>
    public string SegmentMap { get; set; } = "";

    /// <summary>MakeMKV's original title id (TINFO code 24). On DVD it's the disc's own title number
    /// ("01", "02", …), which is what TheDiscDB stores as a DVD title's <c>sourceFile</c>.</summary>
    public string OriginalTitleId { get; set; } = "";

    /// <summary>MakeMKV's comment for the title (TINFO code 49, <c>ap_iaComment</c>). On Blu-ray it's the
    /// playlist's authoring label, e.g. "SF_Trailer_01", "SF_SPEC_PlayAll", "int_FBI eng"; on DVD just the
    /// VTS/PGC id ("B1"). Empty when the disc carries none.</summary>
    public string Comment { get; set; } = "";

    /// <summary>Source description, e.g. "Movie - 20 chapters, 34.6 GB" (TINFO code 30).</summary>
    public string SourceDescription { get; set; } = "";

    /// <summary>The title's streams (video/audio/subtitle tracks) parsed from SINFO lines, in
    /// MakeMKV's stream order. Empty for scans captured before track parsing existed.</summary>
    public List<LocalTrack> Tracks { get; set; } = [];
}
