using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;

namespace Riparr.Infrastructure.Plex;

/// <summary>
/// Riparr's copy of the Plex Watchlist, used as an extra source for the wish list when Settings → Plex says so.
/// Refreshed on the Plex library schedule (<see cref="PlexLibraryWorker"/>) and on demand, and kept in SQLite so the
/// last good copy still works when plex.tv is down, the sign-in has lapsed or the endpoint changes shape. Shows get
/// their TMDB season list here, so "the whole series" can tick off season by season.
/// </summary>
public sealed class PlexWatchlist
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly PlexWatchlistClient _client;
    private readonly ITmdbClient _tmdb;
    private readonly IOptionsMonitor<RiparrOptions> _options;
    private readonly ILogger<PlexWatchlist> _logger;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private IReadOnlyList<PlexWatchItem> _items = [];

    public PlexWatchlist(PlexWatchlistClient client, ITmdbClient tmdb, IOptionsMonitor<RiparrOptions> options, ILogger<PlexWatchlist> logger)
    {
        _client = client;
        _tmdb = tmdb;
        _options = options;
        _logger = logger;
        var dataDir = Path.GetFullPath(options.CurrentValue.DataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDir, "riparr-releases.db") }.ToString();
        LoadCache();
    }

    /// <summary>Settings → Plex → "Use my Plex Watchlist as part of my wish list".</summary>
    public bool Enabled => _options.CurrentValue.WishList.UsePlexWatchlist;

    /// <summary>Every item on the Watchlist (last good copy), matched to TMDB or not.</summary>
    public IReadOnlyList<PlexWatchItem> All => _items;

    /// <summary>The items the wish list uses: on, and matched to a TMDB id.</summary>
    public IReadOnlyList<PlexWatchItem> Items => Enabled ? _items.Where(i => i.TmdbId is not null).ToList() : [];

    /// <summary>Items Plex has no TMDB id for, which the wish list can't check.</summary>
    public IReadOnlyList<PlexWatchItem> Unmatched => Enabled ? _items.Where(i => i.TmdbId is null).ToList() : [];

    /// <summary>When the copy was last read from Plex.</summary>
    public DateTimeOffset? RefreshedAt { get; private set; }

    /// <summary>Why the last refresh failed; null when it worked.</summary>
    public string? LastError { get; private set; }

    public event Action? Changed;

    /// <summary>Read the Watchlist again (no-op while the setting is off). Returns the error, or null.</summary>
    public async Task<string?> RefreshAsync(CancellationToken ct = default)
    {
        if (!Enabled) return null;
        await _refreshLock.WaitAsync(ct);
        try
        {
            var result = await _client.GetWatchlistAsync(ct);
            if (!result.Ok)
            {
                LastError = result.Error;
                _logger.LogWarning("Plex Watchlist refresh failed: {Error}", result.Error);
                return result.Error;
            }

            var items = new List<PlexWatchItem>(result.Value!.Count);
            foreach (var item in result.Value!)
            {
                if (item.Kind != PlexItemKind.Show || item.TmdbId is null)
                {
                    items.Add(item);
                    continue;
                }
                // A show's seasons, from TMDB; kept from the last copy when TMDB can't be asked.
                var seasons = await _tmdb.GetSeasonNumbersAsync(item.TmdbId, ct)
                    ?? _items.FirstOrDefault(i => i.RatingKey == item.RatingKey)?.TmdbSeasons;
                items.Add(item with { TmdbSeasons = seasons });
            }

            _items = items;
            RefreshedAt = DateTimeOffset.UtcNow;
            LastError = null;
            SaveCache();
            return null;
        }
        finally
        {
            _refreshLock.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Forget an item locally once it's been taken off the Watchlist in Plex.</summary>
    public void Forget(string ratingKey)
    {
        _items = _items.Where(i => i.RatingKey != ratingKey).ToList();
        SaveCache();
        Changed?.Invoke();
    }

    private void LoadCache()
    {
        try
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS plex_watchlist (
                    Id        INTEGER PRIMARY KEY CHECK (Id = 1),
                    Json      TEXT NOT NULL,
                    FetchedAt TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Json, FetchedAt FROM plex_watchlist WHERE Id = 1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return;
            _items = JsonSerializer.Deserialize<List<PlexWatchItem>>(reader.GetString(0), JsonOptions) ?? [];
            RefreshedAt = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or FormatException)
        {
            _logger.LogWarning(ex, "Couldn't read the cached Plex Watchlist");
        }
    }

    private void SaveCache()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO plex_watchlist (Id, Json, FetchedAt) VALUES (1, $json, $at)
            ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json, FetchedAt = excluded.FetchedAt;
            """;
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(_items, JsonOptions));
        cmd.Parameters.AddWithValue("$at", (RefreshedAt ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }
}
