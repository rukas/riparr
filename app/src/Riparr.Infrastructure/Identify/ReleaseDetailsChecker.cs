using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Core.Releases;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat;

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// <see cref="IReleaseDetailsChecker"/> over the same OpenAI-compatible endpoint as AI naming: one text-only
/// request with the release's details (<see cref="ReleaseCheckInput"/>) and TheDiscDB's rules, answered as a
/// list of findings. Paced with the naming requests on the same endpoint+model.
/// </summary>
public sealed class ReleaseDetailsChecker(
    IOptionsMonitor<RiparrOptions> options,
    ILogger<ReleaseDetailsChecker> logger,
    Func<ResolvedAiSettings, IChatClient>? clientFactory = null) : IReleaseDetailsChecker
{
    public const string PromptVersion = "v1";

    public bool Enabled => options.CurrentValue.Ai.Enabled && AiProviders.Resolve(options.CurrentValue.Ai).Problem is null;

    public async Task<ReleaseCheckResult> CheckAsync(Release release, CancellationToken ct = default)
    {
        var settings = AiProviders.Resolve(options.CurrentValue.Ai);
        if (!options.CurrentValue.Ai.Enabled) return ReleaseCheckResult.Fail("AI isn't switched on (Settings → AI).");
        if (settings.Problem is { } problem) return ReleaseCheckResult.Fail(problem);
        var model = settings.Model!;
        var chat = clientFactory?.Invoke(settings) ?? OpenAiCompatibleIdentifier.CreateClient(settings);
        var pacer = OpenAiCompatibleIdentifier.PacerFor(settings);

        List<ChatMessage> messages =
        [
            new(ChatRole.System, Prompt),
            new(ChatRole.User, ReleaseCheckInput.Build(release)),
        ];
        var chatOptions = new ChatOptions
        {
            Temperature = 0,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, "release_check"),
            RawRepresentationFactory = OpenAiCompatibleIdentifier.ReasoningOptions(settings),
        };

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await pacer.WaitAsync(settings.RequestsPerMinute, ct);
            try
            {
                var response = await chat.GetResponseAsync(messages, chatOptions, ct);
                if (Parse(response.Text, release) is { } result) return result with { Model = model };
                if (attempt == 2) return ReleaseCheckResult.Fail("The model's answer wasn't valid JSON.", model);
            }
            catch (ClientResultException ex) when (ex.Status is 429 or 500 or 502 or 503 && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
            }
            catch (Exception ex) when (ex is ClientResultException or HttpRequestException or TaskCanceledException
                                           or ArgumentOutOfRangeException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Release details check failed for {Release}: {Error}", release.DisplayName, OpenAiCompatibleIdentifier.Describe(ex));
                return ReleaseCheckResult.Fail(OpenAiCompatibleIdentifier.Describe(ex), model);
            }
        }
        return ReleaseCheckResult.Fail("No answer from the model.", model);
    }

    /// <summary>The findings, keeping only known fields and discs the release has.</summary>
    internal static ReleaseCheckResult? Parse(string text, Release release)
    {
        try
        {
            using var doc = JsonDocument.Parse(OpenAiCompatibleIdentifier.StripFence(text));
            var root = doc.RootElement;
            var discs = release.Discs.Select(d => d.DiscNumber).ToHashSet();
            var findings = new List<ReleaseCheckFinding>();
            foreach (var f in root.GetProperty("findings").EnumerateArray())
            {
                var field = f.GetProperty("field").GetString() ?? "";
                if (!ReleaseCheckInput.Fields.Contains(field)) continue;
                int? disc = f.TryGetProperty("disc", out var d) && d.ValueKind == JsonValueKind.Number && d.GetInt32() > 0 ? d.GetInt32() : null;
                if (field.StartsWith("disc_", StringComparison.Ordinal) && (disc is null || !discs.Contains(disc.Value))) continue;
                if (!field.StartsWith("disc_", StringComparison.Ordinal)) disc = null;
                var suggestion = f.TryGetProperty("suggestion", out var s) ? s.GetString()?.Trim() : null;
                var severity = f.TryGetProperty("severity", out var sev) && sev.GetString() == "error" ? "error" : "warning";
                findings.Add(new ReleaseCheckFinding(field, disc, (f.GetProperty("problem").GetString() ?? "").Trim(),
                    string.IsNullOrWhiteSpace(suggestion) ? null : suggestion, severity));
            }
            var summary = root.TryGetProperty("summary", out var sum) ? sum.GetString()?.Trim() ?? "" : "";
            return new ReleaseCheckResult(true, null,
                [.. findings.OrderBy(f => f.Severity == "error" ? 0 : 1).ThenBy(f => f.Disc ?? 0)], summary, "", DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static readonly Lazy<string> PromptText = new(() =>
    {
        var resource = $"Riparr.Infrastructure.Identify.Prompts.check-release.{PromptVersion}.md";
        using var stream = typeof(ReleaseDetailsChecker).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded prompt {resource}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal static string Prompt => PromptText.Value;

    private static readonly JsonElement Schema = JsonDocument.Parse($$"""
        {
          "type": "object",
          "properties": {
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "field": { "type": "string", "enum": [{{string.Join(", ", ReleaseCheckInput.Fields.Select(f => $"\"{f}\""))}}] },
                  "disc": { "type": "integer", "description": "The disc number for a disc field; 0 for a release field." },
                  "problem": { "type": "string" },
                  "suggestion": { "type": "string", "description": "The exact value to use, or empty." },
                  "severity": { "type": "string", "enum": ["error", "warning"] }
                },
                "required": ["field", "disc", "problem", "suggestion", "severity"]
              }
            },
            "summary": { "type": "string" }
          },
          "required": ["findings", "summary"]
        }
        """).RootElement;
}
