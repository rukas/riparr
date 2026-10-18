using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Configuration;

/// <summary>
/// SQLite-backed <see cref="IDriveOrderStore"/>: a <c>drive_order</c> table in <c>riparr-settings.db</c>,
/// beside <see cref="SqliteDriveAliasStore"/>'s <c>drive_aliases</c>. Cached in memory — the drive board
/// and the status API read it on every <c>GetStatuses</c>.
/// </summary>
public sealed class SqliteDriveOrderStore : IDriveOrderStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();
    private List<string>? _cache;

    /// <summary>DI constructor — resolves the database location from options.</summary>
    public SqliteDriveOrderStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteDriveOrderStore(string dataPath)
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
    public static SqliteDriveOrderStore ForDataPath(string dataPath) => new(dataPath);

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS drive_order (
                HardwareId TEXT PRIMARY KEY COLLATE NOCASE,
                Position   INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<string> GetOrder()
    {
        lock (_gate)
        {
            if (_cache is null)
            {
                _cache = [];
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT HardwareId FROM drive_order ORDER BY Position;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) _cache.Add(reader.GetString(0));
            }
            return [.. _cache];
        }
    }

    public void SetOrder(IReadOnlyList<string> hardwareIds)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = hardwareIds.Where(id => !string.IsNullOrWhiteSpace(id) && seen.Add(id)).ToList();
        lock (_gate)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM drive_order;";
                clear.ExecuteNonQuery();
            }
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO drive_order (HardwareId, Position) VALUES ($id, $pos);";
                var id = insert.Parameters.Add("$id", SqliteType.Text);
                var pos = insert.Parameters.Add("$pos", SqliteType.Integer);
                for (var i = 0; i < ids.Count; i++)
                {
                    id.Value = ids[i];
                    pos.Value = i;
                    insert.ExecuteNonQuery();
                }
            }
            tx.Commit();
            _cache = ids;
        }
    }
}
