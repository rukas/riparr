using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;

namespace Riparr.Infrastructure.Library;

/// <summary>SQLite-backed <see cref="IWishListStore"/>: a <c>wishlist</c> table in <c>riparr-releases.db</c>, one row
/// per entry with the entry as JSON (the list is small; nothing queries inside it).</summary>
public sealed class SqliteWishListStore : IWishListStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public SqliteWishListStore(IOptionsMonitor<RiparrOptions> options)
    {
        var dataDir = Path.GetFullPath(options.CurrentValue.DataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataDir, "riparr-releases.db") }.ToString();

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS wishlist (
                Id        TEXT PRIMARY KEY,
                Json      TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<IReadOnlyList<WishItem>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Json FROM wishlist;";
        var items = new List<WishItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (JsonSerializer.Deserialize<WishItem>(reader.GetString(0), JsonOptions) is { } item) items.Add(item);
        }
        return items.OrderByDescending(i => i.AddedAt).ToList();
    }

    public async Task<WishItem?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Json FROM wishlist WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return await cmd.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<WishItem>(json, JsonOptions) : null;
    }

    public async Task SaveAsync(WishItem item, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO wishlist (Id, Json, UpdatedAt) VALUES ($id, $json, $at)
                ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json, UpdatedAt = excluded.UpdatedAt;
                """;
            cmd.Parameters.AddWithValue("$id", item.Id.ToString());
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(item, JsonOptions));
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM wishlist WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }
}
