using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Configuration;

/// <summary>
/// SQLite-backed <see cref="ISettingsStore"/>. A single key/value table (<c>settings</c>) under
/// <see cref="RiparrOptions.DataPath"/> holds the user-editable settings; the flat rows feed a
/// configuration provider so they bind onto <c>RiparrOptions</c> like any other config source. Mirrors
/// <c>SqliteReleaseStore</c>'s conventions (Microsoft.Data.Sqlite, connection-per-call, no EF Core) but is
/// synchronous because a configuration provider's <c>Load()</c> is synchronous and reads are trivial.
/// </summary>
public sealed class SqliteSettingsStore : ISettingsStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();

    /// <summary>DI constructor — resolves the database location from options.</summary>
    public SqliteSettingsStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteSettingsStore(string dataPath)
    {
        var dataDir = Path.GetFullPath(dataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "riparr-settings.db"),
        }.ToString();

        EnsureSchema();
    }

    /// <summary>Build a store for a resolved data directory — used by the startup config source, which
    /// runs before dependency injection is available.</summary>
    public static SqliteSettingsStore ForDataPath(string dataPath) => new(dataPath);

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS settings (
                Key   TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, string> GetAll()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Key, Value FROM settings;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result[reader.GetString(0)] = reader.GetString(1);
            return result;
        }
    }

    public void Set(string key, string value)
    {
        lock (_gate)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (Key, Value) VALUES ($key, $value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
            cmd.ExecuteNonQuery();
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM settings WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", key);
            cmd.ExecuteNonQuery();
        }
    }
}
