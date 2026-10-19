using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Library;

namespace Riparr.Infrastructure.Plex;

/// <summary>
/// The signed-in account's Plex Watchlist, from Plex Discover — the same unofficial endpoints Overseerr uses for
/// watchlist sync (<c>/library/sections/watchlist/all</c>, then <c>/library/metadata/{key}</c> for an item whose ids
/// the list left out). Uses the plex.tv account token from "Sign in with Plex". Failures come back as a message,
/// never an exception, including a response whose shape has changed.
/// </summary>
public sealed class PlexWatchlistClient(HttpClient http, IOptionsMonitor<RiparrOptions> options)
{
    internal const int PageSize = 100;

    private PlexOptions Config => options.CurrentValue.Plex;

    /// <summary>The account token, or (for sign-ins made before it was kept separately) the server token.</summary>
    private string Token => Config.AccountToken is { Length: > 0 } account ? account.Trim() : Config.Token.Trim();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Config.AccountToken) || !string.IsNullOrWhiteSpace(Config.Token);

    public async Task<PlexResult<IReadOnlyList<PlexWatchItem>>> GetWatchlistAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return PlexResult<IReadOnlyList<PlexWatchItem>>.Fail("Not signed in to Plex — use Sign in with Plex in Settings → Plex.");
        try
        {
            var items = new List<PlexWatchItem>();
            for (var start = 0; ; start += PageSize)
            {
                using var page = await GetJsonAsync(
                    $"/library/sections/watchlist/all?includeGuids=1&X-Plex-Container-Start={start}&X-Plex-Container-Size={PageSize}", ct);
                if (page.Error is { } error) return PlexResult<IReadOnlyList<PlexWatchItem>>.Fail(error);
                if (!page.Doc!.RootElement.TryGetProperty("MediaContainer", out var container) || container.ValueKind != JsonValueKind.Object)
                    return PlexResult<IReadOnlyList<PlexWatchItem>>.Fail("Plex's Watchlist answer has changed shape — Riparr couldn't read it.");

                var count = 0;
                foreach (var m in Array(container, "Metadata"))
                {
                    count++;
                    if (MapItem(m) is not { } item) continue;
                    // The list sometimes leaves the ids out; the item's own page has them.
                    if (item.TmdbId is null && HasNoGuids(m)) item = await WithIdsAsync(item, ct);
                    items.Add(item);
                }
                var total = Int(container, "totalSize");
                if (count < PageSize || (total is int t && start + count >= t)) break;
            }
            return PlexResult<IReadOnlyList<PlexWatchItem>>.Success(items);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException)
        {
            if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
            return PlexResult<IReadOnlyList<PlexWatchItem>>.Fail($"Couldn't reach plex.tv: {ex.Message}");
        }
    }

    /// <summary>Take an item off the Watchlist. Returns the error, or null.</summary>
    public async Task<string?> RemoveAsync(string ratingKey, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ratingKey)) return "Not signed in to Plex.";
        try
        {
            using var req = Request(HttpMethod.Put, $"/actions/removeFromWatchlist?ratingKey={Uri.EscapeDataString(ratingKey)}");
            using var resp = await http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode ? null : $"Plex answered HTTP {(int)resp.StatusCode}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
            return $"Couldn't reach plex.tv: {ex.Message}";
        }
    }

    private async Task<PlexWatchItem> WithIdsAsync(PlexWatchItem item, CancellationToken ct)
    {
        using var detail = await GetJsonAsync($"/library/metadata/{Uri.EscapeDataString(item.RatingKey)}", ct);
        if (detail.Error is not null || !detail.Doc!.RootElement.TryGetProperty("MediaContainer", out var container)) return item;
        var m = Array(container, "Metadata").FirstOrDefault();
        return m.ValueKind == JsonValueKind.Object && TmdbOf(m) is { } tmdb ? item with { TmdbId = tmdb } : item;
    }

    internal static PlexWatchItem? MapItem(JsonElement m)
    {
        var kind = Str(m, "type") switch
        {
            "movie" => PlexItemKind.Movie,
            "show" => PlexItemKind.Show,
            _ => (PlexItemKind?)null,
        };
        if (kind is null || Str(m, "ratingKey") is not { Length: > 0 } key || Str(m, "title") is not { Length: > 0 } title) return null;
        var thumb = Str(m, "thumb");
        return new PlexWatchItem(
            key,
            kind.Value,
            title,
            Int(m, "year"),
            TmdbOf(m),
            thumb is not null && thumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? thumb : null);
    }

    private static string? TmdbOf(JsonElement m) =>
        Array(m, "Guid")
            .Select(g => Str(g, "id"))
            .FirstOrDefault(id => id is not null && id.StartsWith("tmdb://", StringComparison.OrdinalIgnoreCase))?[7..];

    private static bool HasNoGuids(JsonElement m) => !Array(m, "Guid").Any();

    private sealed record JsonReply(JsonDocument? Doc, string? Error) : IDisposable
    {
        public void Dispose() => Doc?.Dispose();
    }

    private async Task<JsonReply> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, pathAndQuery);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new JsonReply(null, "Plex refused Riparr's sign-in for the Watchlist — use Sign in with Plex again in Settings → Plex.");
        if (!resp.IsSuccessStatusCode)
            return new JsonReply(null, $"Plex Discover answered HTTP {(int)resp.StatusCode}.");
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return new JsonReply(await JsonDocument.ParseAsync(stream, cancellationToken: ct), null);
    }

    private HttpRequestMessage Request(HttpMethod method, string pathAndQuery)
    {
        var req = new HttpRequestMessage(method, $"{Config.DiscoverBaseUrl.Trim().TrimEnd('/')}{pathAndQuery}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("X-Plex-Token", Token);
        req.Headers.Add("X-Plex-Product", "Riparr");
        req.Headers.Add("X-Plex-Client-Identifier", Config.ClientId is { Length: > 0 } id ? id : "riparr");
        return req;
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt32(out var n) => n,
                JsonValueKind.String when int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                _ => null,
            }
            : null;
}
