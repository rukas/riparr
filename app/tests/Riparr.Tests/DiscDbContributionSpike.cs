using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Abstractions;

namespace Riparr.Tests;

/// <summary>
/// THROWAWAY auth/contract spike for the automated-contribution feature. It is <b>not</b> part of the
/// normal suite: it no-ops (passes) unless <c>RIPARR_DISCDB_COOKIE</c> is set, so CI never hits the
/// network. Run it manually to confirm, against the live server, that:
///   1. replaying the <c>.AspNetCore.Identity.Application</c> cookie authenticates the GraphQL endpoint
///      (<c>myContributions</c> returns instead of a 302/empty), and
///   2. a full <c>createContribution → createDisc → addItemToDisc → deleteContribution</c> round-trip
///      succeeds with the payload shapes the plan assumes (externalId/externalProvider, storageId UUID,
///      status enum, <c>size</c> as String, a remote http frontImageUrl).
///
/// It creates and then DELETES a throwaway contribution, so it leaves no residue when it completes.
///
/// How to run (PowerShell):
///   $env:RIPARR_DISCDB_COOKIE = '&lt;paste the .AspNetCore.Identity.Application cookie value&gt;'
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~DiscDbContributionSpike
/// Optional overrides: RIPARR_DISCDB_BASEURL (default https://thediscdb.com),
///   RIPARR_DISCDB_TMDBID (default 603 = The Matrix, a movie).
/// </summary>
public sealed class DiscDbContributionSpike(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private string? Cookie => Environment.GetEnvironmentVariable("RIPARR_DISCDB_COOKIE");
    private string BaseUrl => Environment.GetEnvironmentVariable("RIPARR_DISCDB_BASEURL")?.TrimEnd('/') ?? "https://thediscdb.com";
    private string TmdbId => Environment.GetEnvironmentVariable("RIPARR_DISCDB_TMDBID") ?? "603";
    private string GraphQlUrl => $"{BaseUrl}/graphql/contributions";

    [Fact]
    public async Task Cookie_replay_authenticates_and_full_round_trip_succeeds()
    {
        if (string.IsNullOrWhiteSpace(Cookie))
        {
            output.WriteLine("SKIPPED: set RIPARR_DISCDB_COOKIE to run this live spike.");
            return; // no-op pass — keeps CI/offline runs green
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add("Cookie", $".AspNetCore.Identity.Application={Cookie}");

        // 1) Auth probe — myContributions must resolve to the user (not 302/empty).
        var (authStatus, authBody) = await PostRawAsync(http,
            "query { myContributions { nodes { encodedId title } } }", variables: null);
        output.WriteLine($"[auth] HTTP {(int)authStatus}\n{Trunc(authBody)}");
        Assert.Equal(HttpStatusCode.OK, authStatus); // 302 => cookie missing/expired
        using (var authDoc = JsonDocument.Parse(authBody))
        {
            Assert.False(authDoc.RootElement.TryGetProperty("errors", out var e) && e.GetArrayLength() > 0,
                $"myContributions returned errors: {authBody}");
        }

        // 2) createContribution — the tricky payload (enum status, UUID storageId, String year, http image).
        var contributionInput = new
        {
            input = new
            {
                mediaType = "movie",
                externalId = TmdbId,
                externalProvider = "TMDB",
                releaseDate = "2000-01-01T00:00:00Z",
                asin = "B00000TEST",
                upc = "000000000000",
                frontImageUrl = "https://image.tmdb.org/t/p/w500/placeholder.jpg",
                releaseTitle = "Riparr Spike (delete me)",
                releaseSlug = $"riparr-spike-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}",
                regionCode = "1",
                locale = "en-US",
                title = "Riparr Spike",
                year = "2000",
                storageId = Guid.NewGuid().ToString(),
                status = "PENDING", // HotChocolate enum values are CONSTANT_CASE (UserContributionStatus.Pending)
            }
        };
        var cid = await MutateAsync(http,
            "mutation($input: CreateContributionInput!){ createContribution(input:$input){ userContribution{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
            new { input = contributionInput }, "createContribution", "userContribution");
        output.WriteLine($"[createContribution] encodedId={cid}");
        Assert.False(string.IsNullOrEmpty(cid));

        try
        {
            // 3) createDisc — pass the content hash directly (no hashDisc / folder-picker).
            var did = await MutateAsync(http,
                "mutation($input: CreateDiscInput!){ createDisc(input:$input){ userContributionDisc{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                new { input = new { contributionId = cid, contentHash = "0123456789ABCDEF0123456789ABCDEF", format = "Blu-ray", name = "Disc 1", slug = "bd" } },
                "createDisc", "userContributionDisc");
            output.WriteLine($"[createDisc] encodedId={did}");
            Assert.False(string.IsNullOrEmpty(did));

            // 4) addItemToDisc — note size is a String, season/episode omitted for a movie.
            var itemId = await MutateAsync(http,
                "mutation($input: AddItemToDiscInput!){ addItemToDisc(input:$input){ userContributionDiscItem{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                new { input = new { contributionId = cid, discId = did, name = "Feature", source = "00800.mpls", duration = "2:16:00", size = "34359738368", chapterCount = 12, segmentCount = 1, segmentMap = "0", type = "Movie" } },
                "addItemToDisc", "userContributionDiscItem");
            output.WriteLine($"[addItemToDisc] encodedId={itemId}");
            Assert.False(string.IsNullOrEmpty(itemId));
        }
        finally
        {
            // 5) deleteContribution — clean up so the spike leaves no residue.
            var (delStatus, delBody) = await PostRawAsync(http,
                "mutation($input: DeleteContributionInput!){ deleteContribution(input:$input){ boolean errors{ code:__typename ... on Error{ message } } } }",
                new { input = new { contributionId = cid } });
            output.WriteLine($"[deleteContribution] HTTP {(int)delStatus}\n{Trunc(delBody)}");
        }
    }

    /// <summary>POST a GraphQL op, assert HTTP 200 + no top-level/payload errors, return the payload's
    /// nested <paramref name="idContainer"/>.encodedId.</summary>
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
