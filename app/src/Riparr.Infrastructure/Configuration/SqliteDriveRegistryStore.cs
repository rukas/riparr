using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Configuration;

/// <summary>
/// SQLite-backed <see cref="IDriveRegistryStore"/>: a <c>drive_registry</c> table in the same
/// <c>riparr-settings.db</c> as the drive aliases and order. Rows are only ever added. Cached in memory —
/// the drive router reads them on every drive poll.
/// </summary>
public sealed class SqliteDriveRegistryStore : IDriveRegistryStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();
    private List<DriveRegistration>? _cache;

    /// <summary>DI constructor — resolves the database location from options.</summary>
    public SqliteDriveRegistryStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteDriveRegistryStore(string dataPath)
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
    public static SqliteDriveRegistryStore ForDataPath(string dataPath) => new(dataPath);

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS drive_registry (
                DriveIndex INTEGER PRIMARY KEY,
                SourceId   TEXT NOT NULL COLLATE NOCASE,
                DriveKey   TEXT NOT NULL COLLATE NOCASE,
                HardwareId TEXT NULL,
                UNIQUE (SourceId, DriveKey)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<DriveRegistration> GetAll()
    {
        lock (_gate)
        {
            if (_cache is null)
            {
                _cache = [];
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT DriveIndex, SourceId, DriveKey, HardwareId FROM drive_registry ORDER BY DriveIndex;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    _cache.Add(new DriveRegistration(
                        reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3)));
                }
            }
            return [.. _cache];
        }
    }

    public void Add(DriveRegistration registration)
    {
        lock (_gate)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO drive_registry (DriveIndex, SourceId, DriveKey, HardwareId)
                VALUES ($index, $source, $key, $hardwareId);
                """;
            cmd.Parameters.AddWithValue("$index", registration.Index);
            cmd.Parameters.AddWithValue("$source", registration.SourceId);
            cmd.Parameters.AddWithValue("$key", registration.Key);
            cmd.Parameters.AddWithValue("$hardwareId", (object?)registration.HardwareId ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            _cache = null;
        }
    }
}
