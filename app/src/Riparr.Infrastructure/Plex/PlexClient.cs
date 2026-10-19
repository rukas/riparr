using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;

namespace Riparr.Infrastructure.Plex;

/// <summary>
/// Reads a Plex Media Server's movie and TV libraries over its local HTTP API (<c>X-Plex-Token</c> header, JSON
/// responses). Modeled on <c>TmdbClient</c>: options via <see cref="IOptionsMonitor{T}"/> so a changed address
/// or token applies without a restart, and failures come back as a message, never an exception.
/// </summary>
public sealed class PlexClient(HttpClient http, IOptionsMonitor<RiparrOptions> options) : IPlexClient
{
    // Libraries are read in pages so a very large one doesn't come back as one huge response.
    internal const int PageSize = 1000;

    private PlexOptions Config => options.CurrentValue.Plex;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Config.BaseUrl) && !string.IsNullOrWhiteSpace(Config.Token);

    public async Task<PlexResult<IReadOnlyList<PlexItem>>> GetLibraryAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return PlexResult<IReadOnlyList<PlexItem>>.Fail("Plex isn't set up — use Sign in with Plex in Settings → Plex.");
        try
        {
            using var sections = await GetJsonAsync("/library/sections", ct);
            if (sections.Error is { } error) return PlexResult<IReadOnlyList<PlexItem>>.Fail(error);

            var items = new List<PlexItem>();
            foreach (var dir in Array(Container(sections.Doc!.RootElement), "Directory"))
            {
                var type = Str(dir, "type");
                if (type is not ("movie" or "show") || Str(dir, "key") is not { } key) continue;
                var library = Str(dir, "title") ?? (type == "movie" ? "Movies" : "TV Shows");

                for (var start = 0; ; start += PageSize)
                {
                    using var page = await GetJsonAsync(
                        $"/library/sections/{Uri.EscapeDataString(key)}/all?includeGuids=1&X-Plex-Container-Start={start}&X-Plex-Container-Size={PageSize}", ct);
                    if (page.Error is { } pageError) return PlexResult<IReadOnlyList<PlexItem>>.Fail(pageError);

                    var container = Container(page.Doc!.RootElement);
                    var count = 0;
                    foreach (var m in Array(container, "Metadata"))
                    {
                        count++;
                        if (MapItem(m, library) is { } item) items.Add(item);
                    }
                    var total = Int(container, "totalSize");
                    if (count < PageSize || (total is int t && start + count >= t)) break;
                }
            }
            return PlexResult<IReadOnlyList<PlexItem>>.Success(items);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException)
        {
            return PlexResult<IReadOnlyList<PlexItem>>.Fail($"Couldn't reach Plex: {ex.Message}");
        }
    }

    public async Task<PlexShowDetail?> GetShowDetailAsync(string ratingKey, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ratingKey)) return null;
        try
        {
            using var leaves = await GetJsonAsync($"/library/metadata/{Uri.EscapeDataString(ratingKey)}/allLeaves", ct);
            if (leaves.Error is not null) return null;

            var seasons = new Dictionary<int, int>();
            var versions = new List<PlexVersion>();
            foreach (var episode in Array(Container(leaves.Doc!.RootElement), "Metadata"))
            {
                var season = Int(episode, "parentIndex") ?? 0;
                seasons[season] = seasons.GetValueOrDefault(season) + 1;
                versions.AddRange(Versions(episode));
            }
            return new PlexShowDetail(
                seasons.OrderBy(s => s.Key).Select(s => new PlexSeason(s.Key, s.Value)).ToList(),
                versions.DistinctBy(v => v.Resolution).ToList());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<PlexImage?> GetThumbAsync(string ratingKey, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ratingKey)) return null;
        // Plex's transcoder scales the poster down, so a results list doesn't pull full-size artwork.
        var thumb = Uri.EscapeDataString($"/library/metadata/{ratingKey}/thumb");
        try
        {
            using var req = Request($"/photo/:/transcode?width=160&height=240&minSize=1&upscale=0&url={thumb}");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            return new PlexImage(bytes, resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record JsonReply(JsonDocument? Doc, string? Error) : IDisposable
    {
        public void Dispose() => Doc?.Dispose();
    }

    private async Task<JsonReply> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        using var req = Request(pathAndQuery);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new JsonReply(null, "Plex refused Riparr's sign-in — use Sign in with Plex again in Settings → Plex.");
        if (!resp.IsSuccessStatusCode)
            return new JsonReply(null, $"Plex answered HTTP {(int)resp.StatusCode}.");
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return new JsonReply(await JsonDocument.ParseAsync(stream, cancellationToken: ct), null);
    }

    private HttpRequestMessage Request(string pathAndQuery)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.BaseUrl.Trim().TrimEnd('/')}{pathAndQuery}");
        req.Headers.Add("X-Plex-Token", Config.Token.Trim());
        req.Headers.Add("X-Plex-Product", "Riparr");
        req.Headers.Add("X-Plex-Client-Identifier", Config.ClientId is { Length: > 0 } id ? id : "riparr");
        return req;
    }

    // Plex wraps every response in "MediaContainer".
    private static JsonElement Container(JsonElement root) =>
        root.TryGetProperty("MediaContainer", out var c) ? c : root;

    internal static PlexItem? MapItem(JsonElement m, string library)
    {
        var kind = Str(m, "type") switch
        {
            "movie" => PlexItemKind.Movie,
            "show" => PlexItemKind.Show,
            _ => (PlexItemKind?)null,
        };
        if (kind is null || Str(m, "ratingKey") is not { } key || Str(m, "title") is not { } title) return null;

        string? tmdb = null, imdb = null, tvdb = null;
        foreach (var guid in Array(m, "Guid"))
        {
            var id = Str(guid, "id");
            if (id is null) continue;
            if (id.StartsWith("tmdb://", StringComparison.OrdinalIgnoreCase)) tmdb ??= id[7..];
            else if (id.StartsWith("imdb://", StringComparison.OrdinalIgnoreCase)) imdb ??= id[7..];
            else if (id.StartsWith("tvdb://", StringComparison.OrdinalIgnoreCase)) tvdb ??= id[7..];
        }

        return new PlexItem(
            key,
            kind.Value,
            title,
            Int(m, "year"),
            tmdb,
            imdb,
            tvdb,
            Str(m, "editionTitle"),
            Versions(m),
            kind == PlexItemKind.Show ? Int(m, "childCount") : null,
            kind == PlexItemKind.Show ? Int(m, "leafCount") : null,
            library);
    }

    private static List<PlexVersion> Versions(JsonElement m) =>
        Array(m, "Media")
            .Select(media => Str(media, "videoResolution"))
            .OfType<string>()
            .Select(r => new PlexVersion(r))
            .ToList();

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt32(out var n) => n,
                JsonValueKind.String when int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                _ => null,
            }
            : null;
}
