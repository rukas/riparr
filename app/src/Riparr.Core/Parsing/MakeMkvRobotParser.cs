using System.Text.RegularExpressions;
using Riparr.Core.Models;

namespace Riparr.Core.Parsing;

/// <summary>
/// Parses MakeMKV's robot-mode output (<c>makemkvcon --robot info</c>) into a <see cref="DiscInfo"/>:
/// handles CINFO (disc), TINFO
/// (per-title fields) and MSG (notable messages). Each line is trimmed and matched independently,
/// so a malformed line with no recognized prefix is simply ignored.
/// </summary>
public static partial class MakeMkvRobotParser
{
    public static DiscInfo Parse(string output)
    {
        var discInfo = new DiscInfo();
        var seenErrors = new HashSet<string>();

        // Each robot line carries a record-type prefix; dispatch on it once and parse the one
        // matching shape, rather than trying every field pattern against every line.
        foreach (var lineSpan in (output ?? "").AsSpan().EnumerateLines())
        {
            var line = lineSpan.Trim().ToString();

            if (line.StartsWith("TINFO:", StringComparison.Ordinal))
            {
                // TINFO:idx,attrCode,flags,"value" - a per-title field.
                var m = TinfoLine().Match(line);
                if (!m.Success) continue;
                var title = EnsureTitle(discInfo, int.Parse(m.Groups[1].Value));
                var value = m.Groups[3].Value;
                switch (int.Parse(m.Groups[2].Value))
                {
                    case 2: title.Name = value; break;
                    case 9: title.Duration = value; break;
                    case 10: title.DisplaySize = value; break;                             // human-readable, e.g. "65.7 GB"
                    case 11: if (long.TryParse(value, out var sz)) title.Size = sz; break;  // size in bytes (NOT code 10)
                    case 8: if (int.TryParse(value, out var ch)) title.Chapters = ch; break;
                    case 16: title.SourceFile = value; break;                              // e.g. 00001.mpls
                    case 30: title.SourceDescription = value; break;
                    case 24: title.OriginalTitleId = value; break;                          // DVD title number
                    case 26: title.SegmentMap = value; break;                              // ap_iaSegmentsMap (33 is OrderWeight)
                    case 49: title.Comment = value; break;                                 // BD authoring label
                }
            }
            else if (line.StartsWith("SINFO:", StringComparison.Ordinal))
            {
                // SINFO:titleIdx,streamIdx,attrCode,msgCode,"value" - per-stream (track) attributes.
                var m = SinfoLine().Match(line);
                if (!m.Success) continue;
                ApplyStreamAttribute(
                    discInfo,
                    titleIndex: int.Parse(m.Groups[1].Value),
                    streamIndex: int.Parse(m.Groups[2].Value),
                    code: int.Parse(m.Groups[3].Value),
                    value: m.Groups[4].Value);
            }
            else if (line.StartsWith("CINFO:", StringComparison.Ordinal))
            {
                // CINFO:attrCode,msgCode,"value" - disc-level fields; we keep the type (code 1) and name (code 2).
                var m = CinfoLine().Match(line);
                if (!m.Success) continue;
                switch (m.Groups[1].Value)
                {
                    case "1": discInfo.Type = DiscTypeOf(int.Parse(m.Groups[2].Value), m.Groups[3].Value); break;
                    case "2": discInfo.Name = m.Groups[3].Value; break;
                }
            }
            else if (line.StartsWith("MSG:", StringComparison.Ordinal))
            {
                // MSG:Code,Flags,Count,"Message",... - treat codes 2000-4999 as potential issues
                // (2xxx hardware/OS, 3xxx content/AACS, 4xxx app), minus the 3xxx codes MakeMKV uses for
                // routine scan progress, which every real disc emits by the dozen.
                var m = MsgLine().Match(line);
                if (!m.Success) continue;
                var code = int.Parse(m.Groups[1].Value);
                var text = m.Groups[2].Value;
                if (code >= 2000 && code < 5000 && !InformationalCodes.Contains(code) && seenErrors.Add(text))
                {
                    discInfo.Errors.Add($"{code} - {text}");
                }
            }
        }

        return discInfo;
    }

    // MSG codes in the 2000-4999 range that are routine information, not problems. Listed by code (not
    // the whole 3xxx block) so an unrecognised 3xxx message still surfaces. Seen on real scans:
    private static readonly HashSet<int> InformationalCodes =
    [
        3007, // Using direct disc access mode
        3025, // Title #N has length of N seconds which is less than minimum title length … skipped
        3028, // Title #N was added (N cell(s), h:mm:ss)
        3029, // Audio stream #N is identical to stream #N and was skipped
        3030, // Subtitle stream #N is identical to stream #N and was skipped
        3034, // Audio stream #N in title #N looks empty and was skipped
        3307, // File NNNNN.mpls was added as title #N
        3309, // Title NNNNN.mpls is equal to title NNNNN.mpls and was skipped
        3344, // Using Java runtime from <path>
    ];

    /// <summary>Return title <paramref name="index"/>, growing the list (with correctly-indexed
    /// placeholders) if the disc reported titles out of order or with gaps.</summary>
    private static LocalTitle EnsureTitle(DiscInfo discInfo, int index)
    {
        while (discInfo.Titles.Count <= index)
        {
            discInfo.Titles.Add(new LocalTitle { Index = discInfo.Titles.Count });
        }
        return discInfo.Titles[index];
    }

    // Attribute codes are AP_ItemAttributeId (apdefs.h): 1=Type, 2=Name, 3=LangCode, 4=LangName,
    // 6=CodecShort, 7=CodecLong, 14=AudioChannelsCount, 19=VideoSize, 20=VideoAspectRatio, 22=StreamFlags (AP_AVStreamFlag
    // bitmask: commentary/core/forced…), 30=TreeInfo (the GUI tree caption), 40=ChannelLayoutName.
    private static void ApplyStreamAttribute(DiscInfo discInfo, int titleIndex, int streamIndex, int code, string value)
    {
        // Defensive: SINFO normally follows its title's TINFO block, but grow the list if not.
        var tracks = EnsureTitle(discInfo, titleIndex).Tracks;
        while (tracks.Count <= streamIndex)
        {
            tracks.Add(new LocalTrack { Index = tracks.Count });
        }
        var track = tracks[streamIndex];

        switch (code)
        {
            case 1:
                track.Type = value switch
                {
                    "Video" => TrackType.Video,
                    "Audio" => TrackType.Audio,
                    "Subtitles" => TrackType.Subtitles,
                    _ => TrackType.Unknown,
                };
                break;
            case 2: track.Name = value; break;
            case 3: track.LangCode = value; break;
            case 4: track.LangName = value; break;
            case 6: track.CodecShort = value; break;
            case 7: track.CodecLong = value; break;
            case 14: if (int.TryParse(value, out var ch)) track.Channels = ch; break;
            case 19: track.VideoSize = value; break;
            case 20: track.AspectRatio = value; break;
            case 22: if (int.TryParse(value, out var flags)) track.StreamFlags = flags; break;
            case 30: track.TreeInfo = value; break;
            case 40: track.ChannelLayout = value; break;
        }
    }

    // idx, attrCode, "value" (the flags field between attrCode and the value is ignored).
    [GeneratedRegex(@"^TINFO:(\d+),(\d+),\d+,""(.*)""")]
    private static partial Regex TinfoLine();

    // MakeMKV's disc type (CINFO code 1) in the "DVD" / "Blu-ray" vocabulary the rest of the app uses.
    // The message code is language-independent (6206 "DVD disc", 6209 "Blu-ray disc"); the text is the
    // fallback for a code we haven't seen. Blu-ray here can still be 4K UHD - MakeMKV doesn't say.
    private static string DiscTypeOf(int msgCode, string text) => msgCode switch
    {
        6206 => "DVD",
        6209 => "Blu-ray",
        _ when text.Contains("DVD", StringComparison.OrdinalIgnoreCase) => "DVD",
        _ when text.Contains("Blu-ray", StringComparison.OrdinalIgnoreCase) => "Blu-ray",
        _ => text,
    };

    // attrCode, msgCode, "value".
    [GeneratedRegex(@"^CINFO:(\d+),(\d+),""(.*)""")]
    private static partial Regex CinfoLine();

    // titleIdx, streamIdx, attrCode, "value" (msgCode field ignored).
    [GeneratedRegex(@"^SINFO:(\d+),(\d+),(\d+),\d+,""(.*)""")]
    private static partial Regex SinfoLine();

    // code, "message".
    [GeneratedRegex(@"^MSG:(\d+),\d+,\d+,""([^""]*)""")]
    private static partial Regex MsgLine();
}
