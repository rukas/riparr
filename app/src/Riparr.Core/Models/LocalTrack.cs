namespace Riparr.Core.Models;

/// <summary>Track type as reported by MakeMKV's SINFO type attribute.</summary>
public enum TrackType
{
    Unknown,
    Video,
    Audio,
    Subtitles,
}

/// <summary>
/// One stream (video/audio/subtitle track) of a title, parsed from MakeMKV's SINFO robot lines.
/// This is what the MakeMKV GUI shows as the expandable track checkboxes under each title; Riparr
/// mirrors that in the Review grid so the user can pick which tracks to rip.
/// </summary>
public sealed class LocalTrack
{
    // AP_AVStreamFlag_* bits carried in the SINFO stream-flags attribute (apdefs.h).
    private const int FlagDirectorsComments = 1;
    private const int FlagAlternateDirectorsComments = 2;
    private const int FlagForVisuallyImpaired = 4;
    private const int FlagCoreAudio = 256;
    private const int FlagHasCoreAudio = 1024;
    private const int FlagDerivedStream = 2048;
    private const int FlagForcedSubtitles = 4096;

    /// <summary>Stream index within the title (SINFO's second field) — the track's stable handle.</summary>
    public int Index { get; set; }

    public TrackType Type { get; set; }

    /// <summary>Track name (SINFO code 2), e.g. "Surround 5.1". Often empty on pressed discs.</summary>
    public string Name { get; set; } = "";

    /// <summary>ISO 639-2 language code (SINFO code 3), e.g. "eng". Empty when the disc carries none.</summary>
    public string LangCode { get; set; } = "";

    /// <summary>Human-readable language (SINFO code 4), e.g. "English".</summary>
    public string LangName { get; set; } = "";

    /// <summary>Short codec name (SINFO code 6), e.g. "DTS-HD MA", "TrueHD", "AC3".</summary>
    public string CodecShort { get; set; } = "";

    /// <summary>Long codec name (SINFO code 7), e.g. "DTS-HD Master Audio".</summary>
    public string CodecLong { get; set; } = "";

    /// <summary>Audio channel count (SINFO code 14), e.g. 8 for 7.1.</summary>
    public int? Channels { get; set; }

    /// <summary>Audio channel layout (SINFO code 40), e.g. "7.1".</summary>
    public string ChannelLayout { get; set; } = "";

    /// <summary>Video frame size (SINFO code 19), e.g. "3840x2160".</summary>
    public string VideoSize { get; set; } = "";

    /// <summary>Raw AP_AVStreamFlag_* bitmask (SINFO code 22).</summary>
    public int StreamFlags { get; set; }

    /// <summary>The GUI tree caption (SINFO code 30), e.g. "DTS-HD Master Audio English 7.1" — the
    /// closest thing to what the MakeMKV GUI displays for the track.</summary>
    public string TreeInfo { get; set; } = "";

    /// <summary>Director's (or alternate) commentary track.</summary>
    public bool IsCommentary => (StreamFlags & (FlagDirectorsComments | FlagAlternateDirectorsComments)) != 0;

    /// <summary>Descriptive audio for the visually impaired.</summary>
    public bool IsDescriptiveAudio => (StreamFlags & FlagForVisuallyImpaired) != 0;

    /// <summary>A derived duplicate of another track (MakeMKV shows these as nested children): the
    /// embedded lossy core of a lossless stream, or any other derived stream.</summary>
    public bool IsDerivedDuplicate => (StreamFlags & (FlagCoreAudio | FlagDerivedStream)) != 0;

    /// <summary>This lossless track carries an embedded lossy core (DTS core / AC3 in TrueHD).</summary>
    public bool HasEmbeddedCore => (StreamFlags & FlagHasCoreAudio) != 0;

    /// <summary>Forced subtitle track (foreign-dialogue-only subs).</summary>
    public bool IsForcedSubtitle => (StreamFlags & FlagForcedSubtitles) != 0;

    /// <summary>Lossless audio codec (TrueHD / DTS-HD MA / PCM / FLAC), by codec-name heuristic.</summary>
    public bool IsLossless =>
        Type == TrackType.Audio
        && (ContainsAny(CodecLong, "TrueHD", "Master Audio", "FLAC", "PCM")
            || ContainsAny(CodecShort, "TrueHD", "DTS-HD MA", "FLAC", "PCM"));

    private static bool ContainsAny(string value, params string[] needles) =>
        needles.Any(n => value.Contains(n, StringComparison.OrdinalIgnoreCase));
}
