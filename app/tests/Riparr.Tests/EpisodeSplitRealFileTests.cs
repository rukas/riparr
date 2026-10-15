using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Splitting;
using Riparr.Infrastructure.Evidence;
using Xunit.Abstractions;

namespace Riparr.Tests;

/// <summary>
/// The whole local pipeline (ffprobe chapters → ffmpeg fades/silence per mark → planner → stream-copy
/// cut) on a real title holding two episodes. Opt-in: it no-ops unless <c>RIPARR_SPLIT_FILE</c> points
/// at such an MKV (and <c>RIPARR_SPLIT_EXPECT</c> lists the chapters the episodes start at, e.g. "1,7").
///
///   $env:RIPARR_SPLIT_FILE = 'C:\Temp\split\playall.mkv'
///   $env:RIPARR_SPLIT_EXPECT = '1,7'
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~EpisodeSplitRealFileTests --logger "console;verbosity=detailed"
///
/// Built and checked on Smallville S01E02 + S01E03 (DVD remuxes) joined with their chapters.
/// </summary>
public sealed class EpisodeSplitRealFileTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Measures_plans_and_cuts_a_real_two_episode_title()
    {
        if (Environment.GetEnvironmentVariable("RIPARR_SPLIT_FILE") is not { Length: > 0 } file || !File.Exists(file)) return;
        var expect = (Environment.GetEnvironmentVariable("RIPARR_SPLIT_EXPECT") ?? "1,7").Split(',').Select(int.Parse).ToList();
        var tools = new FfmpegFrameExtractor(TestOptionsMonitor.Of(new RiparrOptions()), NullLogger<FfmpegFrameExtractor>.Instance);

        var clock = Stopwatch.StartNew();
        var raw = await tools.ReadChapterStartsAsync(file);
        Assert.NotNull(raw);
        var duration = await DurationAsync(file);
        var starts = EpisodeSplitPlanner.CleanStarts(raw!, duration);
        var signals = new Dictionary<int, BoundarySignal>();
        for (var c = 2; c <= starts.Count; c++)
        {
            var s = await tools.MeasureMarkAsync(file, c, starts[c - 1]);
            Assert.NotNull(s);
            signals[c] = s!;
            output.WriteLine($"chapter {c,2} @ {EpisodeSplitPlanner.Clock(starts[c - 1]),8}: black {s!.BlackSeconds,6:0.00}s  silence {s.SilenceSeconds,5:0.00}s");
        }
        output.WriteLine($"measured {starts.Count - 1} marks in {clock.Elapsed.TotalSeconds:0.0}s");

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(duration, starts, Signals: signals));
        Assert.NotNull(plan);
        output.WriteLine($"plan: {plan!.Source} {plan.Confidence:P0} — {plan.Reason}");
        Assert.Equal(expect, plan.StartChapters);

        var dir = Path.Combine(Path.GetTempPath(), "riparr-split-test");
        Directory.CreateDirectory(dir);
        var sheet = Path.Combine(dir, "mark.jpg");
        Assert.True(await tools.CreateBoundarySheetAsync(file, plan.Parts[1].Start, duration, sheet));

        clock.Restart();
        for (var i = 0; i < plan.Parts.Count; i++)
        {
            var part = plan.Parts[i];
            var target = Path.Combine(dir, $"part{i + 1}.mkv");
            var last = i == plan.Parts.Count - 1;
            Assert.True(await tools.CutAsync(file, part.Start, last ? null : part.End, duration, raw!, target));
            var cutLength = await DurationAsync(target);
            var cutChapters = await tools.ReadChapterStartsAsync(target);
            output.WriteLine($"part {i + 1}: {EpisodeSplitPlanner.Clock(cutLength)} ({part.Seconds:0.0}s planned), chapters {string.Join(" ", cutChapters!.Select(c => c.ToString("0.0")))}");
            Assert.InRange(cutLength, part.Seconds - 1, part.Seconds + 1);
            Assert.Equal(0, cutChapters![0], 1);
            Assert.Equal(part.LastChapter - part.FirstChapter + 1, cutChapters.Count);
        }
        output.WriteLine($"cut in {clock.Elapsed.TotalSeconds:0.0}s; files in {dir}");
    }

    private static async Task<double> DurationAsync(string file)
    {
        var psi = new ProcessStartInfo("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return double.Parse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
