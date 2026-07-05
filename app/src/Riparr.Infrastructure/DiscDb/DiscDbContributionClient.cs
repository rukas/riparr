using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Contribution;

namespace Riparr.Infrastructure.DiscDb;

/// <summary>
/// Talks to TheDiscDB's contribution flow. <see cref="SubmitContributionAsync"/> drives the
/// authenticated GraphQL mutations (createContribution → createDisc → addItemToDisc) by replaying the
/// user's captured session cookie, then uploads the raw MakeMKV log via the anonymous log endpoint.
/// The server re-parses the uploaded log and recomputes the disc hash, so the mutations only carry
/// identity + the per-title summary, not the log itself.
/// </summary>
public sealed class DiscDbContributionClient(HttpClient http, IOptionsMonitor<RiparrOptions> options)
    : IDiscDbContributionClient
{
    private ContributionOptions Config => options.CurrentValue.Contribution;
    private string BaseUrl => Config.BaseUrl;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<ContributionSubmitResult> SubmitContributionAsync(
        ContributionPlan plan,
        string rawLog,
        string? existingContributionId = null,
        string? existingDiscId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Config.AuthCookie))
            return new(false, "No TheDiscDB session cookie configured — paste it in Settings to submit automatically.");

        var (result, staleResume) = await TrySubmitAsync(plan, rawLog, existingContributionId, existingDiscId, ct);

        // The stored ids pointed at a contribution/disc that no longer exists on the server (deleted) or
        // isn't ours — discard them and retry once from a fresh contribution.
        if (staleResume)
            (result, _) = await TrySubmitAsync(plan, rawLog, null, null, ct);

        return result;
    }

    private async Task<(ContributionSubmitResult result, bool staleResume)> TrySubmitAsync(
        ContributionPlan plan,
        string rawLog,
        string? existingContributionId,
        string? existingDiscId,
        CancellationToken ct)
    {
        var resuming = !string.IsNullOrEmpty(existingContributionId) || !string.IsNullOrEmpty(existingDiscId);
        var cid = existingContributionId;
        var did = existingDiscId;
        try
        {
            // 1. Create the contribution (skipped on resume). Needs the TMDB externalId, which the
            //    server requires non-null to link the release to a media item.
            if (string.IsNullOrEmpty(cid))
            {
                if (string.IsNullOrWhiteSpace(plan.ExternalId))
                    return (new(false, "This release has no TMDB id, which TheDiscDB requires to create a contribution. Match it to a DiscDB title first."), false);

                var r = await MutateAsync(
                    "mutation($input: CreateContributionInput!){ createContribution(input:$input){ userContribution{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new { input = new { input = BuildContributionInput(plan) } },
                    "createContribution", "userContribution", ct);
                if (!r.Ok) return (new(false, r.Error, ContributionId: cid, CookieExpired: r.CookieExpired), false);
                cid = r.Id;
            }

            // 2. Add the disc — pass the content hash directly (no hashDisc / folder-picker). The server
            //    upserts by content hash, so re-running on resume updates rather than duplicating.
            if (string.IsNullOrEmpty(did))
            {
                var r = await MutateAsync(
                    "mutation($input: CreateDiscInput!){ createDisc(input:$input){ userContributionDisc{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new { input = new { contributionId = cid, contentHash = plan.ContentHash, format = NormalizeFormat(plan.DiscFormat), name = plan.DiscName, slug = plan.DiscSlug } },
                    "createDisc", "userContributionDisc", ct);
                if (!r.Ok) return (new(false, r.Error, ContributionId: cid, CookieExpired: r.CookieExpired), resuming && IsStaleResumeCode(r.Code));
                did = r.Id;
            }

            // 3. Add each included title. NOTE: addItemToDisc is not idempotent, so a resume after a
            //    partial item-add can duplicate items — acceptable for a draft the user reviews before
            //    it's approved, and cheaper than fetching + diffing existing items.
            foreach (var item in plan.Items)
            {
                var r = await MutateAsync(
                    "mutation($input: AddItemToDiscInput!){ addItemToDisc(input:$input){ userContributionDiscItem{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new { input = BuildItemInput(cid!, did!, item) },
                    "addItemToDisc", "userContributionDiscItem", ct);
                if (!r.Ok) return (new(false, r.Error, ContributionId: cid, DiscId: did, CookieExpired: r.CookieExpired), resuming && IsStaleResumeCode(r.Code));
            }

            // 4. Upload the raw MakeMKV log to the anonymous endpoint using the ids we just created.
            var upload = await UploadLogsAsync(new ContributionLogTarget(cid!, did!), rawLog, ct);
            if (!upload.Success) return (new(false, upload.Error, ContributionId: cid, DiscId: did), false);

            return (new(true, null, cid, did), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (new(false, ex.Message, ContributionId: cid, DiscId: did), false);
        }
    }

    // ---- GraphQL payload builders ------------------------------------------------------------------

    private static object BuildContributionInput(ContributionPlan plan) => new
    {
        mediaType = NormalizeMediaType(plan.MediaType),
        externalId = plan.ExternalId,
        externalProvider = plan.ExternalProvider ?? "TMDB",
        releaseDate = ReleaseDateIso(plan.ReleaseDate, plan.Year),
        asin = plan.Asin ?? "",
        upc = plan.Upc ?? "",
        frontImageUrl = plan.CoverUrl ?? "",
        releaseTitle = plan.ReleaseTitle ?? plan.MediaTitle ?? "",
        releaseSlug = plan.ReleaseSlug ?? "",
        regionCode = plan.RegionCode ?? "",
        locale = plan.Locale ?? "",
        title = plan.MediaTitle ?? plan.ReleaseTitle ?? "",
        year = plan.Year?.ToString() ?? "",
        storageId = Guid.NewGuid().ToString(),
        status = "PENDING", // HotChocolate enum values are CONSTANT_CASE (UserContributionStatus.Pending)
    };

    private static object BuildItemInput(string cid, string did, ContributionItem item) => new
    {
        contributionId = cid,
        discId = did,
        name = item.Name,
        source = item.SourceFile,
        duration = item.Duration,
        // The site stores Size as the human display string (e.g. "32.0 GB"), the same value it derives
        // from the uploaded log — not the raw byte count.
        size = item.DisplaySize,
        chapterCount = item.Chapters,
        segmentCount = item.SegmentCount,
        segmentMap = item.SegmentMap,
        type = item.Type,
        season = item.Season?.ToString(),
        episode = item.Episode?.ToString(),
    };

    // DiscDB's mediaType is lowercase "movie"/"series" (Release.MediaType / DiscDB carry "Movie"/"Series"/"TV").
    private static string NormalizeMediaType(string? mediaType) =>
        mediaType is not null && (mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("TV", StringComparison.OrdinalIgnoreCase))
            ? "series"
            : "movie";

    // The Add-Disc form's format options are "4K" / "Blu-ray" / "DVD"; Riparr carries "4K UHD".
    private static string NormalizeFormat(string? format) => format?.Trim() switch
    {
        "4K UHD" or "UHD" or "4K" => "4K",
        "DVD" => "DVD",
        _ => "Blu-ray",
    };

    // releaseDate is a non-null DateTime! on the server. Prefer the parsed release date, fall back to
    // Jan 1 of the release year, then Unix epoch — so createContribution never fails on a null date.
    private static string ReleaseDateIso(string? releaseDate, int? year)
    {
        if (DateTimeOffset.TryParse(releaseDate, out var d))
            return d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        if (year is int y && y > 0)
            return new DateTimeOffset(y, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ssZ");
        return DateTimeOffset.UnixEpoch.ToString("yyyy-MM-ddTHH:mm:ssZ");
    }

    // ---- GraphQL transport ------------------------------------------------------------------------

    private readonly record struct MutationResult(bool Ok, string? Id, string? Error, bool CookieExpired, string? Code = null);

    /// <summary>POST a GraphQL mutation with the session cookie; return the nested
    /// <paramref name="idContainer"/>.encodedId, or the transport/payload error.</summary>
    private async Task<MutationResult> MutateAsync(string query, object variables, string field, string idContainer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Config.GraphQlUrl)
        {
            Content = JsonContent.Create(new { query, variables }),
        };
        // Per-request so a re-pasted cookie takes effect without restart and the shared HttpClient stays thread-safe.
        req.Headers.Add("Cookie", $".AspNetCore.Identity.Application={Config.AuthCookie}");

        using var resp = await http.SendAsync(req, ct);
        // A 302 (redirect to login) or 401 means the cookie is missing/expired.
        if (resp.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.Unauthorized)
            return new(false, null, "TheDiscDB rejected the session cookie — it's missing or expired. Re-paste it in Settings.", CookieExpired: true);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return new(false, null, $"{field} failed (HTTP {(int)resp.StatusCode}): {Truncate(body)}", CookieExpired: false);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // Top-level GraphQL errors (bad query / variable coercion).
        if (root.TryGetProperty("errors", out var topErrors) && topErrors.ValueKind == JsonValueKind.Array && topErrors.GetArrayLength() > 0)
            return new(false, null, $"{field}: {FirstMessage(topErrors)}", CookieExpired: false);

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(field, out var payload) || payload.ValueKind != JsonValueKind.Object)
            return new(false, null, $"{field}: unexpected response: {Truncate(body)}", CookieExpired: false);

        // Payload-level typed errors (auth / ownership / validation). Carry the __typename code so the
        // caller can recognize a stale-resume (contribution/disc gone) and retry fresh.
        if (payload.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
        {
            var (message, code) = FirstError(errs);
            return new(false, null, $"{field}: {message}", CookieExpired: false, Code: code);
        }

        if (payload.TryGetProperty(idContainer, out var container) && container.ValueKind == JsonValueKind.Object
            && container.TryGetProperty("encodedId", out var id) && id.GetString() is { Length: > 0 } encoded)
            return new(true, encoded, null, false);

        return new(false, null, $"{field}: no id returned: {Truncate(body)}", CookieExpired: false);
    }

    private static string FirstMessage(JsonElement errors) => FirstError(errors).Message;

    private static (string Message, string? Code) FirstError(JsonElement errors)
    {
        var first = errors[0];
        var message = first.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } msg ? msg : "unknown error";
        var code = first.TryGetProperty("code", out var c) ? c.GetString() : null;
        return (message, code);
    }

    // Payload error codes (__typename) that mean a resume target no longer exists / isn't ours — the
    // stored ids are stale, so the submit should be retried against a fresh contribution.
    private static bool IsStaleResumeCode(string? code) =>
        code is "ContributionNotFoundError" or "InvalidIdError" or "InvalidOwnershipError";

    private static string Truncate(string s) => s.Length > 400 ? s[..400] + " …" : s;

    // ---- Anonymous disc-log endpoints (unchanged) -------------------------------------------------

    public async Task<LogUploadResult> UploadLogsAsync(ContributionLogTarget target, string rawLog, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(rawLog, Encoding.UTF8, "text/plain");
            using var response = await http.PostAsync(target.LogsUrl(BaseUrl), content, ct);
            if (response.IsSuccessStatusCode) return new LogUploadResult(true, null);

            var body = await response.Content.ReadAsStringAsync(ct);
            return new LogUploadResult(false, ExtractError(body, response.StatusCode));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LogUploadResult(false, ex.Message);
        }
    }

    public async Task<LogUploadResult> ClearLogErrorAsync(ContributionLogTarget target, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.DeleteAsync(target.LogsErrorUrl(BaseUrl), ct);
            return response.IsSuccessStatusCode
                ? new LogUploadResult(true, null)
                : new LogUploadResult(false, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LogUploadResult(false, ex.Message);
        }
    }

    // The endpoint returns an RFC7807 ProblemDetails on failure; its "detail" wraps the real errors
    // after an "Errors:" marker. Pull out just those lines for a clean message, mirroring the site.
    private static string ExtractError(string responseBody, HttpStatusCode status)
    {
        var fallback = $"Upload failed (HTTP {(int)status}).";
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } text)
            {
                var idx = text.IndexOf("Errors:", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return text;

                var lines = text[(idx + "Errors:".Length)..]
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.TrimStart('-', ' '))
                    .Where(l => l.Length > 0);
                var joined = string.Join(" ", lines);
                return joined.Length > 0 ? joined : fallback;
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through to the generic message.
        }

        return fallback;
    }
}
