using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Splitting;

namespace Riparr.Infrastructure.Evidence;

/// <summary>
/// <see cref="IFrameExtractor"/> over the ffmpeg/ffprobe CLIs: <c>Tools:FfmpegPath</c> when set, else
/// whatever <c>ffmpeg</c> is on PATH (the Docker image installs it). ffprobe is taken from next to a
/// configured ffmpeg, else PATH.
/// </summary>
public sealed class FfmpegFrameExtractor(IOptionsMonitor<RiparrOptions> options, ILogger<FfmpegFrameExtractor> logger)
    : IFrameExtractor, IEpisodeSplitTools
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    // A cut copies a whole episode (gigabytes, possibly across the network).
    private static readonly TimeSpan CutTimeout = TimeSpan.FromMinutes(30);

    private string Ffmpeg => options.CurrentValue.Tools.FfmpegPath is { Length: > 0 } p ? p : "ffmpeg";

    private string Ffprobe
    {
        get
        {
            if (options.CurrentValue.Tools.FfmpegPath is not { Length: > 0 } configured) return "ffprobe";
            var sibling = Path.Combine(Path.GetDirectoryName(configured) ?? "", "ffprobe" + Path.GetExtension(configured));
            return File.Exists(sibling) ? sibling : "ffprobe";
        }
    }

    public async Task<string?> GetVersionAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(Ffmpeg, ["-hide_banner", "-version"], ct);
        return result is { ExitCode: 0 } ? result.Stdout.Split('\n')[0].Trim() : null;
    }

    public async Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default)
    {
        var probe = await ProbeAsync(videoPath, ct);
        if (probe is null) return false;
        var (duration, width, height) = probe.Value;

        var crops = new List<Crop?>();
        foreach (var at in ContactSheet.CropProbeTimes(duration))
        {
            var detect = await RunAsync(Ffmpeg, ContactSheet.CropDetectArgs(videoPath, at), ct);
            crops.Add(detect is { ExitCode: 0 } ? ContactSheet.ParseCrop(detect.Stderr) : null);
        }
        var crop = ContactSheet.ChooseCrop(crops, width, height);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temp = outputPath + ".tmp.jpg";
        var sheet = await RunAsync(Ffmpeg, ContactSheet.SheetArgs(videoPath, duration, temp, crop), ct);
        if (sheet is not { ExitCode: 0 } || !File.Exists(temp))
        {
            logger.LogWarning("ffmpeg couldn't build a contact sheet for {File}: {Error}", videoPath, sheet?.Stderr.Trim());
            TryDelete(temp);
            return false;
        }
        File.Move(temp, outputPath, overwrite: true);
        return true;
    }

    public async Task<SubtitleSample?> SampleSubtitlesAsync(
        string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default)
    {
        var streams = await RunAsync(Ffprobe, SubtitleSampler.StreamsArgs(videoPath), ct);
        if (streams is not { ExitCode: 0 } || SubtitleSampler.Choose(SubtitleSampler.ParseStreams(streams.Stdout), preferredLanguages) is not { } track)
            return null;

        if (track.IsText)
        {
            var srt = await RunAsync(Ffmpeg, SubtitleSampler.TextArgs(videoPath, track.Ordinal), ct);
            var text = srt is { ExitCode: 0 } ? SubtitleSampler.SampleSrt(srt.Stdout) : "";
            return text.Length == 0 ? null : new SubtitleSample(track.Language, false, text);
        }

        var cues = await RunAsync(Ffprobe, SubtitleSampler.CuesArgs(videoPath, track.Ordinal), ct);
        var picks = cues is { ExitCode: 0 } ? SubtitleSampler.PickCues(SubtitleSampler.ParseCues(cues.Stdout)) : [];
        if (picks.Count == 0) return null;

        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        var temp = imagePath + ".tmp.jpg";
        var sheet = await RunAsync(Ffmpeg, SubtitleSampler.SheetArgs(videoPath, track.Ordinal, picks, temp), ct);
        if (sheet is not { ExitCode: 0 } || !File.Exists(temp))
        {
            logger.LogDebug("ffmpeg couldn't render subtitles of {File}: {Error}", videoPath, sheet?.Stderr.Trim());
            TryDelete(temp);
            return null;
        }
        File.Move(temp, imagePath, overwrite: true);
        return new SubtitleSample(track.Language, true, null);
    }

    public async Task<IReadOnlyList<double>?> ReadChapterStartsAsync(string videoPath, CancellationToken ct = default)
    {
        var result = await RunAsync(Ffprobe, SplitCommands.ChaptersArgs(videoPath), ct);
        return result is { ExitCode: 0 } ? SplitCommands.ParseChapters(result.Stdout) : null;
    }

    public async Task<BoundarySignal?> MeasureMarkAsync(string videoPath, int chapter, double at, CancellationToken ct = default)
    {
        var result = await RunAsync(Ffmpeg, SplitCommands.MeasureArgs(videoPath, at), ct);
        if (result is not { ExitCode: 0 }) return null;
        var (black, silence) = SplitCommands.ParseMeasure(result.Stderr, at - SplitCommands.WindowStart(at));
        return new BoundarySignal(chapter, black, silence);
    }

    public async Task<bool> CreateBoundarySheetAsync(string videoPath, double at, double duration, string outputPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temp = outputPath + ".tmp.jpg";
        var sheet = await RunAsync(Ffmpeg, SplitCommands.BoundarySheetArgs(videoPath, at, duration, temp), ct);
        if (sheet is not { ExitCode: 0 } || !File.Exists(temp))
        {
            logger.LogDebug("ffmpeg couldn't picture the mark at {At}s of {File}: {Error}", at, videoPath, sheet?.Stderr.Trim());
            TryDelete(temp);
            return false;
        }
        File.Move(temp, outputPath, overwrite: true);
        return true;
    }

    public async Task<bool> CutAsync(string videoPath, double start, double? end, double duration, IReadOnlyList<double> chapterStarts,
        string outputPath, CancellationToken ct = default)
    {
        var metadata = outputPath + ".chapters.txt";
        var temp = Path.Combine(Path.GetDirectoryName(outputPath)!, Path.GetFileNameWithoutExtension(outputPath) + ".tmp.mkv");
        try
        {
            await File.WriteAllTextAsync(metadata,
                SplitCommands.ChapterMetadata(chapterStarts, start, end ?? duration), ct);
            var cut = await RunAsync(Ffmpeg, SplitCommands.CutArgs(videoPath, start, end, metadata, temp), ct, CutTimeout);
            if (cut is not { ExitCode: 0 } || !File.Exists(temp))
            {
                logger.LogWarning("ffmpeg couldn't cut {Start}-{End}s of {File}: {Error}", start, end, videoPath, cut?.Stderr.Trim());
                TryDelete(temp);
                return false;
            }
            File.Move(temp, outputPath, overwrite: true);
            return true;
        }
        finally
        {
            TryDelete(metadata);
        }
    }

    private async Task<(double Duration, int Width, int Height)?> ProbeAsync(string videoPath, CancellationToken ct)
    {
        var result = await RunAsync(Ffprobe,
        [
            "-v", "error", "-select_streams", "v:0",
            "-show_entries", "format=duration:stream=width,height", "-of", "json", videoPath,
        ], ct);
        if (result is not { ExitCode: 0 }) return null;
        try
        {
            using var doc = JsonDocument.Parse(result.Stdout);
            var duration = double.Parse(
                doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
            var stream = doc.RootElement.GetProperty("streams")[0];
            return (duration, stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException
                                       or IndexOutOfRangeException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    private async Task<ProcessResult?> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? limit = null)
    {
        var timeLimit = limit ?? Timeout;
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogDebug(ex, "Couldn't start {Exe}", exe);
            return null;
        }
        if (process is null) return null;

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(timeLimit);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return new ProcessResult(process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested) throw;
                logger.LogWarning("{Exe} timed out after {Timeout}", exe, timeLimit);
                return null;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
