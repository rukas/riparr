using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Riparr.Core.Evidence;

/// <summary>A subtitle stream of a ripped file. <paramref name="Ordinal"/> is its position among the
/// file's subtitle streams (ffmpeg's <c>s:N</c>).</summary>
public sealed record SubtitleStream(int Ordinal, string Codec, string Language, bool Forced)
{
    /// <summary>Text subtitles can be read directly; bitmap ones (PGS, VobSub) must be rendered and read.</summary>
    public bool IsText => Codec is "subrip" or "srt" or "ass" or "ssa" or "mov_text" or "webvtt" or "text";
}

/// <summary>One displayed subtitle event.</summary>
public sealed record SubtitleCue(double Start, double Duration);

/// <summary>
/// Samples a title's dialogue from its subtitles — evidence for telling TV episodes apart, which look
/// alike in a contact sheet. Bitmap subtitles are rendered over their frame at a handful of cues spread
/// across the title, cropped to the bottom third and stacked into one image for the vision model to
/// read. (Overlaying on the decoded picture is required: ffmpeg's sub2video only renders when driven by
/// the same input's video, and filtering that video first drops the subtitle layer.) Text subtitles
/// are read directly.
/// </summary>
public static partial class SubtitleSampler
{
    public const int CueCount = 6;
    public const int StripWidth = 960;

    /// <summary>ffprobe args listing a file's streams as JSON.</summary>
    public static IReadOnlyList<string> StreamsArgs(string input) =>
        ["-v", "error", "-show_entries", "stream=index,codec_type,codec_name:stream_tags=language:stream_disposition=forced", "-of", "json", input];

    /// <summary>Subtitle streams from <see cref="StreamsArgs"/> output.</summary>
    public static List<SubtitleStream> ParseStreams(string json)
    {
        var result = new List<SubtitleStream>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var ordinal = 0;
            foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
            {
                if (s.GetProperty("codec_type").GetString() != "subtitle") continue;
                var lang = s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "";
                var forced = s.TryGetProperty("disposition", out var d) && d.TryGetProperty("forced", out var f) && f.GetInt32() == 1;
                result.Add(new SubtitleStream(ordinal++, s.GetProperty("codec_name").GetString() ?? "", lang, forced));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return result;
    }

    /// <summary>The stream to sample: a full (non-forced) track in a preferred language, else any full track.</summary>
    public static SubtitleStream? Choose(IReadOnlyList<SubtitleStream> streams, IReadOnlyCollection<string> preferredLanguages) =>
        streams.Where(s => !s.Forced)
            .OrderByDescending(s => preferredLanguages.Contains(s.Language, StringComparer.OrdinalIgnoreCase))
            .ThenBy(s => s.Ordinal)
            .FirstOrDefault();

    /// <summary>ffprobe args listing a subtitle stream's packets as "pts,duration,size" lines.</summary>
    public static IReadOnlyList<string> CuesArgs(string input, int ordinal) =>
        ["-v", "error", "-select_streams", $"s:{ordinal}", "-show_entries", "packet=pts_time,duration_time,size", "-of", "csv=p=0", input];

    /// <summary>Displayed cues: bitmap "clear screen" packets are tiny and skipped, as are flashes under 0.4s.</summary>
    public static List<SubtitleCue> ParseCues(string csv)
    {
        var cues = new List<SubtitleCue>();
        foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length < 3
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
                || !int.TryParse(parts[2], out var size))
                continue;
            if (size >= 100 && duration >= 0.4) cues.Add(new SubtitleCue(start, duration));
        }
        return cues;
    }

    /// <summary><see cref="CueCount"/> cues spread evenly across the title's cues.</summary>
    public static List<SubtitleCue> PickCues(IReadOnlyList<SubtitleCue> cues)
    {
        if (cues.Count <= CueCount) return [.. cues];
        return [.. Enumerable.Range(0, CueCount).Select(i => cues[(int)((i + 0.5) * cues.Count / CueCount)])];
    }

    /// <summary>ffmpeg args rendering each picked cue over its frame (seek 2s ahead so the cue's packet
    /// is read), cropping to the bottom third, and stacking the strips into one JPEG.</summary>
    public static IReadOnlyList<string> SheetArgs(string input, int ordinal, IReadOnlyList<SubtitleCue> picks, string output)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        var filter = new StringBuilder();
        for (var i = 0; i < picks.Count; i++)
        {
            var at = picks[i].Start + Math.Min(picks[i].Duration / 2, 1.0);
            var seek = Math.Max(0, at - 2);
            args.AddRange(["-ss", Seconds(seek), "-i", input]);
            filter.Append($"[{i}:v:0][{i}:s:{ordinal}]overlay,trim=start={Seconds(at - seek)},setpts=PTS-STARTPTS,")
                .Append($"crop=iw:ih*0.35:0:ih*0.65,scale={StripWidth}:-2,setsar=1[s{i}];");
        }
        for (var i = 0; i < picks.Count; i++) filter.Append($"[s{i}]");
        filter.Append(picks.Count == 1 ? "null[out]" : $"vstack=inputs={picks.Count}[out]");
        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[out]", "-frames:v", "1", "-update", "1", "-q:v", "4", output]);
        return args;
    }

    /// <summary>ffmpeg args dumping a text subtitle stream as SRT on stdout.</summary>
    public static IReadOnlyList<string> TextArgs(string input, int ordinal) =>
        ["-hide_banner", "-loglevel", "error", "-i", input, "-map", $"0:s:{ordinal}", "-f", "srt", "-"];

    /// <summary>Dialogue lines from SRT, sampled across the title (about 40 lines, tags stripped).</summary>
    public static string SampleSrt(string srt, int maxLines = 40)
    {
        var lines = srt.Split('\n')
            .Select(l => Tags().Replace(l, "").Trim())
            .Where(l => l.Length > 0 && !int.TryParse(l, out _) && !l.Contains("-->", StringComparison.Ordinal))
            .ToList();
        if (lines.Count <= maxLines) return string.Join('\n', lines);
        return string.Join('\n', Enumerable.Range(0, maxLines).Select(i => lines[i * lines.Count / maxLines]));
    }

    private static string Seconds(double s) => Math.Max(0, s).ToString("0.###", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"<[^>]+>|\{[^}]*\}")]
    private static partial Regex Tags();
}
