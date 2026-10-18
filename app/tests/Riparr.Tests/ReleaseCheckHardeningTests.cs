using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Identify;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Riparr.Tests;

/// <summary>The release check doesn't pass on a model-invented TMDB id, and catches episode numbering the model
/// misses (both seen live on 2026-10-18: Mystery Team's made-up id 27751, Lie to Me's overlapping discs).</summary>
public class ReleaseCheckHardeningTests
{
    private sealed class FakeTmdb : ITmdbClient
    {
        public Dictionary<string, TmdbHit> ById { get; } = [];
        public List<TmdbHit> Search { get; } = [];
        public Dictionary<int, int> SeasonCounts { get; } = [];
        public List<string> Looked { get; } = [];

        public bool IsConfigured => true;

        public Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default) =>
            Task.FromResult(TmdbSearchResult.Success(Search));

        public Task<TmdbSearchResult> GetAsync(string id, string mediaType, CancellationToken ct = default)
        {
            Looked.Add(id);
            return Task.FromResult(TmdbSearchResult.Success(ById.TryGetValue(id, out var hit) ? [hit] : []));
        }

        public Task<TmdbSeason?> GetSeasonAsync(string tvId, int season, CancellationToken ct = default) =>
            Task.FromResult(SeasonCounts.TryGetValue(season, out var n)
                ? new TmdbSeason(season, [.. Enumerable.Range(1, n).Select(e => new TmdbEpisode(e, $"Episode {e}", 45, null))])
                : null);
    }

    private sealed class FakeChat(string answer) : IChatClient
    {
        public List<string> Inputs { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            Inputs.Add(messages.Last().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static ReleaseDetailsChecker Checker(FakeChat chat, ITmdbClient? tmdb) =>
        new(TestOptionsMonitor.Of(new RiparrOptions
            {
                Ai = new AiOptions { Enabled = true, Provider = "Gemini", ApiKey = "test-key", Model = "test-check", RequestsPerMinute = 6000 },
            }),
            NullLogger<ReleaseDetailsChecker>.Instance, tmdb, _ => chat);

    private static readonly TmdbHit MysteryTeamHit = new("38087", "Mystery Team", 2009, "Movie", null);

    private static Release MysteryTeam(string? tmdbId = null) => new()
    {
        MediaTitle = "Mystery Team",
        Year = 2009,
        MediaType = "Movie",
        TmdbId = tmdbId,
        Discs = [new ReleaseDisc { DiscNumber = 1, DiscName = "DVD", Format = "DVD", Slug = "dvd" }],
    };

    private static string TmdbFinding(string suggestion, string problem = "Wrong TMDB id.") => $$"""
        {"summary":"Check the id.","findings":[
          {"field":"tmdb_id","disc":0,"problem":"{{problem}}","suggestion":"{{suggestion}}","severity":"error"}
        ]}
        """;

    private const string NoFindings = """{"summary":"All good.","findings":[]}""";

    [Fact]
    public async Task An_invented_tmdb_id_is_swapped_for_the_search_result_that_is_the_title()
    {
        var tmdb = new FakeTmdb { Search = { MysteryTeamHit }, ById = { ["38087"] = MysteryTeamHit } };
        var chat = new FakeChat(TmdbFinding("27751", "No TMDB id set."));

        var result = await Checker(chat, tmdb).CheckAsync(MysteryTeam());

        var finding = Assert.Single(result.Findings);
        Assert.Equal("tmdb_id", finding.Field);
        Assert.Equal("38087", finding.Suggestion);
        Assert.Contains("27751", tmdb.Looked);

        // The model was given TMDB's search, so it had a real id to choose.
        using var input = JsonDocument.Parse(chat.Inputs.Single());
        Assert.Equal("38087", input.RootElement.GetProperty("release").GetProperty("tmdb_search")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_suggested_id_for_another_title_is_dropped_when_search_finds_nothing_better()
    {
        var tmdb = new FakeTmdb { ById = { ["27751"] = new TmdbHit("27751", "Something Else", 1987, "Movie", null) } };

        var result = await Checker(new FakeChat(TmdbFinding("27751")), tmdb).CheckAsync(MysteryTeam());

        Assert.Null(Assert.Single(result.Findings).Suggestion);
    }

    [Fact]
    public async Task A_suggestion_that_checks_out_on_tmdb_is_kept()
    {
        var tmdb = new FakeTmdb { ById = { ["38087"] = MysteryTeamHit } };

        var result = await Checker(new FakeChat(TmdbFinding("38087")), tmdb).CheckAsync(MysteryTeam("27751"));

        Assert.Equal("38087", Assert.Single(result.Findings).Suggestion);
    }

    [Fact]
    public async Task A_finding_against_an_id_tmdb_confirms_is_dropped()
    {
        var tmdb = new FakeTmdb { Search = { MysteryTeamHit }, ById = { ["38087"] = MysteryTeamHit } };
        var chat = new FakeChat(TmdbFinding("27751"));

        var result = await Checker(chat, tmdb).CheckAsync(MysteryTeam("38087"));

        Assert.Empty(result.Findings);
        using var input = JsonDocument.Parse(chat.Inputs.Single());
        Assert.Equal("Mystery Team (2009)", input.RootElement.GetProperty("release").GetProperty("tmdb_id_is").GetString());
    }

    [Fact]
    public async Task An_id_tmdb_does_not_have_is_an_error_even_when_the_model_misses_it()
    {
        var tmdb = new FakeTmdb { Search = { MysteryTeamHit } };

        var result = await Checker(new FakeChat(NoFindings), tmdb).CheckAsync(MysteryTeam("27751"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(("tmdb_id", "error", "38087"), (finding.Field, finding.Severity, finding.Suggestion));
    }

    [Fact]
    public async Task Without_tmdb_the_models_answer_stands()
    {
        var result = await Checker(new FakeChat(TmdbFinding("27751")), tmdb: null).CheckAsync(MysteryTeam());

        Assert.Equal("27751", Assert.Single(result.Findings).Suggestion);
    }

    // Lie to Me season 1 on DVD as ripped: discs overlap (E02–E04, E13) and E06–E09 are nowhere.
    private static Release LieToMe()
    {
        ReleaseDisc Disc(int number, params int[] episodes) => new()
        {
            DiscNumber = number,
            DiscName = $"Disc {number}",
            Format = "DVD",
            Slug = $"disc-{number}",
            Titles = [.. episodes.Select((e, i) => new ReleaseTitle
            {
                Index = i, Included = true, Type = "Episode", Season = 1, Episode = e, DiscDbName = $"Episode {e}",
            })],
        };
        var release = new Release
        {
            MediaTitle = "Lie to Me",
            Year = 2009,
            MediaType = "Series",
            TmdbId = "1683",
            Discs = [Disc(1, 1, 2, 3, 4), Disc(2, 2, 3, 4, 5), Disc(3, 10, 11, 12, 13), Disc(4, 13)],
        };
        // A left-out title doesn't count.
        release.Discs[3].Titles.Add(new ReleaseTitle { Index = 9, Included = false, Type = "Episode", Season = 1, Episode = 1 });
        return release;
    }

    [Fact]
    public void Overlapping_discs_are_duplicate_errors_and_the_hole_is_a_gap()
    {
        var findings = EpisodeNumberingCheck.Find(LieToMe(), new Dictionary<int, int> { [1] = 13 });

        var errors = findings.Where(f => f.Severity == "error").ToList();
        Assert.Equal(2, errors.Count);
        Assert.All(errors, f => Assert.Equal(EpisodeNumberingCheck.Field, f.Field));
        Assert.Contains(errors, f => f.Problem.Contains("Disc 1 and disc 2") && f.Problem.Contains("S01E02, S01E03, S01E04"));
        Assert.Contains(errors, f => f.Problem.Contains("Disc 3 and disc 4") && f.Problem.Contains("S01E13"));

        var gap = Assert.Single(findings, f => f.Severity == "warning");
        Assert.Contains("S01E06–S01E09", gap.Problem);
        Assert.Contains("TMDB's 13", gap.Problem);
    }

    [Fact]
    public void Tmdb_count_finds_missing_episodes_past_the_last_disc_and_extra_ones()
    {
        var release = LieToMe();
        var short1 = EpisodeNumberingCheck.Find(release, new Dictionary<int, int> { [1] = 15 });
        Assert.Contains(short1, f => f.Problem.Contains("S01E14–S01E15"));

        var over = EpisodeNumberingCheck.Find(release, new Dictionary<int, int> { [1] = 12 });
        Assert.Contains(over, f => f.Problem.Contains("TMDB lists 12 episodes") && f.Problem.Contains("S01E13"));
    }

    [Fact]
    public void A_title_numbered_differently_from_its_ai_proposal_is_flagged_on_its_disc()
    {
        var release = LieToMe();
        release.Discs[1].Titles[0].Proposal = new AiProposal { Type = "Episode", Name = "Moral Waiver", Season = 1, Episode = 6 };
        release.Discs[0].Titles[0].Proposal = new AiProposal { Type = "Episode", Name = "Pilot", Season = 1, Episode = 1 };

        var mismatch = Assert.Single(EpisodeNumberingCheck.Find(release), f => f.Problem.Contains("AI proposed"));

        Assert.Equal(2, mismatch.Disc);
        Assert.Contains("S01E02", mismatch.Problem);
        Assert.Contains("S01E06 (\"Moral Waiver\")", mismatch.Problem);
    }

    [Fact]
    public void Split_titles_count_by_their_episode_files()
    {
        var release = LieToMe();
        var title = release.Discs[2].Titles[0];
        title.Parts = [new TitlePart { Number = 1, Season = 1, Episode = 9 }, new TitlePart { Number = 2, Season = 1, Episode = 10 }];

        var findings = EpisodeNumberingCheck.Find(release);

        Assert.Contains(findings, f => f.Problem.Contains("S01E06–S01E08"));
    }

    [Fact]
    public void A_clean_season_has_no_episode_findings()
    {
        var release = LieToMe();
        release.Discs[1].Titles = [.. new[] { 5, 6, 7, 8 }.Select(e => new ReleaseTitle { Index = e, Included = true, Type = "Episode", Season = 1, Episode = e })];
        release.Discs[3].Titles = [new ReleaseTitle { Index = 0, Included = true, Type = "Episode", Season = 1, Episode = 9 }];

        Assert.Empty(EpisodeNumberingCheck.Find(release, new Dictionary<int, int> { [1] = 13 }));
    }

    [Fact]
    public async Task The_check_reports_episode_numbering_the_model_called_fine()
    {
        var hit = new TmdbHit("1683", "Lie to Me", 2009, "Series", null);
        var tmdb = new FakeTmdb { ById = { ["1683"] = hit }, Search = { hit }, SeasonCounts = { [1] = 13 } };

        var result = await Checker(new FakeChat(NoFindings), tmdb).CheckAsync(LieToMe());

        Assert.True(result.Ok);
        Assert.Equal(2, result.Findings.Count(f => f.Severity == "error"));
        Assert.Equal("error", result.Findings[0].Severity);
        Assert.Contains(result.Findings, f => f.Problem.Contains("TMDB's 13"));
        Assert.Equal("The episode numbering needs a look.", result.Summary);
        Assert.Equal("test-check", result.Model);
    }
}
