using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Identify;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Identify;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Riparr.Tests;

public class AiIdentifyTests
{
    /// <summary>Answers stage A (a message with an image) with <see cref="Observation"/> and stage B with
    /// <see cref="Disc"/>, recording every request.</summary>
    private sealed class FakeChat : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];
        public Func<string, string> Observation { get; set; } = _ =>
            """{"kind":"trailer","on_screen_text":"COMING SOON","description":"A trailer.","suggested_name":"Trailer","confidence":0.9}""";
        public Queue<string> Disc { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            lock (Requests) Requests.Add(list);
            var user = list.Last();
            var text = user.Contents.OfType<DataContent>().Any()
                ? Observation(user.Text)
                : Disc.Count > 0 ? Disc.Dequeue() : """{"proposals":[]}""";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10, TotalTokenCount = 120 },
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static RiparrOptions Options(string? key = "test-key") => new()
    {
        Ai = new AiOptions { Enabled = true, Provider = "Gemini", ApiKey = key, RequestsPerMinute = 6000 },
    };

    private static OpenAiCompatibleIdentifier Identifier(FakeChat chat, RiparrOptions? options = null) =>
        new(TestOptionsMonitor.Of(options ?? Options()), NullLogger<OpenAiCompatibleIdentifier>.Instance, _ => chat);

    private static TitleEvidence Title(int index, string duration, TitleRole? role = null, bool sheet = true, string? label = null) =>
        new(1, index, duration, null, "1 GB", 1, $"{index:00000}.mpls", label, role, null, ["eng"], sheet ? [0xFF, 0xD8, 1] : null);

    private static ReleaseEvidence Evidence(params TitleEvidence[] titles) =>
        new("The Test Movie", 2020, "Movie", ["Disc 1: TEST (Blu-ray)"], titles, ["SF_Trailer_01"], ["The Test Movie (2020) [Movie, TMDB 1]"]);

    [Fact]
    public async Task A_title_the_model_declines_is_skipped_not_the_whole_disc()
    {
        // What the OpenAI SDK throws for Gemini's "content_filter: RECITATION" stop reason.
        var chat = new FakeChat
        {
            Observation = text => text.Contains("Title d1t01", StringComparison.Ordinal)
                ? throw new ArgumentOutOfRangeException("value", "content_filter: RECITATION", "Unknown ChatFinishReason value.")
                : """{"kind":"main_feature","on_screen_text":"","description":"The film.","suggested_name":"The Test Movie","confidence":0.9}""",
        };
        chat.Disc.Enqueue("""
            {"proposals":[
              {"key":"d1t00","type":"MainMovie","name":"The Test Movie","season":0,"episode":0,"keep":true,"confidence":0.97,"reason":"Longest title."}
            ]}
            """);

        var result = await Identifier(chat).IdentifyAsync(Evidence(Title(0, "1:50:00"), Title(1, "0:02:10")));

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["d1t00"], result.Observations!.Select(o => o.Key));
        Assert.Equal(3, result.Requests);
    }

    [Fact]
    public async Task Looks_at_each_distinct_title_then_names_the_disc()
    {
        var chat = new FakeChat();
        chat.Disc.Enqueue("""
            {"proposals":[
              {"key":"d1t00","type":"MainMovie","name":"The Test Movie","season":0,"episode":0,"keep":true,"confidence":0.97,"reason":"Longest title."},
              {"key":"d1t01","type":"Trailer","name":"Teaser Trailer","season":0,"episode":0,"keep":true,"confidence":0.8,"reason":"Title card."},
              {"key":"d1t02","type":"Trailer","name":"Trailers","season":0,"episode":0,"keep":true,"confidence":0.7,"reason":"Play-all."},
              {"key":"d9t99","type":"Extra","name":"Ghost","season":0,"episode":0,"keep":true,"confidence":1,"reason":"Not a real key."}
            ]}
            """);
        var playAll = new TitleRole(TitleRoleKind.PlayAll, [1], "Plays #1");
        var evidence = Evidence(Title(0, "1:50:00"), Title(1, "0:02:10", label: "SF_Trailer_01"), Title(2, "0:04:20", playAll));

        var result = await Identifier(chat).IdentifyAsync(evidence);

        Assert.True(result.Ok, result.Error);
        // Stage A only for the two distinct titles (the play-all's content is already covered), then stage B.
        Assert.Equal(3, chat.Requests.Count);
        Assert.Equal(3, result.Requests);
        Assert.Equal(360, result.TotalTokens);
        Assert.Equal(["MainMovie", "Trailer", "Trailer"], result.Proposals.Select(p => p.Type));
        Assert.False(result.Proposals.Single(p => p.TitleIndex == 2).Keep); // redundant → never kept
        Assert.DoesNotContain(result.Proposals, p => p.Name == "Ghost");
        Assert.Equal("v2", result.PromptVersion);
        Assert.Equal("gemini-3.8-flash", result.Model);

        // Stage B sees stage A's observations and the disc's own labels.
        var discInput = chat.Requests.Last().Last().Text;
        Assert.Contains("COMING SOON", discInput);
        Assert.Contains("SF_Trailer_01", discInput);
        Assert.Contains("\"role\":\"PlayAll\"", discInput);
    }

    [Fact]
    public async Task Retries_once_when_the_disc_answer_is_not_json()
    {
        var chat = new FakeChat();
        chat.Disc.Enqueue("Sure! Here are the names: ...");
        chat.Disc.Enqueue("""
            ```json
            {"proposals":[{"key":"d1t00","type":"MainMovie","name":"Film","season":0,"episode":0,"keep":true,"confidence":0.9,"reason":"r"}]}
            ```
            """);

        var result = await Identifier(chat).IdentifyAsync(Evidence(Title(0, "1:30:00", sheet: false)));

        Assert.True(result.Ok);
        Assert.Equal("Film", Assert.Single(result.Proposals).Name);
        Assert.Equal(2, chat.Requests.Count); // no sheet → no stage A; two stage-B attempts
    }

    [Fact]
    public async Task Duplicate_the_model_skipped_inherits_its_original()
    {
        var chat = new FakeChat();
        chat.Disc.Enqueue("""{"proposals":[{"key":"d1t00","type":"Featurette","name":"Making Of","season":0,"episode":0,"keep":true,"confidence":0.8,"reason":"r"}]}""");
        var dup = new TitleRole(TitleRoleKind.Duplicate, [0], "Same clips as #0");

        var result = await Identifier(chat).IdentifyAsync(Evidence(Title(0, "0:10:00"), Title(5, "0:09:58", dup)));

        var copy = result.Proposals.Single(p => p.TitleIndex == 5);
        Assert.Equal(("Featurette", "Making Of", false), (copy.Type, copy.Name, copy.Keep));
    }

    [Fact]
    public async Task Settings_problem_fails_before_any_request()
    {
        var chat = new FakeChat();
        var options = new RiparrOptions { Ai = new AiOptions { Enabled = true, Provider = "Custom" } }; // no base URL

        var result = await Identifier(chat, options).IdentifyAsync(Evidence(Title(0, "1:00:00")));

        Assert.False(result.Ok);
        Assert.Contains("base URL", result.Error);
        Assert.Empty(chat.Requests);
    }

    [Fact]
    public void Missing_key_is_reported()
    {
        var resolved = AiProviders.Resolve(new AiOptions { Provider = "Gemini" }, _ => null);

        Assert.Contains("API key", resolved.Problem);
    }

    [Fact]
    public void Title_description_carries_the_evidence_a_vision_model_cannot_see()
    {
        var role = new TitleRole(TitleRoleKind.BranchCut, [3], "Alternate cut");
        var t = Title(2, "0:05:33", role, label: "SF_SPEC_03") with { MenuHint = "menu 3 · button 2" };

        var text = OpenAiCompatibleIdentifier.DescribeTitle(Evidence(t), t);

        Assert.Equal("""
            Release: The Test Movie (2020), Movie
            Title d1t02: length 0:05:33, 1 chapter(s), 1 GB
            Authoring label on the disc: SF_SPEC_03
            Playlist role: BranchCut (Alternate cut)
            Disc menu: menu 3 · button 2
            """.ReplaceLineEndings("\n"), text);
    }

    [Fact]
    public void Prompts_are_embedded()
    {
        Assert.Contains("contact sheet", OpenAiCompatibleIdentifier.Prompt("identify-title"));
        Assert.Contains("keep=false", OpenAiCompatibleIdentifier.Prompt("identify-disc"));
    }

    [Fact]
    public void Provider_presets_fill_blanks_and_fall_back_to_the_env_key()
    {
        var env = new Dictionary<string, string?> { ["GEMINI_API_KEY"] = "from-env" };

        var resolved = AiProviders.Resolve(new AiOptions(), k => env.GetValueOrDefault(k));

        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/", resolved.BaseUrl);
        Assert.Equal("gemini-3.8-flash", resolved.Model);
        Assert.Equal("from-env", resolved.ApiKey);
        Assert.Equal("low", resolved.ReasoningEffort);
        Assert.Null(resolved.Problem);

        var custom = AiProviders.Resolve(new AiOptions { Provider = "Custom", BaseUrl = "http://nas:11434/v1/", Model = "qwen3-vl" }, _ => null);
        Assert.Null(custom.Problem); // local servers need no key
        Assert.NotNull(AiProviders.Resolve(new AiOptions { Provider = "Custom" }, _ => null).Problem);
    }

    [Fact]
    public void Applying_proposals_fills_only_blank_names()
    {
        var release = new Release
        {
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1,
                    Titles =
                    [
                        new ReleaseTitle { Index = 0, DiscDbName = "My Own Name", Proposal = new AiProposal { Name = "AI Name", Type = "Featurette", Confidence = 0.9 } },
                        new ReleaseTitle { Index = 1, Proposal = new AiProposal { Name = "Main Menu", Type = "Other", Keep = false, Confidence = 0.95 } },
                        new ReleaseTitle { Index = 2, Proposal = new AiProposal { Name = "Maybe", Type = "Extra", Confidence = 0.3 } },
                    ],
                },
            ],
        };

        var changed = ProposalApplier.Apply(release, minConfidence: 0.5);

        var titles = release.Discs[0].Titles;
        Assert.Equal(1, changed);
        Assert.Equal("My Own Name", titles[0].DiscDbName);
        Assert.Equal(("Main Menu", "Other", false), (titles[1].DiscDbName, titles[1].Type, titles[1].PromoteToLibrary));
        Assert.Null(titles[2].DiscDbName);
    }

    [Fact]
    public void Titles_TheDiscDB_does_not_list_are_left_out_unnamed_and_only_once()
    {
        var warning = new ReleaseTitle { Index = 0, Proposal = new AiProposal { Name = "FBI Warning", Type = "Other", Keep = false, Contribute = false, Confidence = 0.95 } };
        var trailer = new ReleaseTitle { Index = 1, Proposal = new AiProposal { Name = "Trailers", Type = "Trailer", Keep = false, Confidence = 0.9 } };
        var release = new Release { Discs = [new ReleaseDisc { DiscNumber = 1, Titles = [warning, trailer] }] };

        var (filled, leftOut) = ProposalApplier.ApplyCounts(release);

        Assert.Equal((1, 1), (filled, leftOut));
        Assert.Equal((null, false, false), (warning.DiscDbName, warning.Included, warning.PromoteToLibrary));
        Assert.Equal(("Trailers", true, false), (trailer.DiscDbName, trailer.Included, trailer.PromoteToLibrary));

        // The user puts the warning back and clears the trailer's name: applying again changes neither.
        warning.Included = true;
        trailer.DiscDbName = null;
        Assert.Equal((0, 0), ProposalApplier.ApplyCounts(release));
        Assert.True(warning.Included);
        Assert.Null(trailer.DiscDbName);
    }

    [Fact]
    public void Contribute_defaults_to_true_when_the_model_leaves_it_out()
    {
        var evidence = Evidence(Title(0, "1:50:00"), Title(1, "0:00:30"));
        var proposals = OpenAiCompatibleIdentifier.ParseProposals("""
            {"proposals":[
              {"key":"d1t00","type":"MainMovie","name":"The Test Movie","season":0,"episode":0,"keep":true,"confidence":0.9,"reason":"Longest."},
              {"key":"d1t01","type":"Other","name":"FBI Warning","season":0,"episode":0,"keep":false,"contribute":false,"confidence":0.9,"reason":"Warning card."}
            ]}
            """, evidence)!;

        Assert.Equal([true, false], proposals.Select(p => p.Contribute));
    }

    [Fact]
    public void Disc_input_is_compact_json()
    {
        var input = OpenAiCompatibleIdentifier.BuildDiscInput(Evidence(Title(0, "1:00:00")), new Dictionary<string, TitleObservation>());

        using var doc = JsonDocument.Parse(input);
        Assert.Equal("d1t00", doc.RootElement.GetProperty("titles")[0].GetProperty("key").GetString());
        Assert.False(doc.RootElement.GetProperty("titles")[0].TryGetProperty("seen", out _));
    }
}
