using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Splitting;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Xunit.Abstractions;

namespace Riparr.Tests;

/// <summary>
/// Asks the configured AI about every chapter mark of a real multi-episode title and prints its answers,
/// to check it tells act breaks from episode changes. Opt-in: no-ops unless <c>RIPARR_SPLIT_FILE</c> is set
/// and <c>RIPARR_SPLIT_AI</c> names a provider (Gemini, OpenAI, Custom). The key comes from the provider's
/// environment variable (GEMINI_API_KEY…); <c>RIPARR_SPLIT_MODEL</c> / <c>RIPARR_SPLIT_BASEURL</c> override.
///
///   $env:RIPARR_SPLIT_FILE = 'C:\Temp\split\playall.mkv'
///   $env:RIPARR_SPLIT_AI = 'Gemini'
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~EpisodeSplitAiEval --logger "console;verbosity=detailed"
/// </summary>
public sealed class EpisodeSplitAiEval(ITestOutputHelper output)
{
    [Fact]
    public async Task Judges_every_mark_of_a_real_title()
    {
        if (Environment.GetEnvironmentVariable("RIPARR_SPLIT_FILE") is not { Length: > 0 } file || !File.Exists(file)) return;
        if (Environment.GetEnvironmentVariable("RIPARR_SPLIT_AI") is not { Length: > 0 } provider) return;

        var options = new RiparrOptions();
        options.Ai.Enabled = true;
        options.Ai.Provider = provider;
        if (Environment.GetEnvironmentVariable("RIPARR_SPLIT_MODEL") is { Length: > 0 } model) options.Ai.Model = model;
        if (Environment.GetEnvironmentVariable("RIPARR_SPLIT_BASEURL") is { Length: > 0 } url) options.Ai.BaseUrl = url;
        options.Ai.ReasoningEffort = "low";
        var monitor = TestOptionsMonitor.Of(options);
        var judge = new OpenAiSplitBoundaryJudge(monitor, NullLogger<OpenAiSplitBoundaryJudge>.Instance);
        Assert.True(judge.Enabled, "AI settings incomplete (key?)");
        var tools = new FfmpegFrameExtractor(monitor, NullLogger<FfmpegFrameExtractor>.Instance);

        var raw = (await tools.ReadChapterStartsAsync(file))!;
        var duration = raw[^1] + 60;
        var starts = EpisodeSplitPlanner.CleanStarts(raw, double.MaxValue);
        var dir = Path.Combine(Path.GetTempPath(), "riparr-split-ai");
        Directory.CreateDirectory(dir);

        var signals = new Dictionary<int, BoundarySignal>();
        for (var c = 2; c <= starts.Count; c++)
        {
            var sheet = Path.Combine(dir, $"mark{c:00}.jpg");
            Assert.True(await tools.CreateBoundarySheetAsync(file, starts[c - 1], duration, sheet));
            var answer = await judge.JudgeAsync(await File.ReadAllBytesAsync(sheet),
                new BoundaryQuestion("Smallville", 0, c, starts[c - 1], duration));
            var measured = await tools.MeasureMarkAsync(file, c, starts[c - 1]);
            signals[c] = measured! with { AiEnding = answer?.Ending, AiBeginning = answer?.Beginning };
            output.WriteLine($"chapter {c,2} @ {EpisodeSplitPlanner.Clock(starts[c - 1]),8}: ending {answer?.Ending:0.00} beginning {answer?.Beginning:0.00} — {answer?.Reason}");
        }

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(duration - 60, starts, Signals: signals));
        output.WriteLine($"plan: {plan?.Source} {plan?.Confidence:P0} — {plan?.Reason}");
    }
}
