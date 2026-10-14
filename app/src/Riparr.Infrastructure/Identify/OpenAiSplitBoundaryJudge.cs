using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Core.Splitting;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat;

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// <see cref="ISplitBoundaryJudge"/> over the same OpenAI-compatible endpoint as AI naming: one small
/// image (six frames around a chapter mark) and a narrow yes/no question per mark, so a local 4B vision
/// model copes. Paced with the naming requests on the same endpoint+model.
/// </summary>
public sealed class OpenAiSplitBoundaryJudge(
    IOptionsMonitor<RiparrOptions> options,
    ILogger<OpenAiSplitBoundaryJudge> logger,
    Func<ResolvedAiSettings, IChatClient>? clientFactory = null) : ISplitBoundaryJudge
{
    public const string PromptVersion = "v1";

    public bool Enabled => options.CurrentValue.Ai.Enabled && AiProviders.Resolve(options.CurrentValue.Ai).Problem is null;

    public async Task<BoundaryAnswer?> JudgeAsync(byte[] sheet, BoundaryQuestion question, CancellationToken ct = default)
    {
        var settings = AiProviders.Resolve(options.CurrentValue.Ai);
        if (!options.CurrentValue.Ai.Enabled || settings.Problem is not null) return null;
        var chat = clientFactory?.Invoke(settings) ?? OpenAiCompatibleIdentifier.CreateClient(settings);
        var pacer = OpenAiCompatibleIdentifier.PacerFor(settings);

        var user = new ChatMessage(ChatRole.User, [new TextContent(Describe(question))]);
        user.Contents.Add(new DataContent(sheet, "image/jpeg"));
        List<ChatMessage> messages = [new(ChatRole.System, Prompt), user];
        var chatOptions = new ChatOptions
        {
            Temperature = 0,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema, "episode_boundary"),
            RawRepresentationFactory = OpenAiCompatibleIdentifier.ReasoningOptions(settings),
        };

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await pacer.WaitAsync(settings.RequestsPerMinute, ct);
            try
            {
                var response = await chat.GetResponseAsync(messages, chatOptions, ct);
                if (Parse(response.Text) is { } answer) return answer;
            }
            catch (ClientResultException ex) when (ex.Status is 429 or 500 or 502 or 503 && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
            }
            catch (Exception ex) when (ex is ClientResultException or HttpRequestException or TaskCanceledException
                                           or ArgumentOutOfRangeException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("AI couldn't judge chapter {Chapter} of title {Title}: {Error}",
                    question.Chapter, question.TitleIndex, OpenAiCompatibleIdentifier.Describe(ex));
                return null;
            }
        }
        return null;
    }

    internal static string Describe(BoundaryQuestion q) =>
        $"Show: {q.Show}\nTitle {q.TitleIndex}: {EpisodeSplitPlanner.Clock(q.TitleSeconds)} long.\n" +
        $"Chapter {q.Chapter} starts at {EpisodeSplitPlanner.Clock(q.At)}: is this where one episode ends and the next begins?";

    internal static BoundaryAnswer? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(OpenAiCompatibleIdentifier.StripFence(text));
            var r = doc.RootElement;
            return new BoundaryAnswer(
                Math.Clamp(r.GetProperty("ending").GetDouble(), 0, 1),
                Math.Clamp(r.GetProperty("beginning").GetDouble(), 0, 1),
                (r.TryGetProperty("reason", out var reason) ? reason.GetString() ?? "" : "").Trim());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static readonly Lazy<string> PromptText = new(() =>
    {
        var resource = $"Riparr.Infrastructure.Identify.Prompts.split-boundary.{PromptVersion}.md";
        using var stream = typeof(OpenAiSplitBoundaryJudge).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded prompt {resource}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal static string Prompt => PromptText.Value;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "ending": { "type": "number", "description": "0 to 1: an episode ends just before the mark." },
            "beginning": { "type": "number", "description": "0 to 1: an episode begins at the mark." },
            "reason": { "type": "string", "description": "One short sentence: what the frames show." }
          },
          "required": ["ending", "beginning", "reason"]
        }
        """).RootElement;
}
