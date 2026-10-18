using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Configuration;

/// <summary>
/// SQLite-backed <see cref="IDriveAliasStore"/>: a <c>drive_aliases</c> table in the same
/// <c>riparr-settings.db</c> as <see cref="SqliteSettingsStore"/>. Kept out of the key/value settings
/// table because hardware ids can contain <c>:</c>, the configuration key separator. The rows are cached
/// in memory — the drive board reads them on every render.
/// </summary>
public sealed class SqliteDriveAliasStore : IDriveAliasStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();
    private Dictionary<string, string>? _cache;

    /// <summary>DI constructor — resolves the database location from options.</summary>
    public SqliteDriveAliasStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteDriveAliasStore(string dataPath)
    {
        var dataDir = Path.GetFullPath(dataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "riparr-settings.db"),
        }.ToString();

        EnsureSchema();
    }

    /// <summary>Build a store for a resolved data directory (tests).</summary>
    public static SqliteDriveAliasStore ForDataPath(string dataPath) => new(dataPath);

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS drive_aliases (
                HardwareId TEXT PRIMARY KEY COLLATE NOCASE,
                Alias      TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, string> GetAll()
    {
        lock (_gate)
        {
            if (_cache is null)
            {
                _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT HardwareId, Alias FROM drive_aliases;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    _cache[reader.GetString(0)] = reader.GetString(1);
            }
            return new Dictionary<string, string>(_cache, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Set(string hardwareId, string? alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardwareId);
        alias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
        lock (_gate)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            if (alias is null)
            {
                cmd.CommandText = "DELETE FROM drive_aliases WHERE HardwareId = $id;";
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO drive_aliases (HardwareId, Alias) VALUES ($id, $alias)
                    ON CONFLICT(HardwareId) DO UPDATE SET Alias = excluded.Alias;
                    """;
                cmd.Parameters.AddWithValue("$alias", alias);
            }
            cmd.Parameters.AddWithValue("$id", hardwareId);
            cmd.ExecuteNonQuery();
            _cache = null;
        }
    }
}
