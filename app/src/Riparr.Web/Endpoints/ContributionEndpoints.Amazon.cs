using System.Globalization;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Releases;

namespace Riparr.Web.Endpoints;

// The browser extension's Amazon helper: on a product page the user picked, it reads the listing's ASIN, release
// date and gallery images, and sends the ones the user ticked to a release here. Riparr downloads the chosen
// images itself (only from Amazon's image servers) and stores them like an uploaded cover.
public static partial class ContributionEndpoints
{
    /// <summary>A release as the extension's bar shows it: enough to say which release, and what it already has
    /// so the bar can leave those boxes unticked.</summary>
    public sealed record AmazonReleaseSummary(
        Guid Id, string Name, string? Upc, string? Format, string? Asin, string? ReleaseDate, bool HasFront, bool HasBack);

    /// <summary>What the extension sends: each field is optional, and only the ones sent are changed.
    /// <c>ReleaseDate</c> is the text as the Amazon page writes it.</summary>
    public sealed record AmazonListingPayload(string? Asin, string? ReleaseDate, string? FrontImageUrl, string? BackImageUrl);

    public sealed record AmazonApplyResult(string Name, IReadOnlyList<string> Applied);

    // Amazon's full-size images run a few MB at most; this leaves room without letting a bad link fill the disk.
    private const long MaxAmazonImageBytes = 20 * 1024 * 1024;

    private static async Task<IResult> ListReleasesAsync(
        HttpRequest request, IOptionsMonitor<RiparrOptions> options, IReleaseStore releases, CancellationToken ct)
    {
        if (!Authorized(request, options)) return Results.StatusCode(StatusCodes.Status403Forbidden);

        // The releases still being worked on in Contributions: not matched on TheDiscDB, not already imported there.
        var all = await releases.GetAllAsync(ct);
        var open = all.Where(r => !r.Identified && !r.AllImported).Take(50).Select(Summarize).ToList();
        return Results.Ok(open);
    }

    private static async Task<IResult> GetReleaseAsync(
        Guid id, HttpRequest request, IOptionsMonitor<RiparrOptions> options, IReleaseStore releases, CancellationToken ct)
    {
        if (!Authorized(request, options)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return await releases.GetAsync(id, ct) is { } release ? Results.Ok(Summarize(release)) : Results.NotFound();
    }

    private static async Task<IResult> ApplyListingAsync(
        Guid id,
        AmazonListingPayload payload,
        HttpRequest request,
        IOptionsMonitor<RiparrOptions> options,
        IReleaseStore releases,
        ICoverStore covers,
        IHttpClientFactory http,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!Authorized(request, options)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (await releases.GetAsync(id, ct) is not { } release) return Results.NotFound("That release isn't in Riparr any more.");

        // Check everything before changing anything, so a bad field doesn't leave half the listing applied.
        string? asin = null;
        if (!string.IsNullOrWhiteSpace(payload.Asin))
        {
            if (!AmazonListing.TryParseAsin(payload.Asin, out var parsedAsin))
                return Results.BadRequest($"\"{payload.Asin}\" isn't an ASIN.");
            asin = parsedAsin;
        }

        string? date = null;
        if (!string.IsNullOrWhiteSpace(payload.ReleaseDate))
        {
            if (!AmazonListing.TryParseReleaseDate(payload.ReleaseDate, out var parsed))
                return Results.BadRequest($"Couldn't read \"{payload.ReleaseDate}\" as a date.");
            date = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        var images = new List<(CoverSide Side, string Url)>();
        if (!string.IsNullOrWhiteSpace(payload.FrontImageUrl)) images.Add((CoverSide.Front, payload.FrontImageUrl.Trim()));
        if (!string.IsNullOrWhiteSpace(payload.BackImageUrl)) images.Add((CoverSide.Back, payload.BackImageUrl.Trim()));
        if (images.Any(i => !AmazonListing.IsAmazonImageUrl(i.Url)))
            return Results.BadRequest("Riparr only takes images from Amazon's image servers.");

        if (asin is null && date is null && images.Count == 0) return Results.BadRequest("Nothing was picked to send.");

        // Download and store the images first: if one fails, nothing else has changed yet.
        var stored = new Dictionary<CoverSide, string>();
        foreach (var (side, url) in images)
        {
            try
            {
                var bytes = await DownloadImageAsync(http, url, ct);
                using var stream = new MemoryStream(bytes);
                stored[side] = await covers.SaveAsync(id, side, stream, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                loggers.CreateLogger("Riparr.AmazonListing").LogWarning(ex, "Couldn't fetch the {Side} image {Url}", side, url);
                var sideName = side == CoverSide.Front ? "front" : "back";
                return Results.Problem($"Couldn't download the {sideName} image from Amazon: {ex.Message}",
                    statusCode: StatusCodes.Status502BadGateway);
            }
        }

        var updated = await releases.UpdateAsync(id, r =>
        {
            if (asin is not null) r.Asin = asin;
            if (date is not null) r.ReleaseDate = date;
            if (stored.TryGetValue(CoverSide.Front, out var front)) r.CoverUrl = front;
            if (stored.TryGetValue(CoverSide.Back, out var back)) r.BackCoverUrl = back;
        }, ct);
        if (updated is null) return Results.NotFound("That release isn't in Riparr any more.");

        // Open Contributions editors pick the new values up from this (covers, ASIN and date alike).
        covers.Announce(id);

        var applied = new List<string>();
        if (asin is not null) applied.Add("ASIN");
        if (date is not null) applied.Add("release date");
        if (stored.ContainsKey(CoverSide.Front)) applied.Add("front cover");
        if (stored.ContainsKey(CoverSide.Back)) applied.Add("back cover");
        return Results.Ok(new AmazonApplyResult(updated.DisplayName, applied));
    }

    private static async Task<byte[]> DownloadImageAsync(IHttpClientFactory http, string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var client = http.CreateClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxAmazonImageBytes)
            throw new InvalidDataException("The image is too large.");

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > MaxAmazonImageBytes) throw new InvalidDataException("The image is too large.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static AmazonReleaseSummary Summarize(Release r) => new(
        r.Id,
        r.DisplayName,
        r.Upc,
        r.Discs.FirstOrDefault()?.Format,
        string.IsNullOrWhiteSpace(r.Asin) || LabelRelease.IsSyntheticAsin(r.Asin) ? null : r.Asin,
        DateTimeOffset.TryParse(r.ReleaseDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null,
        !string.IsNullOrWhiteSpace(r.CoverUrl),
        !string.IsNullOrWhiteSpace(r.BackCoverUrl));
}
