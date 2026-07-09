using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Abstractions;

namespace Riparr.Tests;

/// <summary>
/// THROWAWAY contract spike for the automated <b>boxset</b> contribution flow. Like
/// <see cref="DiscDbContributionSpike"/>, it no-ops unless <c>RIPARR_DISCDB_COOKIE</c> is set, so CI
/// never hits the network. Run it manually to confirm, against the live server, that:
///   1. <c>createBoxset</c> accepts the set-level payload (title/slug/upc/asin, no external id),
///   2. <c>createContribution</c> accepts the optional <c>boxsetId</c>, linking a per-movie
///      contribution (with its own TMDB externalId) into the boxset draft, and
///   3. the boxset draft appears in <c>myBoxsets</c> with the contributions as members.
///
/// It creates and then DELETES a throwaway boxset + two contributions — no residue on completion.
///
/// How to run (PowerShell):
///   $env:RIPARR_DISCDB_COOKIE = '&lt;paste the .AspNetCore.Identity.Application cookie value&gt;'
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~DiscDbBoxsetContributionSpike
/// Optional: RIPARR_DISCDB_BASEURL (default https://thediscdb.com),
///   RIPARR_DISCDB_TMDBID / RIPARR_DISCDB_TMDBID2 (defaults 603 / 604 = The Matrix / Reloaded).
/// </summary>
public sealed class DiscDbBoxsetContributionSpike(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private string? Cookie => Environment.GetEnvironmentVariable("RIPARR_DISCDB_COOKIE");
    private string BaseUrl => Environment.GetEnvironmentVariable("RIPARR_DISCDB_BASEURL")?.TrimEnd('/') ?? "https://thediscdb.com";
    private string TmdbId1 => Environment.GetEnvironmentVariable("RIPARR_DISCDB_TMDBID") ?? "603";
    private string TmdbId2 => Environment.GetEnvironmentVariable("RIPARR_DISCDB_TMDBID2") ?? "604";
    private string GraphQlUrl => $"{BaseUrl}/graphql/contributions";

    [Fact]
    public async Task Boxset_round_trip_links_per_movie_contributions()
    {
        if (string.IsNullOrWhiteSpace(Cookie))
        {
            output.WriteLine("SKIPPED: set RIPARR_DISCDB_COOKIE to run this live spike.");
            return; // no-op pass — keeps CI/offline runs green
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add("Cookie", $".AspNetCore.Identity.Application={Cookie}");

        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");

        // 1) createBoxset — set-level identity only, no external id.
        var boxsetId = await MutateAsync(http,
            "mutation($input: CreateBoxsetInput!){ createBoxset(input:$input){ userContributionBoxset{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
            new
            {
                input = new
                {
                    input = new
                    {
                        title = "Riparr Boxset Spike (delete me)",
                        slug = $"riparr-boxset-spike-{stamp}",
                        upc = "000000000000",
                        asin = "B00000TEST",
                        releaseDate = "2000-01-01T00:00:00Z",
                        locale = "en-us",
                        regionCode = "A",
                    },
                },
            },
            "createBoxset", "userContributionBoxset");
        output.WriteLine($"[createBoxset] encodedId={boxsetId}");
        Assert.False(string.IsNullOrEmpty(boxsetId));

        var cids = new List<string>();
        try
        {
            // 2) One contribution per movie, each with its own TMDB id, linked via boxsetId.
            foreach (var (tmdb, n) in new[] { (TmdbId1, 1), (TmdbId2, 2) })
            {
                var cid = await MutateAsync(http,
                    "mutation($input: CreateContributionInput!){ createContribution(input:$input){ userContribution{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new
                    {
                        input = new
                        {
                            input = new
                            {
                                mediaType = "movie",
                                externalId = tmdb,
                                externalProvider = "TMDB",
                                releaseDate = "2000-01-01T00:00:00Z",
                                asin = "B00000TEST",
                                upc = "000000000000",
                                frontImageUrl = "https://image.tmdb.org/t/p/w500/placeholder.jpg",
                                releaseTitle = $"Riparr Boxset Spike Movie {n} (delete me)",
                                releaseSlug = $"riparr-boxset-spike-{stamp}",
                                regionCode = "A",
                                locale = "en-us",
                                title = $"Riparr Spike Movie {n}",
                                year = "2000",
                                storageId = Guid.NewGuid().ToString(),
                                status = "PENDING",
                                boxsetId,
                            },
                        },
                    },
                    "createContribution", "userContribution");
                output.WriteLine($"[createContribution {n}] encodedId={cid} (boxsetId={boxsetId})");
                Assert.False(string.IsNullOrEmpty(cid));
                cids.Add(cid!);
            }

            // 3) The boxset draft lists both contributions as members.
            var (status, body) = await PostRawAsync(http,
                "query { myBoxsets { nodes { encodedId title members { contribution { encodedId } } } } }", null);
            output.WriteLine($"[myBoxsets] HTTP {(int)status}\n{Trunc(body)}");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains(boxsetId!, body);
            foreach (var cid in cids) Assert.Contains(cid, body);
        }
        finally
        {
            // 4) Clean up: delete the contributions, then the boxset — no residue.
            foreach (var cid in cids)
            {
                var (s, b) = await PostRawAsync(http,
                    "mutation($input: DeleteContributionInput!){ deleteContribution(input:$input){ boolean errors{ code:__typename ... on Error{ message } } } }",
                    new { input = new { contributionId = cid } });
                output.WriteLine($"[deleteContribution {cid}] HTTP {(int)s}\n{Trunc(b)}");
            }
            var (ds, db) = await PostRawAsync(http,
                "mutation($input: DeleteBoxsetInput!){ deleteBoxset(input:$input){ boolean errors{ code:__typename ... on Error{ message } } } }",
                new { input = new { boxsetId } });
            output.WriteLine($"[deleteBoxset] HTTP {(int)ds}\n{Trunc(db)}");
        }
    }

    private async Task<string?> MutateAsync(HttpClient http, string query, object variables, string field, string idContainer)
    {
        var (status, body) = await PostRawAsync(http, query, variables);
        output.WriteLine($"[{field}] HTTP {(int)status}\n{Trunc(body)}");
        Assert.Equal(HttpStatusCode.OK, status);

        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.TryGetProperty("errors", out var top) && top.GetArrayLength() > 0,
            $"{field}: transport/GraphQL errors: {body}");

        var payload = doc.RootElement.GetProperty("data").GetProperty(field);
        if (payload.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            Assert.Fail($"{field}: payload errors: {errs}");

        return payload.GetProperty(idContainer).GetProperty("encodedId").GetString();
    }

    private async Task<(HttpStatusCode, string)> PostRawAsync(HttpClient http, string query, object? variables)
    {
        var req = variables is null ? new { query } : (object)new { query, variables };
        using var resp = await http.PostAsJsonAsync(GraphQlUrl, req, Json);
        var body = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, body);
    }

    private static string Trunc(string s) => s.Length > 1200 ? s[..1200] + " …" : s;
}
