using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Tmdb;

/// <summary>
/// Calls TheMovieDB's REST search API directly to resolve a title's id by name. Authenticates with the
/// configured v4 read token (<c>Authorization: Bearer</c>). Modeled on <c>DiscDbContributionClient</c>:
/// options via <see cref="IOptionsMonitor{T}"/> (so a re-pasted token applies without restart), and every
/// failure path returns a friendly <see cref="TmdbSearchResult"/> rather than throwing.
/// </summary>
public sealed class TmdbClient(HttpClient http, IOptionsMonitor<RiparrOptions> options) : ITmdbClient
{
    private TmdbOptions Config => options.CurrentValue.Tmdb;

    private const int MaxHits = 8;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Config.ApiReadAccessToken);

    public async Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return TmdbSearchResult.Fail("No TMDB API token set. Add one in Settings to search by name.");
        if (string.IsNullOrWhiteSpace(query))
            return TmdbSearchResult.Success([]);

        var endpoint = mediaType switch
        {
            not null when mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("TV", StringComparison.OrdinalIgnoreCase) => "search/tv",
            not null when mediaType.Equals("Movie", StringComparison.OrdinalIgnoreCase) => "search/movie",
            _ => "search/multi",
        };
        var url = $"{Config.ApiBaseUrl.TrimEnd('/')}/{endpoint}?query={Uri.EscapeDataString(query.Trim())}&include_adult=false";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiReadAccessToken.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return TmdbSearchResult.Fail("TMDB rejected the token. Check the API token in Settings.");
            if (!resp.IsSuccessStatusCode)
                return TmdbSearchResult.Fail($"TMDB search failed (HTTP {(int)resp.StatusCode}).");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return TmdbSearchResult.Success([]);

            var hits = new List<TmdbHit>(MaxHits);
            foreach (var r in results.EnumerateArray())
            {
                if (Map(r, endpoint) is { } hit) hits.Add(hit);
                if (hits.Count >= MaxHits) break;
            }
            return TmdbSearchResult.Success(hits);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return TmdbSearchResult.Fail($"TMDB search failed: {ex.Message}");
        }
    }

    public async Task<TmdbSeason?> GetSeasonAsync(string tvId, int season, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(tvId) || season < 0) return null;
        var url = $"{Config.ApiBaseUrl.TrimEnd('/')}/tv/{Uri.EscapeDataString(tvId.Trim())}/season/{season}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiReadAccessToken.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("episodes", out var episodes) || episodes.ValueKind != JsonValueKind.Array)
                return null;
            return new TmdbSeason(season, episodes.EnumerateArray()
                .Where(e => e.TryGetProperty("episode_number", out var n) && n.ValueKind == JsonValueKind.Number)
                .Select(e => new TmdbEpisode(
                    e.GetProperty("episode_number").GetInt32(),
                    Str(e, "name") ?? "",
                    e.TryGetProperty("runtime", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : null,
                    Str(e, "overview")))
                .ToList());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<int>?> GetSeasonNumbersAsync(string tvId, CancellationToken ct = default)
    {
        if (!IsConfigured || !long.TryParse(tvId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            return null;
        var url = $"{Config.ApiBaseUrl.TrimEnd('/')}/tv/{number}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiReadAccessToken.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("seasons", out var seasons) || seasons.ValueKind != JsonValueKind.Array)
                return null;
            return seasons.EnumerateArray()
                .Where(s => s.TryGetProperty("season_number", out var n) && n.ValueKind == JsonValueKind.Number)
                .Select(s => s.GetProperty("season_number").GetInt32())
                .Distinct()
                .Order()
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<TmdbSearchResult> GetAsync(string id, string mediaType, CancellationToken ct = default)
    {
        if (!IsConfigured) return TmdbSearchResult.Fail("No TMDB API token configured.");
        if (!long.TryParse(id?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            return TmdbSearchResult.Success([]);
        var tv = mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase) || mediaType.Equals("TV", StringComparison.OrdinalIgnoreCase);
        var url = $"{Config.ApiBaseUrl.TrimEnd('/')}/{(tv ? "tv" : "movie")}/{number}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiReadAccessToken.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return TmdbSearchResult.Success([]);
            if (!resp.IsSuccessStatusCode) return TmdbSearchResult.Fail($"TMDB lookup failed (HTTP {(int)resp.StatusCode}).");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return Map(doc.RootElement, tv ? "search/tv" : "search/movie") is { } hit
                ? TmdbSearchResult.Success([hit])
                : TmdbSearchResult.Success([]);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return TmdbSearchResult.Fail($"TMDB lookup failed: {ex.Message}");
        }
    }

    // TMDB's release types: 5 is "Physical" (DVD, Blu-ray, 4K).
    private const int PhysicalReleaseType = 5;

    public async Task<IReadOnlyList<TmdbPhysicalRelease>?> GetPhysicalReleasesAsync(string movieId, CancellationToken ct = default)
    {
        if (!IsConfigured || !long.TryParse(movieId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            return null;
        var url = $"{Config.ApiBaseUrl.TrimEnd('/')}/movie/{number}/release_dates";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiReadAccessToken.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return [];

            var found = new List<TmdbPhysicalRelease>();
            foreach (var country in results.EnumerateArray())
            {
                if (Str(country, "iso_3166_1") is not { Length: > 0 } code
                    || !country.TryGetProperty("release_dates", out var dates) || dates.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var d in dates.EnumerateArray())
                {
                    if (!d.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || type.GetInt32() != PhysicalReleaseType)
                        continue;
                    // "2011-12-02T00:00:00.000Z": the date part is the release day.
                    if (Str(d, "release_date") is not { Length: >= 10 } raw
                        || !DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        continue;
                    var note = Str(d, "note")?.Trim();
                    found.Add(new TmdbPhysicalRelease(code, date, string.IsNullOrEmpty(note) ? null : note));
                }
            }
            return found;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    // Map one result element to a hit. The endpoint fixes the kind for the typed searches; /search/multi
    // carries a per-result "media_type" and we drop anything that isn't a movie or tv show (e.g. person).
    private TmdbHit? Map(JsonElement r, string endpoint)
    {
        var kind = endpoint switch
        {
            "search/movie" => "movie",
            "search/tv" => "tv",
            _ => r.TryGetProperty("media_type", out var mt) ? mt.GetString() : null,
        };
        if (kind is not ("movie" or "tv")) return null;

        if (!r.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) return null;
        var id = idEl.GetInt64().ToString(CultureInfo.InvariantCulture);

        // TV uses name/first_air_date, movies use title/release_date.
        var title = Str(r, "title") ?? Str(r, "name") ?? "";
        var year = Year(Str(r, "release_date") ?? Str(r, "first_air_date"));
        var poster = Str(r, "poster_path") is { Length: > 0 } p ? $"{Config.ImageBaseUrl.TrimEnd('/')}{p}" : null;

        return new TmdbHit(id, title, year, kind == "tv" ? "Series" : "Movie", poster);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // TMDB dates are "yyyy-MM-dd" (or empty); take the leading year, ignoring blanks/malformed values.
    private static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var y) && y > 0 ? y : null;
}
