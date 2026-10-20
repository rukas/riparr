using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Library;

/// <summary>
/// UPCitemdb's lookup API: UPC → product title, brand and pictures. Its data is largely pulled from Amazon and eBay
/// listings, so DVD and Blu-ray coverage is decent. Uses the free trial endpoint unless a key is set (then the paid
/// <c>/v1</c> endpoint with <c>user_key</c> / <c>key_type</c> headers). Hits and misses are cached per UPC in SQLite
/// so re-scans and the other discs of a set don't spend the daily quota; a rate-limit answer isn't cached, and holds
/// further calls back until UPCitemdb says the limit resets.
/// </summary>
public sealed class UpcItemDbClient : IUpcLookupClient
{
    // A miss is asked again after a while: the catalogue grows.
    internal static readonly TimeSpan MissLifetime = TimeSpan.FromDays(30);
    internal static readonly TimeSpan HitLifetime = TimeSpan.FromDays(365);

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<RiparrOptions> _options;
    private readonly ILogger<UpcItemDbClient> _logger;
    private readonly TimeProvider _clock;
    private readonly string _connectionString;
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private string? _blockedReason;

    public UpcItemDbClient(HttpClient http, IOptionsMonitor<RiparrOptions> options, ILogger<UpcItemDbClient> logger)
        : this(http, options, logger, TimeProvider.System) { }

    internal UpcItemDbClient(HttpClient http, IOptionsMonitor<RiparrOptions> options, ILogger<UpcItemDbClient>? logger, TimeProvider clock)
    {
        _http = http;
        _options = options;
        _logger = logger ?? NullLogger<UpcItemDbClient>.Instance;
        _clock = clock;
        var dataDir = Path.GetFullPath(options.CurrentValue.DataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDir, "riparr-releases.db") }.ToString();
        EnsureSchema();
    }

    private UpcItemDbOptions Config => _options.CurrentValue.UpcItemDb;

    public async Task<UpcLookupResult> LookupAsync(string upc, CancellationToken ct = default)
    {
        if (UpcCode.Normalize(upc) is not { } core || core.Length > 14)
            return UpcLookupResult.NotFound();
        // UPCitemdb takes UPC-A (12) or EAN (13); a short code is a UPC-A with its leading zeros dropped.
        var code = core.Length <= 12 ? core.PadLeft(12, '0') : core.PadLeft(13, '0');

        if (ReadCache(core) is { } cached) return cached;

        var now = _clock.GetUtcNow();
        if (now < _blockedUntil)
            return UpcLookupResult.Unavailable(_blockedReason ?? "UPCitemdb's lookup limit was reached — try again later.");

        var result = await FetchAsync(code, ct);
        if (result.Status != UpcLookupStatus.Unavailable) WriteCache(core, result);
        return result;
    }

    private async Task<UpcLookupResult> FetchAsync(string code, CancellationToken ct)
    {
        var key = Config.ApiKey?.Trim() ?? "";
        var url = $"{Config.BaseUrl.TrimEnd('/')}/{(key.Length > 0 ? "v1" : "trial")}/lookup?upc={Uri.EscapeDataString(code)}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (key.Length > 0)
            {
                req.Headers.Add("user_key", key);
                req.Headers.Add("key_type", string.IsNullOrWhiteSpace(Config.KeyType) ? "3scale" : Config.KeyType.Trim());
            }

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var (apiCode, message) = ErrorOf(body);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests || apiCode is "TOO_FAST" or "EXCEED_LIMIT")
            {
                var reason = apiCode == "TOO_FAST"
                    ? "UPCitemdb asked Riparr to slow down — try again in a minute."
                    : "UPCitemdb's daily lookup limit was reached — try again tomorrow.";
                _blockedUntil = ResetAt(resp) ?? _clock.GetUtcNow() + (apiCode == "TOO_FAST" ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1));
                _blockedReason = reason;
                _logger.LogInformation("UPCitemdb rate limit ({Code}); holding lookups until {Until}", apiCode ?? "429", _blockedUntil);
                return UpcLookupResult.Unavailable(reason);
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return UpcLookupResult.Unavailable("UPCitemdb rejected the API key — check it in Settings → UPC lookup.");
            // A malformed code or an unknown one: the catalogue has nothing, and asking again won't change that.
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest || apiCode is "INVALID_UPC" or "NOT_FOUND")
                return UpcLookupResult.NotFound();
            if (!resp.IsSuccessStatusCode)
                return UpcLookupResult.Unavailable($"UPCitemdb answered HTTP {(int)resp.StatusCode}{(message is null ? "" : $": {message}")}.");

            return Parse(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
            return UpcLookupResult.Unavailable($"UPCitemdb couldn't be reached: {ex.Message}");
        }
    }

    /// <summary>The first item of a lookup response, or not found when there's none.</summary>
    internal static UpcLookupResult Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return UpcLookupResult.NotFound();
            foreach (var item in items.EnumerateArray())
            {
                var title = Str(item, "title")?.Trim();
                if (string.IsNullOrEmpty(title)) continue;
                string? image = null;
                if (item.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                {
                    image = images.EnumerateArray()
                        .Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : null)
                        .FirstOrDefault(u => u is not null && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
                }
                var brand = Str(item, "brand")?.Trim();
                return new UpcLookupResult(UpcLookupStatus.Found, title, string.IsNullOrEmpty(brand) ? null : brand, image);
            }
            return UpcLookupResult.NotFound();
        }
        catch (JsonException)
        {
            return UpcLookupResult.Unavailable("UPCitemdb sent an answer Riparr couldn't read.");
        }
    }

    private static (string? Code, string? Message) ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return (Str(doc.RootElement, "code"), Str(doc.RootElement, "message"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    // X-RateLimit-Reset is the epoch second the quota resets at.
    private static DateTimeOffset? ResetAt(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("X-RateLimit-Reset", out var values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
        && epoch > 0
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- Cache ----

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS upc_lookups (
                Upc       TEXT PRIMARY KEY,
                Found     INTEGER NOT NULL,
                Title     TEXT,
                Brand     TEXT,
                ImageUrl  TEXT,
                FetchedAt TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private UpcLookupResult? ReadCache(string core)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Found, Title, Brand, ImageUrl, FetchedAt FROM upc_lookups WHERE Upc = $upc;";
        cmd.Parameters.AddWithValue("$upc", core);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var found = reader.GetInt64(0) != 0;
        var fetchedAt = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
        if (_clock.GetUtcNow() - fetchedAt > (found ? HitLifetime : MissLifetime)) return null;
        return found
            ? new UpcLookupResult(UpcLookupStatus.Found, reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3))
            : UpcLookupResult.NotFound();
    }

    private void WriteCache(string core, UpcLookupResult result)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO upc_lookups (Upc, Found, Title, Brand, ImageUrl, FetchedAt) VALUES ($upc, $found, $title, $brand, $image, $at)
            ON CONFLICT(Upc) DO UPDATE SET Found = excluded.Found, Title = excluded.Title, Brand = excluded.Brand,
                ImageUrl = excluded.ImageUrl, FetchedAt = excluded.FetchedAt;
            """;
        cmd.Parameters.AddWithValue("$upc", core);
        cmd.Parameters.AddWithValue("$found", result.Status == UpcLookupStatus.Found ? 1 : 0);
        cmd.Parameters.AddWithValue("$title", (object?)result.Title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$brand", (object?)result.Brand ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$image", (object?)result.ImageUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }
}
