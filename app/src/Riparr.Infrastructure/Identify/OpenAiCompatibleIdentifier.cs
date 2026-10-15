using System.ClientModel;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Identify;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat;

#pragma warning disable OPENAI001 // ReasoningEffortLevel is marked experimental in the OpenAI SDK

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// <see cref="IDiscIdentifier"/> for any OpenAI-compatible endpoint (Gemini's, OpenAI's, a local
/// llama.cpp/Ollama/LM Studio server), through <see cref="IChatClient"/>. Two stages:
/// <list type="bullet">
/// <item><b>A, per title</b> (image + metadata, small parallel batches): what's on screen, as JSON.</item>
/// <item><b>B, per release</b> (text only): every observation + metadata + disc hints → the final names.</item>
/// </list>
/// Requests are paced per endpoint+model, 429s wait out the server's <c>retryDelay</c>, malformed JSON
/// is retried once, and redundant titles (play-all/duplicate/region variant) are always proposed as
/// not-kept whatever the model says.
/// </summary>
public sealed partial class OpenAiCompatibleIdentifier(
    IOptionsMonitor<RiparrOptions> options,
    ILogger<OpenAiCompatibleIdentifier> logger,
    Func<ResolvedAiSettings, IChatClient>? clientFactory = null) : IDiscIdentifier
{
    public const string PromptVersion = "v2";
    private const int StageAConcurrency = 4;
    private const int MaxHintStrings = 120;

    private static readonly ConcurrentDictionary<string, RequestPacer> Pacers = new();

    public static readonly string[] TitleKinds =
    [
        "main_feature", "episode", "trailer", "teaser", "featurette", "behind_the_scenes", "deleted_scene",
        "interview", "music_video", "short", "gag_reel", "promo_or_ad", "studio_logo_or_warning", "menu_background", "other",
    ];

    public static readonly string[] ProposalTypes =
        ["MainMovie", "Episode", "Trailer", "Featurette", "DeletedScene", "Interview", "Short", "Scene", "Music", "Extra", "Other"];

    public async Task<IdentificationResult> IdentifyAsync(
        ReleaseEvidence evidence, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var settings = AiProviders.Resolve(options.CurrentValue.Ai);
        if (settings.Problem is { } problem) return IdentificationResult.Fail(problem);
        var model = settings.Model!;
        if (evidence.Titles.Count == 0) return IdentificationResult.Fail("No ripped titles to identify.", model, PromptVersion);

        var chat = clientFactory?.Invoke(settings) ?? CreateClient(settings);
        var pacer = PacerFor(settings);
        var usage = new UsageTotals();

        // ---- Stage A ----
        var lookAt = evidence.TitlesToLookAt.Where(t => t.ContactSheet is not null).ToList();
        var observations = new ConcurrentDictionary<string, TitleObservation>();
        var done = 0;
        using (var gate = new SemaphoreSlim(StageAConcurrency))
        {
            await Task.WhenAll(lookAt.Select(async title =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var observation = await ObserveAsync(chat, settings, pacer, evidence, title, usage, ct);
                    if (observation is not null) observations[title.Key] = observation;
                    progress?.Report($"Looked at {Interlocked.Increment(ref done)} of {lookAt.Count} titles…");
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        // ---- Stage B ----
        progress?.Report("Naming the titles…");
        var input = BuildDiscInput(evidence, observations);
        IReadOnlyList<TitleProposal>? proposals = null;
        string? error = null;
        for (var attempt = 1; attempt <= 2 && proposals is null; attempt++)
        {
            try
            {
                var response = await CallAsync(chat, settings, pacer,
                    [new ChatMessage(ChatRole.System, Prompt("identify-disc")), new ChatMessage(ChatRole.User, input)],
                    DiscSchema, "disc_identification", usage, ct);
                proposals = ParseProposals(response.Text, evidence);
                if (proposals is null) error = "The model's answer wasn't valid JSON.";
            }
            catch (Exception ex) when (ex is ClientResultException or HttpRequestException or TaskCanceledException or ProviderRefusedException && !ct.IsCancellationRequested)
            {
                error = Describe(ex);
                break;
            }
        }

        var trace = observations.Values.OrderBy(o => o.Key, StringComparer.Ordinal).ToList();
        if (proposals is null) return IdentificationResult.Fail(error ?? "No answer from the model.", model, PromptVersion) with
        {
            InputTokens = usage.Input, OutputTokens = usage.Output, TotalTokens = usage.Total, Requests = usage.Requests,
            Observations = trace, DiscInput = input,
        };

        return new IdentificationResult(true, null, Finalize(proposals, evidence), model, PromptVersion,
            usage.Input, usage.Output, usage.Total, usage.Requests, trace, input);
    }

    /// <summary>The shared pacer for an endpoint+model, so naming and split checks together stay under its limit.</summary>
    internal static RequestPacer PacerFor(ResolvedAiSettings settings) =>
        Pacers.GetOrAdd($"{settings.BaseUrl}|{settings.Model}", _ => new RequestPacer());

    /// <summary>The provider-specific reasoning effort, when one is set.</summary>
    internal static Func<IChatClient, object?>? ReasoningOptions(ResolvedAiSettings settings) =>
        settings.ReasoningEffort is { } effort
            ? _ => new ChatCompletionOptions { ReasoningEffortLevel = new ChatReasoningEffortLevel(effort) }
            : null;

    // ---- Stage A ---------------------------------------------------------------------------------

    private async Task<TitleObservation?> ObserveAsync(
        IChatClient chat, ResolvedAiSettings settings, RequestPacer pacer, ReleaseEvidence release, TitleEvidence title,
        UsageTotals usage, CancellationToken ct)
    {
        var user = new ChatMessage(ChatRole.User, [new Microsoft.Extensions.AI.TextContent(DescribeTitle(release, title))]);
        user.Contents.Add(new DataContent(title.ContactSheet!, "image/jpeg"));
        if (title.SubtitleSheet is { } subtitles) user.Contents.Add(new DataContent(subtitles, "image/jpeg"));
        List<ChatMessage> messages = [new(ChatRole.System, Prompt("identify-title")), user];

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var response = await CallAsync(chat, settings, pacer, messages, TitleSchema, "title_observation", usage, ct);
                if (ParseObservation(title.Key, response.Text) is { } observation) return observation;
            }
            catch (Exception ex) when (ex is ClientResultException or HttpRequestException or TaskCanceledException or ProviderRefusedException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("AI couldn't look at title {Key}: {Error}", title.Key, Describe(ex));
                return null;
            }
        }
        return null;
    }

    internal static string DescribeTitle(ReleaseEvidence release, TitleEvidence t)
    {
        var lines = new List<string>
        {
            $"Release: {release.ReleaseTitle}{(release.Year is int y ? $" ({y})" : "")}{(release.MediaType is { } m ? $", {m}" : "")}",
            $"Title {t.Key}: length {t.Duration}, {t.Chapters} chapter(s), {t.DisplaySize}",
        };
        if (t.Part is int part)
            lines.Add($"This is episode {part} cut out of disc title {t.TitleIndex}, which joins several episodes back to back.");
        if (t.AuthoringLabel is { } label) lines.Add($"Authoring label on the disc: {label}");
        if (t.Role is { Kind: not TitleRoleKind.Distinct } role) lines.Add($"Playlist role: {role.Kind} ({role.Reason})");
        if (t.MenuHint is { } menu) lines.Add($"Disc menu: {menu}");
        if (t.SubtitleSheet is not null)
            lines.Add("The second image stacks subtitle lines sampled across the title, in order: transcribe them into dialogue.");
        if (t.Dialogue is { Length: > 0 } dialogue) lines.Add($"Dialogue sample:\n{Trim(dialogue, 1200)}");
        return string.Join('\n', lines);
    }

    internal static TitleObservation? ParseObservation(string key, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(StripFence(text));
            var r = doc.RootElement;
            return new TitleObservation(key,
                r.GetProperty("kind").GetString() ?? "other",
                r.GetProperty("on_screen_text").GetString() ?? "",
                r.GetProperty("description").GetString() ?? "",
                r.GetProperty("suggested_name").GetString() ?? "",
                Math.Clamp(r.GetProperty("confidence").GetDouble(), 0, 1),
                r.TryGetProperty("dialogue", out var d) ? d.GetString() ?? "" : "");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // ---- Stage B ---------------------------------------------------------------------------------

    internal static string BuildDiscInput(ReleaseEvidence evidence, IReadOnlyDictionary<string, TitleObservation> seen)
    {
        var payload = new
        {
            release = new { title = evidence.ReleaseTitle, year = evidence.Year, type = evidence.MediaType ?? "unknown" },
            tmdb_candidates = evidence.TmdbCandidates,
            tmdb_episodes = evidence.Episodes,
            discs = evidence.DiscNames,
            disc_hints = evidence.DiscHints.Take(MaxHintStrings),
            titles = evidence.Titles.Select(t => new
            {
                key = t.Key,
                part_of = t.Part is null ? null : TitleEvidence.KeyOf(t.DiscNumber, t.TitleIndex, null),
                length = t.Duration,
                chapters = t.Chapters,
                size = t.DisplaySize,
                source = t.SourceFile,
                authoring_label = t.AuthoringLabel,
                role = t.Role?.Kind.ToString() ?? "Distinct",
                role_detail = t.Role is { Kind: not TitleRoleKind.Distinct } r ? r.Reason : null,
                menu = t.MenuHint,
                audio = t.AudioLanguages,
                dialogue = Dialogue(t, seen.GetValueOrDefault(t.Key)),
                seen = seen.TryGetValue(t.Key, out var o)
                    ? new { kind = o.Kind, on_screen_text = o.OnScreenText, description = o.Description, suggested_name = o.SuggestedName, confidence = o.Confidence }
                    : null,
            }),
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
    }

    // Text subtitles/speech first (exact), else what stage A read off the rendered subtitles.
    private static string? Dialogue(TitleEvidence t, TitleObservation? seen) =>
        t.Dialogue is { Length: > 0 } text ? Trim(text, 600)
        : seen is { Dialogue.Length: > 0 } ? Trim(seen.Dialogue, 600)
        : null;

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    internal static IReadOnlyList<TitleProposal>? ParseProposals(string text, ReleaseEvidence evidence)
    {
        var byKey = evidence.Titles.ToDictionary(t => t.Key);
        try
        {
            using var doc = JsonDocument.Parse(StripFence(text));
            var list = new List<TitleProposal>();
            var seen = new HashSet<string>();
            foreach (var p in doc.RootElement.GetProperty("proposals").EnumerateArray())
            {
                var key = p.GetProperty("key").GetString() ?? "";
                if (!byKey.TryGetValue(key, out var title) || !seen.Add(key)) continue;
                var type = p.GetProperty("type").GetString();
                var season = p.TryGetProperty("season", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                var episode = p.TryGetProperty("episode", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : 0;
                list.Add(new TitleProposal(
                    title.DiscNumber, title.TitleIndex,
                    ProposalTypes.Contains(type) ? type! : "Extra",
                    (p.GetProperty("name").GetString() ?? "").Trim(),
                    season > 0 ? season : null,
                    episode > 0 ? episode : null,
                    p.GetProperty("keep").GetBoolean(),
                    Math.Clamp(p.GetProperty("confidence").GetDouble(), 0, 1),
                    (p.GetProperty("reason").GetString() ?? "").Trim(),
                    // A model that ignores the field contributes everything, as before.
                    !p.TryGetProperty("contribute", out var c) || c.ValueKind != JsonValueKind.False,
                    title.Part));
            }
            return list;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Redundant titles are never kept; a duplicate the model skipped inherits its original's name.</summary>
    internal static IReadOnlyList<TitleProposal> Finalize(IReadOnlyList<TitleProposal> proposals, ReleaseEvidence evidence)
    {
        var byKey = proposals.ToDictionary(p => p.Key);
        var result = new List<TitleProposal>();
        foreach (var t in evidence.Titles)
        {
            byKey.TryGetValue(t.Key, out var p);
            var redundant = t.Role?.Redundant == true;
            if (p is null && t.Role is { Kind: TitleRoleKind.Duplicate, Related: [var of, ..] }
                && byKey.TryGetValue($"d{t.DiscNumber}t{of:00}", out var original))
            {
                p = original with { TitleIndex = t.TitleIndex, Reason = $"Duplicate of title {of}." };
            }
            if (p is null) continue;
            result.Add(redundant && p.Keep ? p with { Keep = false } : p);
        }
        return result;
    }

    // ---- Calls -----------------------------------------------------------------------------------

    private sealed class UsageTotals
    {
        public long Input, Output, Total;
        public int Requests;
    }

    private async Task<ChatResponse> CallAsync(
        IChatClient chat, ResolvedAiSettings settings, RequestPacer pacer, List<ChatMessage> messages,
        JsonElement schema, string schemaName, UsageTotals usage, CancellationToken ct)
    {
        var chatOptions = new ChatOptions
        {
            Temperature = 0,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, schemaName),
            RawRepresentationFactory = ReasoningOptions(settings),
        };

        for (var attempt = 1; ; attempt++)
        {
            await pacer.WaitAsync(settings.RequestsPerMinute, ct);
            try
            {
                var response = await chat.GetResponseAsync(messages, chatOptions, ct);
                Interlocked.Increment(ref usage.Requests);
                Interlocked.Add(ref usage.Input, response.Usage?.InputTokenCount ?? 0);
                Interlocked.Add(ref usage.Output, response.Usage?.OutputTokenCount ?? 0);
                Interlocked.Add(ref usage.Total, response.Usage?.TotalTokenCount ?? 0);
                return response;
            }
            // Gemini's OpenAI endpoint reports its own stop reasons ("content_filter: RECITATION"), which the
            // OpenAI SDK can't parse and throws on. The model declined this request: skip it, don't fail the run.
            catch (ArgumentOutOfRangeException ex) when (ex.Message.Contains("ChatFinishReason", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref usage.Requests);
                var reason = ex.Message.Split("Actual value was ", 2) is [_, var actual] ? actual.Trim().TrimEnd('.') : "unknown";
                throw new ProviderRefusedException(reason);
            }
            catch (ClientResultException ex) when (ex.Status is 429 or 500 or 502 or 503 && attempt <= 3)
            {
                var body = ex.GetRawResponse()?.Content.ToString() ?? "";
                var m = RetryDelay().Match(body);
                var wait = TimeSpan.FromSeconds(m.Success ? int.Parse(m.Groups[1].Value) + 1 : 10 * attempt);
                logger.LogInformation("AI provider returned {Status}; retrying in {Seconds}s", ex.Status, wait.TotalSeconds);
                await Task.Delay(wait, ct);
            }
        }
    }

    internal static IChatClient CreateClient(ResolvedAiSettings settings) =>
        new OpenAIClient(
                new ApiKeyCredential(settings.ApiKey ?? "none"),
                new OpenAIClientOptions { Endpoint = new Uri(settings.BaseUrl), NetworkTimeout = TimeSpan.FromMinutes(3) })
            .GetChatClient(settings.Model!)
            .AsIChatClient();

    internal static string Describe(Exception ex) => ex switch
    {
        ClientResultException { Status: 401 or 403 } => "The AI provider rejected the API key.",
        ClientResultException { Status: 404 } => "The AI provider doesn't know that model (check Settings → AI).",
        ClientResultException { Status: 429 } => "The AI provider's rate limit or quota was hit — try again later.",
        ClientResultException c => $"The AI provider returned an error ({c.Status}).",
        TaskCanceledException => "The AI provider didn't answer in time.",
        ProviderRefusedException r => $"The model declined to answer ({r.Reason}).",
        _ => ex.Message,
    };

    /// <summary>Some models wrap JSON in a markdown fence even under json_schema.</summary>
    internal static string StripFence(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        t = t[(t.IndexOf('\n') + 1)..];
        return t.EndsWith("```", StringComparison.Ordinal) ? t[..^3].Trim() : t;
    }

    private static readonly ConcurrentDictionary<string, string> PromptCache = new();

    internal static string Prompt(string name) => PromptCache.GetOrAdd(name, n =>
    {
        var resource = $"Riparr.Infrastructure.Identify.Prompts.{n}.{PromptVersion}.md";
        using var stream = typeof(OpenAiCompatibleIdentifier).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded prompt {resource}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    [GeneratedRegex(@"""retryDelay"":\s*""(\d+)s""")]
    private static partial Regex RetryDelay();

    private static readonly JsonElement TitleSchema = JsonDocument.Parse($$"""
        {
          "type": "object",
          "properties": {
            "kind": { "type": "string", "enum": [{{string.Join(", ", TitleKinds.Select(k => $"\"{k}\""))}}] },
            "on_screen_text": { "type": "string", "description": "Legible text from the frames, verbatim; empty if none." },
            "description": { "type": "string", "description": "One sentence on what the title shows." },
            "suggested_name": { "type": "string", "description": "Short human name, only from visible evidence." },
            "dialogue": { "type": "string", "description": "Subtitle lines from the second image, verbatim and in order; empty if there is none." },
            "confidence": { "type": "number", "description": "0 to 1." }
          },
          "required": ["kind", "on_screen_text", "description", "suggested_name", "dialogue", "confidence"]
        }
        """).RootElement;

    private static readonly JsonElement DiscSchema = JsonDocument.Parse($$"""
        {
          "type": "object",
          "properties": {
            "proposals": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "key": { "type": "string", "description": "The title key you were given, e.g. d1t07." },
                  "type": { "type": "string", "enum": [{{string.Join(", ", ProposalTypes.Select(k => $"\"{k}\""))}}] },
                  "name": { "type": "string" },
                  "season": { "type": "integer", "description": "0 when not an episode or unknown." },
                  "episode": { "type": "integer", "description": "0 when not an episode or unknown." },
                  "keep": { "type": "boolean", "description": "false: not worth a library slot." },
                  "contribute": { "type": "boolean", "description": "false: menus, logos, warnings, ads; left out of TheDiscDB." },
                  "confidence": { "type": "number" },
                  "reason": { "type": "string" }
                },
                "required": ["key", "type", "name", "season", "episode", "keep", "contribute", "confidence", "reason"]
              }
            }
          },
          "required": ["proposals"]
        }
        """).RootElement;
}

/// <summary>Spaces requests to one endpoint+model to stay under a requests-per-minute limit, across
/// concurrent identify runs.</summary>
public sealed class RequestPacer
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTime _next = DateTime.MinValue;

    public async Task WaitAsync(int requestsPerMinute, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            if (_next > now) await Task.Delay(_next - now, ct);
            _next = DateTime.UtcNow + TimeSpan.FromSeconds(60.0 / Math.Max(1, requestsPerMinute));
        }
        finally
        {
            _lock.Release();
        }
    }
}

/// <summary>The provider stopped without an answer for its own reason (e.g. Gemini's recitation filter).</summary>
internal sealed class ProviderRefusedException(string reason) : Exception($"The model declined to answer ({reason}).")
{
    public string Reason { get; } = reason;
}
