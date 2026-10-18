using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Core.Releases;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat;

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// <see cref="IReleaseDetailsChecker"/> over the same OpenAI-compatible endpoint as AI naming: one text-only
/// request with the release's details (<see cref="ReleaseCheckInput"/>) and TheDiscDB's rules, answered as a
/// list of findings. Paced with the naming requests on the same endpoint+model. With TMDB configured, the model
/// is given what TMDB has under the release's id plus a title search, and any id it suggests is checked against
/// TMDB before it reaches the UI. Episode numbering is checked by Riparr itself (<see cref="EpisodeNumberingCheck"/>).
/// </summary>
public sealed class ReleaseDetailsChecker(
    IOptionsMonitor<RiparrOptions> options,
    ILogger<ReleaseDetailsChecker> logger,
    ITmdbClient? tmdb = null,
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

        var facts = await TmdbFactsAsync(release, ct);
        var episodes = EpisodeNumberingCheck.Find(release, await SeasonCountsAsync(release, facts, ct));

        List<ChatMessage> messages =
        [
            new(ChatRole.System, Prompt),
            new(ChatRole.User, ReleaseCheckInput.Build(release, facts)),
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
                if (Parse(response.Text, release) is { } result)
                    return Merge(await CheckTmdbIdsAsync(result, release, facts, ct), episodes) with { Model = model };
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

    private static string MediaType(Release release) => release.IsSeries ? "Series" : "Movie";

    /// <summary>What TMDB has under the release's id, and a search for its title; null without TMDB.</summary>
    internal async Task<ReleaseTmdbFacts?> TmdbFactsAsync(Release release, CancellationToken ct)
    {
        if (tmdb is not { IsConfigured: true }) return null;
        TmdbHit? current = null;
        var lookedUp = false;
        if (!string.IsNullOrWhiteSpace(release.TmdbId) && await tmdb.GetAsync(release.TmdbId, MediaType(release), ct) is { Ok: true } byId)
        {
            lookedUp = true;
            current = byId.Hits.FirstOrDefault();
        }
        IReadOnlyList<TmdbHit> candidates = [];
        if (!string.IsNullOrWhiteSpace(release.MediaTitle) && await tmdb.SearchAsync(release.MediaTitle, MediaType(release), ct) is { Ok: true } search)
            candidates = [.. search.Hits.Take(5)];
        return new ReleaseTmdbFacts(current, lookedUp, candidates);
    }

    // TMDB's episode count for each season the release keeps episodes of, under the release's id when it is
    // this show, else under the search result that is.
    private async Task<IReadOnlyDictionary<int, int>?> SeasonCountsAsync(Release release, ReleaseTmdbFacts? facts, CancellationToken ct)
    {
        if (tmdb is null || facts is null || !release.IsSeries) return null;
        var id = facts.Current is { } current && Fits(release, current) ? current.Id : BestMatch(release, facts.Candidates)?.Id;
        if (id is null) return null;
        var seasons = release.Discs.SelectMany(d => d.Titles).Where(t => t.Included)
            .SelectMany(t => t.IsSplit ? t.Parts.Select(p => p.Season) : [t.Season])
            .OfType<int>().Where(s => s > 0).Distinct();
        var counts = new Dictionary<int, int>();
        foreach (var season in seasons)
            if (await tmdb.GetSeasonAsync(id, season, ct) is { Episodes.Count: > 0 } s)
                counts[season] = s.Episodes.Count;
        return counts;
    }

    /// <summary>
    /// A model's tmdb_id suggestion is kept only when TMDB has that id and it is the release's title (and year,
    /// when both are known); otherwise it's swapped for the search result that is, or dropped. When the release's
    /// own id checks out, a finding against it is dropped; when it doesn't, Riparr says so itself.
    /// </summary>
    internal async Task<ReleaseCheckResult> CheckTmdbIdsAsync(ReleaseCheckResult result, Release release, ReleaseTmdbFacts? facts, CancellationToken ct)
    {
        if (tmdb is not { IsConfigured: true } || facts is null) return result;
        var match = BestMatch(release, facts.Candidates);
        var currentFits = facts.Current is { } current && Fits(release, current);
        var findings = new List<ReleaseCheckFinding>();
        foreach (var f in result.Findings)
        {
            if (f.Field != "tmdb_id") { findings.Add(f); continue; }
            if (currentFits) continue;
            if (f.Suggestion is { } id && id != match?.Id)
            {
                var lookup = await tmdb.GetAsync(id, MediaType(release), ct);
                if (!(lookup.Ok && lookup.Hits.FirstOrDefault() is { } hit && Fits(release, hit)))
                {
                    logger.LogInformation("Release check: dropped TMDB id {Id} suggested for {Release} (not on TMDB, or not this title)", id, release.DisplayName);
                    findings.Add(f with { Suggestion = match?.Id });
                    continue;
                }
            }
            findings.Add(f);
        }

        if (findings.All(f => f.Field != "tmdb_id"))
        {
            if (facts is { CurrentLookedUp: true, Current: null })
                findings.Add(new ReleaseCheckFinding("tmdb_id", null,
                    $"TMDB has no {(release.IsSeries ? "show" : "movie")} with id {release.TmdbId?.Trim()}.", match?.Id, "error"));
            else if (facts.Current is { } other && !currentFits)
                findings.Add(new ReleaseCheckFinding("tmdb_id", null,
                    $"TMDB id {release.TmdbId?.Trim()} is {other.Title} ({other.Year?.ToString() ?? "no year"}), not this title.", match?.Id, "warning"));
        }
        return result with { Findings = Ordered(findings) };
    }

    // The search result that is the release's title (and year, when known).
    internal static TmdbHit? BestMatch(Release release, IReadOnlyList<TmdbHit> candidates) =>
        candidates.FirstOrDefault(h => Fits(release, h));

    private static bool Fits(Release release, TmdbHit hit) =>
        Normalize(hit.Title) == Normalize(release.MediaTitle)
        && (release.Year is not int year || hit.Year is not int hitYear || Math.Abs(year - hitYear) <= 1);

    // Case, punctuation and a leading "The" don't tell titles apart.
    private static string Normalize(string? title)
    {
        var t = new string((title ?? "").ToLowerInvariant().Replace("&", "and").Where(char.IsLetterOrDigit).ToArray());
        return t.StartsWith("the", StringComparison.Ordinal) && t.Length > 3 ? t[3..] : t;
    }

    private static ReleaseCheckResult Merge(ReleaseCheckResult result, IReadOnlyList<ReleaseCheckFinding> episodes)
    {
        if (episodes.Count == 0) return result;
        var summary = result.Findings.Count == 0 ? "The episode numbering needs a look." : result.Summary;
        return result with { Findings = Ordered([.. result.Findings, .. episodes]), Summary = summary };
    }

    private static List<ReleaseCheckFinding> Ordered(IEnumerable<ReleaseCheckFinding> findings) =>
        [.. findings.OrderBy(f => f.Severity == "error" ? 0 : 1).ThenBy(f => f.Disc ?? 0)];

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
            return new ReleaseCheckResult(true, null, Ordered(findings), summary, "", DateTimeOffset.UtcNow);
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
