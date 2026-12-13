using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Contribution;
using Riparr.Core.Metadata;

namespace Riparr.Infrastructure.DiscDb;

/// <summary>
/// Talks to TheDiscDB's contribution flow. <see cref="SubmitContributionAsync"/> drives the
/// authenticated GraphQL mutations (createContribution → createDisc → addItemToDisc, then addChapterToItem for a title split into episodes) by replaying the
/// user's captured session cookie, then uploads the raw MakeMKV log via the anonymous log endpoint.
/// The server re-parses the uploaded log and recomputes the disc hash, so the mutations only carry
/// identity + the per-title summary, not the log itself.
/// </summary>
public sealed class DiscDbContributionClient(HttpClient http, IOptionsMonitor<RiparrOptions> options, ICoverStore? covers = null)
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
            return new(false, "No TheDiscDB session cookie set. Paste it in Settings to submit from Riparr.");

        var (result, staleResume) = await TrySubmitAsync(plan, rawLog, existingContributionId, existingDiscId, ct);

        // The stored ids pointed at a contribution/disc that no longer exists on the server (deleted) or
        // isn't ours - discard them and retry once from a fresh contribution.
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

                // Both photos are uploaded under one storageId, which the server moves into the new contribution.
                var storageId = Guid.NewGuid();
                var frontImageUrl = await ResolveCoverAsync(plan.CoverUrl, "front", storageId, ct);
                var backImageUrl = await ResolveCoverAsync(plan.BackCoverUrl, "back", storageId, ct);

                var r = await MutateAsync(
                    "mutation($input: CreateContributionInput!){ createContribution(input:$input){ userContribution{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new { input = new { input = BuildContributionInput(plan, frontImageUrl, backImageUrl, storageId) } },
                    "createContribution", "userContribution", ct);
                if (!r.Ok) return (new(false, r.Error, ContributionId: cid, CookieExpired: r.CookieExpired), false);
                cid = r.Id;
            }

            // 2. Add the disc - pass the content hash directly (no hashDisc / folder-picker). The server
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

            // 3. Upload the raw MakeMKV log FIRST so the server parses the disc's titles. The site binds an
            //    added item to a parsed title by matching SegmentMap + ChapterCount + DisplaySize exactly,
            //    so items must be added with the server's own parsed values (our parser numbers some SINFO
            //    fields differently, e.g. the segment map), which we read back in step 4.
            var upload = await UploadLogsAsync(new ContributionLogTarget(cid!, did!), rawLog, ct);
            if (!upload.Success) return (new(false, upload.Error, ContributionId: cid, DiscId: did), false);

            // 4. Read the server's parsed titles, keyed by MakeMKV title index (stable - same log). Falls
            //    back to our own values if the read fails, so a submit still goes through.
            var serverTitles = await GetDiscLogTitlesAsync(cid!, did!, ct);

            // 5. Add each included title, using the server's match-keys so it binds to the parsed title and
            //    our Name/Type/Season/Episode land on it. NOTE: addItemToDisc isn't idempotent, so a resume
            //    after a partial add can duplicate items - acceptable for a draft the user reviews.
            foreach (var item in plan.Items)
            {
                serverTitles.TryGetValue(item.Index, out var serverTitle);
                var r = await MutateAsync(
                    "mutation($input: AddItemToDiscInput!){ addItemToDisc(input:$input){ userContributionDiscItem{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                    new { input = BuildItemInput(cid!, did!, item, serverTitle) },
                    "addItemToDisc", "userContributionDiscItem", ct);
                if (!r.Ok) return (new(false, r.Error, ContributionId: cid, DiscId: did, CookieExpired: r.CookieExpired), resuming && IsStaleResumeCode(r.Code));

                // 6. A title split into episodes names its chapters, so the next person ripping the disc
                //    sees where each episode starts. Only when the names line up with the server's own
                //    chapter count; addChapterToItem upserts by (1-based) index, so a re-run is harmless.
                if (ChaptersToName(item, serverTitle) is { } names)
                {
                    for (var i = 0; i < names.Count; i++)
                    {
                        var c = await MutateAsync(
                            "mutation($input: AddChapterToItemInput!){ addChapterToItem(input:$input){ userContributionChapter{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                            new { input = new { contributionId = cid, discId = did, itemId = r.Id, chapterIndex = i + 1, chapterName = names[i] } },
                            "addChapterToItem", "userContributionChapter", ct);
                        if (!c.Ok) return (new(false, c.Error, ContributionId: cid, DiscId: did, CookieExpired: c.CookieExpired), false);
                    }
                }
            }

            return (new(true, null, cid, did), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (new(false, ex.Message, ContributionId: cid, DiscId: did), false);
        }
    }

    /// <summary>
    /// Read the review status of all of the session user's contributions via the paged
    /// <c>myContributions</c> query. Live-verified contract: <c>myContributions(first:, after:)
    /// { nodes { encodedId status } pageInfo { hasNextPage endCursor } }</c>, status values
    /// CONSTANT_CASE ("PENDING" … "IMPORTED").
    /// </summary>
    public async Task<ContributionStatusesResult> GetMyContributionStatusesAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Config.AuthCookie))
            return new(false, "No TheDiscDB session cookie set. Paste it in Settings to track import status.", null);

        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        string? after = null;
        try
        {
            do
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, Config.GraphQlUrl)
                {
                    Content = JsonContent.Create(new
                    {
                        query = "query($after: String){ myContributions(first: 50, after: $after){ nodes{ encodedId status } pageInfo{ hasNextPage endCursor } } }",
                        variables = new { after },
                    }),
                };
                req.Headers.Add("Cookie", $".AspNetCore.Identity.Application={Config.AuthCookie}");

                using var resp = await http.SendAsync(req, ct);
                if (resp.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.Unauthorized)
                    return new(false, "TheDiscDB rejected the session cookie, so it's missing or expired. Log in to TheDiscDB and click Sync now in the Riparr extension, or paste the cookie into Settings again.", null, CookieExpired: true);

                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return new(false, $"myContributions failed (HTTP {(int)resp.StatusCode}): {Truncate(body)}", null);

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                    return new(false, $"myContributions: {FirstMessage(errs)}", null);
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("myContributions", out var conn) || conn.ValueKind != JsonValueKind.Object)
                    return new(false, $"myContributions: unexpected response: {Truncate(body)}", null);

                if (conn.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in nodes.EnumerateArray())
                    {
                        if (n.TryGetProperty("encodedId", out var id) && id.GetString() is { Length: > 0 } eid
                            && n.TryGetProperty("status", out var st) && st.GetString() is { Length: > 0 } status)
                            statuses[eid] = status;
                    }
                }

                after = null;
                if (conn.TryGetProperty("pageInfo", out var pi) && pi.ValueKind == JsonValueKind.Object
                    && pi.TryGetProperty("hasNextPage", out var hn) && hn.ValueKind == JsonValueKind.True
                    && pi.TryGetProperty("endCursor", out var ec) && ec.GetString() is { Length: > 0 } cursor)
                    after = cursor;
            } while (after is not null);

            return new(true, null, statuses);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, ex.Message, null);
        }
    }

    // ---- GraphQL payload builders ------------------------------------------------------------------

    // Each image url is either a remote http(s) URL (server downloads it) or a "{storageId}/front.jpg" /
    // "{storageId}/back.jpg" path backed by a pre-uploaded blob - both resolved by ResolveCoverAsync with the
    // storageId the uploads were keyed by, so the server's post-create MoveImages step finds them.
    private static object BuildContributionInput(ContributionPlan plan, string frontImageUrl, string backImageUrl, Guid storageId) => new
    {
        mediaType = NormalizeMediaType(plan.MediaType),
        externalId = plan.ExternalId,
        externalProvider = plan.ExternalProvider ?? "TMDB",
        releaseDate = ReleaseDateIso(plan.ReleaseDate, plan.Year),
        asin = plan.Asin ?? "",
        upc = plan.Upc ?? "",
        frontImageUrl,
        backImageUrl,
        releaseTitle = plan.ReleaseTitle ?? plan.MediaTitle ?? "",
        releaseSlug = plan.ReleaseSlug ?? "",
        regionCode = plan.RegionCode ?? "",
        locale = plan.Locale ?? "",
        title = plan.MediaTitle ?? plan.ReleaseTitle ?? "",
        year = plan.Year?.ToString() ?? "",
        storageId = storageId.ToString(),
        status = "PENDING", // HotChocolate enum values are CONSTANT_CASE (UserContributionStatus.Pending)
        // Optional: links a box-set member movie's contribution into its boxset draft (null otherwise).
        boxsetId = plan.BoxsetId,
    };

    public async Task<BoxsetCreateResult> CreateBoxsetAsync(BoxsetPlan plan, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Config.AuthCookie))
            return new(false, "No TheDiscDB session cookie set. Paste it in Settings to submit from Riparr.");

        try
        {
            var r = await MutateAsync(
                "mutation($input: CreateBoxsetInput!){ createBoxset(input:$input){ userContributionBoxset{ encodedId } errors{ code:__typename ... on Error{ message } } } }",
                new
                {
                    input = new
                    {
                        input = new
                        {
                            title = plan.Title,
                            slug = plan.Slug,
                            upc = plan.Upc,
                            asin = plan.Asin,
                            releaseDate = ReleaseDateIso(plan.ReleaseDate, plan.Year),
                            locale = plan.Locale,
                            regionCode = plan.RegionCode,
                            frontImageUrl = HttpImageUrl(plan.CoverUrl),
                        },
                    },
                },
                "createBoxset", "userContributionBoxset", ct);
            return r.Ok
                ? new(true, null, r.Id)
                : new(false, r.Error, CookieExpired: r.CookieExpired);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(false, ex.Message);
        }
    }

    public async Task<ExternalMetadataResult> GetExternalMetadataAsync(
        string externalId, string? mediaType = "movie", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Config.AuthCookie))
            return new(false, "No TheDiscDB session cookie configured.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Config.GraphQlUrl)
            {
                Content = JsonContent.Create(new
                {
                    query = "mutation($input: ExternalDataInput!){ externalData(input:$input){ externalMetadata{ title year imageUrl } errors{ code:__typename ... on Error{ message } } } }",
                    variables = new { input = new { externalId, mediaType = NormalizeMediaType(mediaType), provider = "TMDB" } },
                }),
            };
            req.Headers.Add("Cookie", $".AspNetCore.Identity.Application={Config.AuthCookie}");

            using var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.Unauthorized)
                return new(false, "TheDiscDB rejected the session cookie, so it's missing or expired.", CookieExpired: true);

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new(false, $"externalData failed (HTTP {(int)resp.StatusCode}): {Truncate(body)}");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                return new(false, $"externalData: {FirstMessage(errs)}");
            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("externalData", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return new(false, $"externalData: unexpected response: {Truncate(body)}");
            if (payload.TryGetProperty("errors", out var perrs) && perrs.ValueKind == JsonValueKind.Array && perrs.GetArrayLength() > 0)
                return new(false, $"externalData: {FirstMessage(perrs)}");
            if (!payload.TryGetProperty("externalMetadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return new(false, "TheDiscDB returned no metadata for that TMDB id. Check the id.");

            return new(
                true, null,
                Title: meta.TryGetProperty("title", out var t) ? t.GetString() : null,
                Year: meta.TryGetProperty("year", out var y) && y.TryGetInt32(out var yv) && yv > 0 ? yv : null,
                ImageUrl: meta.TryGetProperty("imageUrl", out var img) ? img.GetString() : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, ex.Message);
        }
    }

    // Build the addItemToDisc payload. The match-key fields (segmentMap, chapterCount, size=displaySize)
    // and the disc-derived fields (source, duration, segmentCount) come from the server's own parse of the
    // uploaded log when available - that's what its identify step matches against - while Name/Type/
    // Season/Episode carry the user's identification. Falls back to our parsed values if the server read
    // failed. Size is the human display string (e.g. "32.0 GB"), not the raw byte count.
    private static object BuildItemInput(string cid, string did, ContributionItem item, ServerTitle? server) => new
    {
        contributionId = cid,
        discId = did,
        name = item.Name,
        source = server?.Playlist ?? item.SourceFile,
        duration = server?.Length ?? item.Duration,
        size = server?.DisplaySize ?? item.DisplaySize,
        chapterCount = server?.ChapterCount ?? item.Chapters,
        segmentCount = server?.VideoSegmentCount ?? item.SegmentCount,
        segmentMap = server?.SegmentMap ?? item.SegmentMap,
        type = item.Type,
        season = item.Season?.ToString(),
        episode = item.Episode?.ToString(),
    };

    // The chapter names to send for an item: a split title's, when there's one per chapter of the title as
    // the server parsed it (a mismatch would put episode starts on the wrong chapters, so none are sent).
    private static IReadOnlyList<string>? ChaptersToName(ContributionItem item, ServerTitle? server) =>
        item.ChapterNames is { Count: > 0 } names && names.Count == (server?.ChapterCount ?? item.Chapters) ? names : null;

    /// <summary>
    /// Resolve one <c>createContribution</c> image (<paramref name="side"/> "front" or "back"), mirroring the
    /// site's own flow. A remote http(s) image is passed straight through - the server downloads it. A photo
    /// Riparr holds (a stored cover file, or an older inline <c>data:</c> image) can't be fetched by the server,
    /// so its bytes are uploaded to the authed image endpoint under <paramref name="storageId"/> and referenced as
    /// <c>{storageId}/{side}.jpg</c>; the server's post-create MoveImages step promotes it. If the upload fails
    /// the image is dropped (empty url) rather than failing the whole contribution.
    /// </summary>
    private async Task<string> ResolveCoverAsync(string? coverUrl, string side, Guid storageId, CancellationToken ct)
    {
        if (IsHttpUrl(coverUrl))
            return coverUrl!;

        // Stored covers are always JPEG; an inline image says what it is.
        byte[]? bytes = null;
        var mediaType = "image/jpeg";
        if (DataUri.TryDecodeBase64(coverUrl, out var inline, out var declared))
            (bytes, mediaType) = (inline, declared);
        else if (covers is not null)
            bytes = await covers.ReadAsync(coverUrl, ct);

        if (bytes is { Length: > 0 } && await UploadImageAsync(side, storageId, bytes, mediaType, ct))
            return $"{storageId}/{side}.jpg";

        // No image, one we couldn't upload, or a value that isn't an image - omit it.
        return "";
    }

    /// <summary>POST image bytes to the authed upload endpoint for <paramref name="side"/> (keyed by storageId),
    /// replaying the session cookie. The handler takes the first file of the multipart body, so the field name
    /// is arbitrary; returns whether the upload succeeded (best-effort - the caller drops the image on failure).</summary>
    private async Task<bool> UploadImageAsync(string side, Guid storageId, byte[] bytes, string mediaType, CancellationToken ct)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            if (MediaTypeHeaderValue.TryParse(mediaType, out var parsed))
                file.Headers.ContentType = parsed;
            content.Add(file, side, $"{side}.jpg");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl.TrimEnd('/')}/api/contribute/images/{side}/upload/{storageId}")
            {
                Content = content,
            };
            req.Headers.Add("Cookie", $".AspNetCore.Identity.Application={Config.AuthCookie}");

            using var resp = await http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    // A locally-uploaded cover is a "data:" URI (not fetchable server-side); only http(s) covers can be sent
    // straight through as a URL. Used by the boxset path, which has no pre-create upload step of its own yet.
    private static bool IsHttpUrl(string? url) =>
        url is not null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static string HttpImageUrl(string? coverUrl) => IsHttpUrl(coverUrl) ? coverUrl! : "";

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

    // releaseDate is a non-null DateTime! on the server, but only the calendar date matters. Prefer the
    // parsed release date, fall back to Jan 1 of the release year, then Unix epoch - so createContribution
    // never fails on a null date. Use the wall-clock date (d.Date), NOT ToUniversalTime: a date-only value
    // like "2020-03-24" parses at local midnight, and converting that to UTC would shift the day in +offset
    // zones (submitting 2020-03-23).
    internal static string ReleaseDateIso(string? releaseDate, int? year)
    {
        if (DateTimeOffset.TryParse(releaseDate, out var d))
            return d.Date.ToString("yyyy-MM-ddTHH:mm:ssZ");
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
            return new(false, null, "TheDiscDB rejected the session cookie, so it's missing or expired. Log in to TheDiscDB and click Sync now in the Riparr extension, or paste the cookie into Settings again.", CookieExpired: true);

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

    // Payload error codes (__typename) that mean a resume target no longer exists / isn't ours - the
    // stored ids are stale, so the submit should be retried against a fresh contribution.
    private static bool IsStaleResumeCode(string? code) =>
        code is "ContributionNotFoundError" or "InvalidIdError" or "InvalidOwnershipError";

    private static string Truncate(string s) => s.Length > 400 ? s[..400] + " …" : s;

    /// <summary>The server's parse of an uploaded disc log title - the values its identify step matches an
    /// added item against (SegmentMap + ChapterCount + DisplaySize), plus the disc-derived fields.</summary>
    private sealed record ServerTitle(int Index, int ChapterCount, string? Length, string? DisplaySize, string? Playlist, string? SegmentMap, int VideoSegmentCount);

    /// <summary>
    /// Read the server's parsed titles for a disc (after its log was uploaded), keyed by MakeMKV title
    /// index. Best-effort: returns an empty map on any failure so the caller falls back to our own values.
    /// </summary>
    private async Task<Dictionary<int, ServerTitle>> GetDiscLogTitlesAsync(string contributionId, string discId, CancellationToken ct)
    {
        var result = new Dictionary<int, ServerTitle>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Config.GraphQlUrl)
            {
                Content = JsonContent.Create(new
                {
                    query = "mutation($input: DiscLogsInput!){ discLogs(input:$input){ discLogs{ info{ titles{ index chapterCount length displaySize playlist segmentMap segments{ type } } } } errors{ code:__typename ... on Error{ message } } } }",
                    variables = new { input = new { contributionId, discId } },
                }),
            };
            req.Headers.Add("Cookie", $".AspNetCore.Identity.Application={Config.AuthCookie}");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return result;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("discLogs", out var payload) || payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("discLogs", out var logs) || logs.ValueKind != JsonValueKind.Object
                || !logs.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
                || !info.TryGetProperty("titles", out var titles) || titles.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var t in titles.EnumerateArray())
            {
                var index = t.TryGetProperty("index", out var i) && i.TryGetInt32(out var iv) ? iv : -1;
                if (index < 0) continue;
                var videoSegments = 0;
                if (t.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
                    videoSegments = segs.EnumerateArray().Count(s =>
                        s.TryGetProperty("type", out var ty) && string.Equals(ty.GetString(), "Video", StringComparison.OrdinalIgnoreCase));

                result[index] = new ServerTitle(
                    Index: index,
                    ChapterCount: t.TryGetProperty("chapterCount", out var cc) && cc.TryGetInt32(out var ccv) ? ccv : 0,
                    Length: Str(t, "length"),
                    DisplaySize: Str(t, "displaySize"),
                    Playlist: Str(t, "playlist"),
                    SegmentMap: Str(t, "segmentMap"),
                    VideoSegmentCount: videoSegments);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Best-effort - fall back to our own parsed values.
        }
        return result;

        static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;
    }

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
            // Not JSON - fall through to the generic message.
        }

        return fallback;
    }
}
