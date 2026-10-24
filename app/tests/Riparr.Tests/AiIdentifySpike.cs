using System.ClientModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Xunit.Abstractions;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat;

#pragma warning disable OPENAI001 // ReasoningEffortLevel is marked experimental in the OpenAI SDK

namespace Riparr.Tests;

/// <summary>
/// THROWAWAY spike for the AI-identification work (phase 0). It is <b>not</b> part of the normal suite: each test
/// no-ops (passes) unless its env vars are set, so CI never needs ffmpeg, rips or a network.
///
/// 1. <see cref="Contact_sheets_from_rips"/>: ffmpeg 3×3 contact sheet per MKV, timed. Validates
///    the phase-3 command line (fast <c>-ss</c> before <c>-i</c>, <c>concat</c> + <c>tile</c>).
/// 2. <see cref="Gemini_classifies_contact_sheets"/>: sends each sheet + title metadata to Gemini's
///    OpenAI-compatible endpoint through <c>Microsoft.Extensions.AI.OpenAI</c> (<see cref="IChatClient"/>)
///    with a <c>json_schema</c> response format, and logs tokens/latency/JSON per model. A text-only
///    baseline call per model gives the image's own token cost (image call minus baseline).
///
/// Both write a markdown report next to the sheets (<c>report-*.md</c>).
///
/// How to run (PowerShell):
///   $env:RIPARR_SPIKE_RIPS = 'C:\Temp\rips\_identify\MOUSE_HUNT ()'   # ;-separated dirs of MKVs
///   $env:RIPARR_SPIKE_OUT  = 'C:\Temp\riparr-spike'                    # sheets + reports
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~AiIdentifySpike --logger "console;verbosity=detailed"
/// The Gemini test needs GEMINI_API_KEY (process env, or the Windows User scope). Optional:
///   RIPARR_SPIKE_MODELS   (;-separated, default gemini-flash-latest)
///   RIPARR_SPIKE_REASONING (none|minimal|low|medium|high; unset = provider default)
///   RIPARR_SPIKE_BASEURL  (default Gemini's OpenAI endpoint)
///   RIPARR_FFMPEG         (default ffmpeg on PATH; ffprobe is looked up next to it)
/// </summary>
public sealed class AiIdentifySpike(ITestOutputHelper output)
{
    private const string GeminiOpenAiBase = "https://generativelanguage.googleapis.com/v1beta/openai/";
    private const int TileWidth = 320;

    private static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v) && OperatingSystem.IsWindows())
            v = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static string OutDir => Env("RIPARR_SPIKE_OUT") ?? Path.Combine(Path.GetTempPath(), "riparr-spike");
    private static string Ffmpeg => Env("RIPARR_FFMPEG") ?? "ffmpeg";
    private static string Ffprobe => Ffmpeg == "ffmpeg"
        ? "ffprobe"
        : Path.Combine(Path.GetDirectoryName(Ffmpeg)!, "ffprobe" + Path.GetExtension(Ffmpeg));

    // ------------------------------------------------------------------------------------------
    // 1) Contact sheets
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Contact_sheets_from_rips()
    {
        var rips = Env("RIPARR_SPIKE_RIPS");
        if (rips is null)
        {
            output.WriteLine("SKIPPED: set RIPARR_SPIKE_RIPS to run the contact-sheet spike.");
            return;
        }

        var report = new StringBuilder("| disc | title | duration | video | sheet | KB | extract s |\n|---|---|---|---|---|---|---|\n");
        foreach (var dir in rips.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.TrimEnd('\\', '/');
            var leaf = Path.GetFileName(trimmed);
            // "Disc 01" alone collides across releases; prefix the release folder.
            var disc = SanitizeName(leaf.StartsWith("Disc", StringComparison.OrdinalIgnoreCase)
                ? $"{Path.GetFileName(Path.GetDirectoryName(trimmed))}_{leaf}"
                : leaf);
            var sheetDir = Path.Combine(OutDir, disc);
            Directory.CreateDirectory(sheetDir);

            foreach (var mkv in Directory.EnumerateFiles(dir, "*.mkv").Order())
            {
                var (duration, video) = await ProbeAsync(mkv);
                var sheet = Path.Combine(sheetDir, Path.GetFileNameWithoutExtension(mkv).Split(' ')[0] + ".jpg");
                var sw = Stopwatch.StartNew();
                await RunAsync(Ffmpeg, ContactSheetArgs(mkv, duration, sheet));
                sw.Stop();

                await File.WriteAllTextAsync(Path.ChangeExtension(sheet, ".json"),
                    JsonSerializer.Serialize(new SheetMeta(Path.GetFileName(mkv), duration, video)));
                var kb = new FileInfo(sheet).Length / 1024.0;
                var line = $"| {disc} | {Path.GetFileName(mkv)} | {TimeSpan.FromSeconds(duration):h\\:mm\\:ss} | {video} | {Path.GetFileName(sheet)} | {kb:0} | {sw.Elapsed.TotalSeconds:0.00} |";
                output.WriteLine(line);
                report.AppendLine(line);
            }
        }

        Directory.CreateDirectory(OutDir);
        await File.WriteAllTextAsync(Path.Combine(OutDir, "report-sheets.md"), report.ToString());
    }

    /// <summary>Frame times: 8 spread across the body plus one ~5s before the end (trailers end on a title card).</summary>
    internal static double[] FrameTimes(double duration)
    {
        var last = Math.Max(0, duration - 5);
        var body = Enumerable.Range(0, 8).Select(i => Math.Min(duration * (0.04 + i * 0.12), Math.Max(0, last - 1)));
        return [.. body, last];
    }

    private static List<string> ContactSheetArgs(string mkv, double duration, string sheet)
    {
        var times = FrameTimes(duration);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        foreach (var t in times)
            args.AddRange(["-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", mkv]);

        // Each input: first decoded frame after the seek, display-aspect corrected (DVD is anamorphic),
        // scaled to the tile width; then concat the 9 single frames and tile them.
        var filter = new StringBuilder();
        for (var i = 0; i < times.Length; i++)
            filter.Append($"[{i}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,scale={TileWidth}:trunc({TileWidth}/dar/2)*2,setsar=1[f{i}];");
        for (var i = 0; i < times.Length; i++) filter.Append($"[f{i}]");
        filter.Append($"concat=n={times.Length}:v=1:a=0,tile=3x3:padding=4:color=black[out]");

        args.AddRange(["-filter_complex", filter.ToString(), "-map", "[out]", "-frames:v", "1", "-q:v", "4", sheet]);
        return args;
    }

    private static async Task<(double Duration, string Video)> ProbeAsync(string mkv)
    {
        var json = await RunAsync(Ffprobe, ["-v", "error", "-select_streams", "v:0",
            "-show_entries", "format=duration:stream=codec_name,width,height", "-of", "json", mkv]);
        using var doc = JsonDocument.Parse(json);
        var duration = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        var s = doc.RootElement.GetProperty("streams")[0];
        return (duration, $"{s.GetProperty("codec_name").GetString()} {s.GetProperty("width")}x{s.GetProperty("height")}");
    }

    private static async Task<string> RunAsync(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{exe} exited {p.ExitCode}: {await stderr}");
        return await stdout;
    }

    // ------------------------------------------------------------------------------------------
    // 2) Gemini via the OpenAI-compatible endpoint
    // ------------------------------------------------------------------------------------------

    private const string SystemPrompt = """
        You identify titles ripped from a DVD or Blu-ray so they can be named for a Plex library.
        You get one title at a time: its metadata and a 3x3 contact sheet of frames taken in order
        across the title (the last frame is ~5 seconds before the end, where trailers usually show
        a title card). Describe what is on screen and classify the title. Read any on-screen text
        (title cards, captions, logos, "coming soon", studio cards) exactly as written. Base the
        kind on evidence; use a low confidence when the frames are ambiguous.
        """;

    private static readonly JsonElement TitleSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "kind": {
              "type": "string",
              "enum": ["main_feature", "episode", "trailer", "teaser", "featurette", "behind_the_scenes",
                       "deleted_scene", "interview", "music_video", "short", "gag_reel", "promo_or_ad",
                       "studio_logo_or_warning", "menu_background", "other"]
            },
            "on_screen_text": { "type": "string", "description": "Legible text from the frames, verbatim; empty if none." },
            "description": { "type": "string", "description": "One sentence on what the title shows." },
            "suggested_name": { "type": "string", "description": "Short human name for the title, e.g. the trailer's film title." },
            "confidence": { "type": "number", "description": "0 to 1." }
          },
          "required": ["kind", "on_screen_text", "description", "suggested_name", "confidence"]
        }
        """).RootElement;

    [Fact]
    public async Task Gemini_classifies_contact_sheets()
    {
        var key = Env("GEMINI_API_KEY");
        if (key is null || !Directory.Exists(OutDir))
        {
            output.WriteLine("SKIPPED: set GEMINI_API_KEY and run Contact_sheets_from_rips first (RIPARR_SPIKE_OUT).");
            return;
        }

        var baseUrl = Env("RIPARR_SPIKE_BASEURL") ?? GeminiOpenAiBase;
        var models = (Env("RIPARR_SPIKE_MODELS") ?? "gemini-flash-latest").Split(';', StringSplitOptions.RemoveEmptyEntries);
        var reasoning = Env("RIPARR_SPIKE_REASONING");
        var openAi = new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = new Uri(baseUrl), NetworkTimeout = TimeSpan.FromMinutes(3) });

        // Free-tier limits are per model per minute (3.8 Flash 5 RPM / 20 RPD, 3.5 Flash Lite 15 RPM):
        // pace client-side and skip the baseline when the daily budget is tight.
        var rpm = int.TryParse(Env("RIPARR_SPIKE_RPM"), out var n) ? n : 14;
        var skipBaseline = Env("RIPARR_SPIKE_BASELINE") == "0";
        var only = Env("RIPARR_SPIKE_ONLY");
        var sheets = Directory.EnumerateFiles(OutDir, "*.jpg", SearchOption.AllDirectories).Order()
            .Where(f => only is null || f.Contains(only, StringComparison.OrdinalIgnoreCase)).ToList();
        var report = new StringBuilder($"reasoning={reasoning ?? "default"}\n\n| model | sheet | in tok | out tok | total tok | img tok | s | kind | conf | name | text |\n|---|---|---|---|---|---|---|---|---|---|\n");

        foreach (var model in models)
        {
            IChatClient chat = openAi.GetChatClient(model).AsIChatClient();

            // Text-only baseline with the same prompt shape, so image tokens = image call − baseline.
            var pacer = new Pacer(rpm);
            var baselineIn = 0L;
            if (!skipBaseline)
            {
                await pacer.WaitAsync();
                var baseline = await CallAsync(chat, Messages("disc", "title00.jpg", 60, image: null), Options(reasoning));
                baselineIn = baseline.Usage?.InputTokenCount ?? 0;
            }
            output.WriteLine($"[{model}] baseline input tokens: {baselineIn}");

            foreach (var sheet in sheets)
            {
                var disc = Path.GetFileName(Path.GetDirectoryName(sheet)!);
                await pacer.WaitAsync();
                var sw = Stopwatch.StartNew();
                ChatResponse r;
                try
                {
                    r = await CallAsync(chat,
                        Messages(disc, Path.GetFileName(sheet), ReadMeta(sheet).Duration, await File.ReadAllBytesAsync(sheet)),
                        Options(reasoning));
                }
                catch (Exception ex)
                {
                    output.WriteLine($"[{model}] {disc}/{Path.GetFileName(sheet)} FAILED: {ex.Message}");
                    report.AppendLine($"| {model} | {disc}/{Path.GetFileName(sheet)} | FAILED: {ex.Message.ReplaceLineEndings(" ")} |");
                    continue;
                }
                sw.Stop();

                var inTok = r.Usage?.InputTokenCount ?? 0;
                var outTok = r.Usage?.OutputTokenCount ?? 0;
                // Gemini's OpenAI endpoint leaves thinking tokens out of completion_tokens but bills them;
                // total − input − output is the thinking spend.
                var totalTok = r.Usage?.TotalTokenCount ?? 0;
                var extra = r.Usage?.AdditionalCounts is { Count: > 0 } ac ? string.Join(",", ac.Select(kv => $"{kv.Key}={kv.Value}")) : "";
                output.WriteLine($"[{model}] {disc}/{Path.GetFileName(sheet)} in={inTok} out={outTok} {extra} {sw.Elapsed.TotalSeconds:0.0}s\n{r.Text}");

                string kind = "?", conf = "?", name = "?", text = "?";
                try
                {
                    using var doc = JsonDocument.Parse(StripFence(r.Text));
                    var root = doc.RootElement;
                    kind = root.GetProperty("kind").GetString()!;
                    conf = root.GetProperty("confidence").GetDouble().ToString("0.00", CultureInfo.InvariantCulture);
                    name = root.GetProperty("suggested_name").GetString()!;
                    text = root.GetProperty("on_screen_text").GetString()!;
                }
                catch (Exception ex) { kind = $"BAD JSON ({ex.GetType().Name})"; }

                report.AppendLine($"| {model} | {disc}/{Path.GetFileName(sheet)} | {inTok} | {outTok} | {totalTok} | {inTok - baselineIn} | {sw.Elapsed.TotalSeconds:0.0} | {kind} | {conf} | {Cell(name)} | {Cell(text)} |");
            }
        }

        await File.WriteAllTextAsync(Path.Combine(OutDir, $"report-ai-{DateTime.Now:yyyyMMdd-HHmmss}.md"), report.ToString());
    }

    private static List<ChatMessage> Messages(string disc, string sheetName, double durationSec, byte[]? image)
    {
        var meta = $"""
            Disc label: {disc}
            Title: {Path.GetFileNameWithoutExtension(sheetName)}
            Duration: {TimeSpan.FromSeconds(durationSec):h\:mm\:ss}
            """;
        var user = new ChatMessage(ChatRole.User, [new Microsoft.Extensions.AI.TextContent(meta)]);
        if (image is not null) user.Contents.Add(new DataContent(image, "image/jpeg"));
        return [new ChatMessage(ChatRole.System, SystemPrompt), user];
    }

    private static ChatOptions Options(string? reasoning) => new()
    {
        Temperature = 0,
        ResponseFormat = ChatResponseFormat.ForJsonSchema(TitleSchema, "title_identification"),
        RawRepresentationFactory = reasoning is null
            ? null
            : _ => new ChatCompletionOptions { ReasoningEffortLevel = new ChatReasoningEffortLevel(reasoning) },
    };

    /// <summary>One call, retrying 429s after the server's <c>retryDelay</c> (logged so the quota id is visible).</summary>
    private async Task<ChatResponse> CallAsync(IChatClient chat, List<ChatMessage> messages, ChatOptions options)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await chat.GetResponseAsync(messages, options); }
            catch (ClientResultException ex) when (ex.Status == 429 && attempt <= 3)
            {
                var body = ex.GetRawResponse()?.Content.ToString() ?? "";
                var m = System.Text.RegularExpressions.Regex.Match(body, @"""retryDelay"":\s*""(\d+)s""");
                var wait = TimeSpan.FromSeconds(m.Success ? int.Parse(m.Groups[1].Value) + 1 : 30);
                output.WriteLine($"429 (attempt {attempt}), waiting {wait.TotalSeconds}s: {body.ReplaceLineEndings(" ")}");
                await Task.Delay(wait);
            }
        }
    }

    /// <summary>Spaces calls to stay under a requests-per-minute limit.</summary>
    private sealed class Pacer(int rpm)
    {
        private readonly TimeSpan _gap = TimeSpan.FromSeconds(60.0 / Math.Max(1, rpm));
        private DateTime _next = DateTime.MinValue;

        public async Task WaitAsync()
        {
            var now = DateTime.UtcNow;
            if (_next > now) await Task.Delay(_next - now);
            _next = DateTime.UtcNow + _gap;
        }
    }

    /// <summary>Some models (Gemma) wrap the JSON in a markdown code fence even under json_schema.</summary>
    private static string StripFence(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```")) return t;
        t = t[(t.IndexOf('\n') + 1)..];
        return t.EndsWith("```") ? t[..^3].Trim() : t;
    }

    private sealed record SheetMeta(string Source, double Duration, string Video);

    private static SheetMeta ReadMeta(string sheet) =>
        JsonSerializer.Deserialize<SheetMeta>(File.ReadAllText(Path.ChangeExtension(sheet, ".json")))!;

    private static string SanitizeName(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) ? c : '_')).Trim('_');
    private static string Cell(string s) => s.ReplaceLineEndings(" ").Replace("|", "/");
}
