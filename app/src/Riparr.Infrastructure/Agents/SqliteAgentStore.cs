using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Agents;

/// <summary>A paired Riparr Agent: its id (the drive source id), name and when it was last connected.</summary>
public sealed record AgentPairing(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt);

/// <summary>
/// The agents allowed to connect, in an <c>agents</c> table of <c>riparr-settings.db</c>. Pairing an agent
/// makes a random token that's shown once and stored only as its SHA-256 hash; the agent presents the token
/// on every connection and upload. Revoking deletes the row, so the token stops working at once.
/// </summary>
public sealed class SqliteAgentStore
{
    /// <summary>Every token starts with this, so a pasted token is recognisable.</summary>
    public const string TokenPrefix = "rpa_";

    private readonly string _connectionString;
    private readonly object _gate = new();

    /// <summary>DI constructor - resolves the database location from options.</summary>
    public SqliteAgentStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteAgentStore(string dataPath)
    {
        var dataDir = Path.GetFullPath(dataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "riparr-settings.db"),
        }.ToString();

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS agents (
                Id         TEXT PRIMARY KEY,
                Name       TEXT NOT NULL,
                TokenHash  TEXT NOT NULL UNIQUE,
                CreatedAt  TEXT NOT NULL,
                LastSeenAt TEXT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Build a store for a resolved data directory (tests).</summary>
    public static SqliteAgentStore ForDataPath(string dataPath) => new(dataPath);

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    /// <summary>Pair a new agent. Returns it and its token; the token is never retrievable again.</summary>
    public (AgentPairing Agent, string Token) Create(string name)
    {
        var token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var agent = new AgentPairing(Guid.NewGuid().ToString("N")[..12], Clean(name), DateTimeOffset.UtcNow, null);
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO agents (Id, Name, TokenHash, CreatedAt) VALUES ($id, $name, $hash, $created);";
            cmd.Parameters.AddWithValue("$id", agent.Id);
            cmd.Parameters.AddWithValue("$name", agent.Name);
            cmd.Parameters.AddWithValue("$hash", Hash(token));
            cmd.Parameters.AddWithValue("$created", agent.CreatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        return (agent, token);
    }

    /// <summary>The agent a token belongs to, or null for an unknown or revoked token.</summary>
    public AgentPairing? FindByToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return null;
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Name, CreatedAt, LastSeenAt FROM agents WHERE TokenHash = $hash;";
            cmd.Parameters.AddWithValue("$hash", Hash(token.Trim()));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? Read(reader) : null;
        }
    }

    public IReadOnlyList<AgentPairing> GetAll()
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Name, CreatedAt, LastSeenAt FROM agents ORDER BY CreatedAt;";
            using var reader = cmd.ExecuteReader();
            var all = new List<AgentPairing>();
            while (reader.Read()) all.Add(Read(reader));
            return all;
        }
    }

    /// <summary>Record that the agent connected now, under the name it reports.</summary>
    public void Seen(string id, string name)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE agents SET LastSeenAt = $seen, Name = $name WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$seen", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$name", Clean(name));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Revoke an agent: its token stops working.</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM agents WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    private static AgentPairing Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind),
        r.IsDBNull(3) ? null : DateTimeOffset.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind));

    private static string Clean(string name) => string.IsNullOrWhiteSpace(name) ? "Agent" : name.Trim()[..Math.Min(name.Trim().Length, 60)];

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
