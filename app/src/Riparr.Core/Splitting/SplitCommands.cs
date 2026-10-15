using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Riparr.Core.Splitting;

/// <summary>
/// The ffmpeg/ffprobe command lines behind episode splitting, and the parsing of what they print. Pure,
/// so it's tested without ffmpeg. Proven on a real two-episode DVD title: a stream copy from the chapter
/// time takes seconds and starts on a keyframe within a frame of the original episode.
/// </summary>
public static partial class SplitCommands
{
    /// <summary>Seconds either side of a chapter mark that are measured for fades and silence.</summary>
    public const double MeasureWindow = 8;

    // A run "touches" the mark when it starts or ends within this many seconds of it.
    private const double Touch = 1.0;

    public static IReadOnlyList<string> ChaptersArgs(string input) =>
        ["-v", "error", "-show_chapters", "-of", "json", input];

    /// <summary>Chapter start times from ffprobe's JSON, in order; null when it can't be read.</summary>
    public static IReadOnlyList<double>? ParseChapters(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("chapters", out var chapters)) return [];
            return chapters.EnumerateArray()
                .Select(c => double.Parse(c.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture))
                .Order()
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Where the measuring window starts for a mark at <paramref name="at"/>.</summary>
    public static double WindowStart(double at) => Math.Max(0, at - MeasureWindow);

    /// <summary>ffmpeg args that print <c>blackdetect</c> and <c>silencedetect</c> lines for the window
    /// around a chapter mark (the first video and, when there is one, the first audio stream).</summary>
    public static IReadOnlyList<string> MeasureArgs(string input, double at) =>
    [
        "-hide_banner", "-nostats", "-ss", Seconds(WindowStart(at)), "-t", Seconds(2 * MeasureWindow), "-i", input,
        "-map", "0:v:0", "-map", "0:a:0?",
        "-vf", "blackdetect=d=0.1:pix_th=0.10", "-af", "silencedetect=n=-45dB:d=0.3",
        "-f", "null", "-",
    ];

    /// <summary>
    /// The black run and the silent run touching the mark, in seconds (0 when there is none). Times in
    /// ffmpeg's output are relative to the window, where the mark sits at <paramref name="markOffset"/>.
    /// A run still going when the window ends is counted up to the window's end.
    /// </summary>
    public static (double Black, double Silence) ParseMeasure(string stderr, double markOffset)
    {
        var windowEnd = markOffset + MeasureWindow;
        bool Touches(double start, double end) => start <= markOffset + Touch && end >= markOffset - Touch;

        var black = BlackLine().Matches(stderr)
            .Select(m => (Start: Num(m.Groups[1].Value), End: Num(m.Groups[2].Value)))
            .Where(r => Touches(r.Start, r.End))
            .Select(r => r.End - r.Start)
            .DefaultIfEmpty(0)
            .Max();

        var silence = 0.0;
        double? open = null;
        foreach (Match m in SilenceLine().Matches(stderr))
        {
            if (m.Groups["start"].Success)
            {
                open = Num(m.Groups["start"].Value);
                continue;
            }
            var end = Num(m.Groups["end"].Value);
            var start = open ?? end - Num(m.Groups["dur"].Value);
            open = null;
            if (Touches(start, end)) silence = Math.Max(silence, end - start);
        }
        if (open is double unfinished && Touches(unfinished, windowEnd)) silence = Math.Max(silence, windowEnd - unfinished);

        return (Math.Round(black, 3), Math.Round(silence, 3));
    }

    /// <summary>Seconds from the mark for the boundary sheet's frames: three before it (top row), three
    /// after it (bottom row).</summary>
    public static readonly double[] BoundaryOffsets = [-25, -12, -3, 2, 10, 25];

    /// <summary>ffmpeg args for a 3×2 sheet around a chapter mark: what ends just before it on top, what
    /// starts just after it below. Same tiles as the contact sheets.</summary>
    public static IReadOnlyList<string> BoundarySheetArgs(string input, double at, double duration, string output)
    {
        var times = BoundaryOffsets.Select(o => Math.Clamp(at + o, 0, Math.Max(0, duration - 1))).ToList();
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var t in times) args.AddRange(["-ss", Seconds(t), "-i", input]);

        var width = Evidence.ContactSheet.TileWidth;
        var filter = new StringBuilder();
        for (var i = 0; i < times.Count; i++)
            filter.Append($"[{i}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,")
                .Append($"scale={width}:trunc({width}/dar/2)*2,setsar=1[f{i}];");
        for (var i = 0; i < times.Count; i++) filter.Append($"[f{i}]");
        filter.Append($"concat=n={times.Count}:v=1:a=0,tile=3x2:padding=4:color=black[out]");

        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[out]", "-frames:v", "1", "-q:v", "4", output]);
        return args;
    }

    /// <summary>An ffmetadata file giving a part its own chapters: the title's chapter starts that fall
    /// inside the part, made relative to its start. (A stream copy would otherwise keep every chapter of
    /// the whole title, or pile the earlier ones up at zero.)</summary>
    public static string ChapterMetadata(IReadOnlyList<double> titleChapterStarts, double start, double end)
    {
        var inside = titleChapterStarts.Where(s => s >= start - 0.5 && s < end - 1).Select(s => Math.Max(0, s - start)).ToList();
        if (inside.Count == 0 || inside[0] > 0.5) inside.Insert(0, 0);
        else inside[0] = 0;

        var sb = new StringBuilder(";FFMETADATA1\n");
        for (var i = 0; i < inside.Count; i++)
        {
            var from = (long)Math.Round(inside[i] * 1000);
            var to = (long)Math.Round((i + 1 < inside.Count ? inside[i + 1] : end - start) * 1000);
            sb.Append("[CHAPTER]\nTIMEBASE=1/1000\n")
                .Append("START=").Append(from).Append('\n')
                .Append("END=").Append(to).Append('\n')
                .Append("title=Chapter ").Append((i + 1).ToString("00", CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>ffmpeg args that copy <paramref name="start"/>..<paramref name="end"/> of a title into its own
    /// file, every stream kept, no re-encoding, with the chapters from <paramref name="metadataPath"/>.
    /// The cut starts on the keyframe at the chapter mark (DVD chapters start on one).</summary>
    public static IReadOnlyList<string> CutArgs(string input, double start, double? end, string metadataPath, string output)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        if (start > 0) args.AddRange(["-ss", Seconds(start)]);
        if (end is double e) args.AddRange(["-to", Seconds(e)]);
        args.AddRange(["-i", input, "-i", metadataPath, "-map", "0", "-map_chapters", "1", "-map_metadata", "0",
            "-c", "copy", "-avoid_negative_ts", "make_zero", output]);
        return args;
    }

    private static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    private static string Seconds(double s) => Math.Max(0, s).ToString("0.###", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"black_start:\s*([\d.]+)\s+black_end:\s*([\d.]+)")]
    private static partial Regex BlackLine();

    [GeneratedRegex(@"silence_start:\s*(?<start>-?[\d.]+)|silence_end:\s*(?<end>[\d.]+)\s*\|\s*silence_duration:\s*(?<dur>[\d.]+)")]
    private static partial Regex SilenceLine();
}
