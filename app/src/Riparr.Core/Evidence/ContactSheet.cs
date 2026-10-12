using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Riparr.Core.Evidence;

/// <summary>
/// How a title's contact sheet is built: nine frames spread across the title — the last one ~5s
/// before the end, where trailers show their title card — each cropped of letterbox bars, scaled to
/// <see cref="TileWidth"/> (display-aspect corrected, so anamorphic DVD comes out right) and tiled
/// 3×3. The command line was proven in the phase-0 spike: ~0.3s per DVD title, ~1.5s per 1080p
/// Blu-ray title, independent of length (each frame is a fast seek: <c>-ss</c> before <c>-i</c>).
/// </summary>
public static partial class ContactSheet
{
    public const int TileWidth = 320;
    public const int FrameCount = 9;

    /// <summary>Seconds into the title for each frame: eight spread over the body, then one ~5s from the
    /// end. Short titles (under 2 minutes) spread over more of their length.</summary>
    public static double[] FrameTimes(double duration)
    {
        if (duration <= 0) return [.. Enumerable.Repeat(0.0, FrameCount)];
        var last = Math.Max(0, duration - (duration < 20 ? 1 : 5));
        var (start, end) = duration < 120 ? (0.02, 0.92) : (0.04, 0.88);
        var step = (end - start) / (FrameCount - 2);
        var body = Enumerable.Range(0, FrameCount - 1)
            .Select(i => Math.Min(duration * (start + i * step), Math.Max(0, last - 0.5)));
        return [.. body, last];
    }

    /// <summary>Points sampled for letterbox detection (a single dark scene would over-crop).</summary>
    public static double[] CropProbeTimes(double duration) => [duration * 0.25, duration * 0.5, duration * 0.75];

    /// <summary>ffmpeg args that print <c>cropdetect</c> suggestions for a few frames at <paramref name="at"/>.</summary>
    public static IReadOnlyList<string> CropDetectArgs(string input, double at) =>
    [
        "-hide_banner", "-nostats", "-ss", Seconds(at), "-i", input,
        "-map", "0:v:0", "-vf", "cropdetect=limit=24:round=2:reset=0", "-frames:v", "12", "-an", "-sn", "-f", "null", "-",
    ];

    /// <summary>The last <c>crop=w:h:x:y</c> cropdetect printed, or null.</summary>
    public static Crop? ParseCrop(string stderr)
    {
        var matches = CropLine().Matches(stderr);
        if (matches.Count == 0) return null;
        var m = matches[^1];
        return new Crop(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
            int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value));
    }

    /// <summary>The least aggressive of the probed crops, if it removes a real letterbox/pillarbox (at
    /// least 8% of the frame); otherwise null (keep the full frame).</summary>
    public static Crop? ChooseCrop(IEnumerable<Crop?> probes, int width, int height)
    {
        var widest = probes.OfType<Crop>()
            .Where(c => c.Width > width / 4 && c.Height > height / 4)
            .OrderByDescending(c => (long)c.Width * c.Height)
            .FirstOrDefault();
        if (widest is null || width <= 0 || height <= 0) return null;
        return (double)widest.Width * widest.Height / ((double)width * height) <= 0.92 ? widest : null;
    }

    /// <summary>ffmpeg args for the sheet: nine seeking inputs → first frame of each → crop → scale →
    /// concat → 3×3 tile → one JPEG.</summary>
    public static IReadOnlyList<string> SheetArgs(string input, double duration, string output, Crop? crop)
    {
        var times = FrameTimes(duration);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var t in times) args.AddRange(["-ss", Seconds(t), "-i", input]);

        var cropFilter = crop is null ? "" : $"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y},";
        var filter = new StringBuilder();
        for (var i = 0; i < times.Length; i++)
            filter.Append($"[{i}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,{cropFilter}")
                .Append($"scale={TileWidth}:trunc({TileWidth}/dar/2)*2,setsar=1[f{i}];");
        for (var i = 0; i < times.Length; i++) filter.Append($"[f{i}]");
        filter.Append($"concat=n={times.Length}:v=1:a=0,tile=3x3:padding=4:color=black[out]");

        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[out]", "-frames:v", "1", "-q:v", "4", output]);
        return args;
    }

    private static string Seconds(double s) => Math.Max(0, s).ToString("0.###", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"crop=(\d+):(\d+):(\d+):(\d+)")]
    private static partial Regex CropLine();
}

/// <summary>A crop rectangle in the source frame's pixels.</summary>
public sealed record Crop(int Width, int Height, int X, int Y);
