using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Auth;

/// <summary>
/// The account that signs in to Riparr. <see cref="PasswordHash"/> is opaque here (the web app hashes);
/// <see cref="SecurityStamp"/> changes with the password, which signs every other browser out.
/// </summary>
public sealed record RiparrAccount(string Username, string PasswordHash, string SecurityStamp, DateTimeOffset CreatedAt);

/// <summary>
/// The sign-in account, in an <c>accounts</c> table of <c>riparr-settings.db</c>. There's one: Riparr has an
/// owner, not users. Kept apart from the settings table so the hash never shows up as a setting.
/// </summary>
public sealed class SqliteAccountStore
{
    private readonly string _connectionString;
    private readonly object _gate = new();
    private RiparrAccount? _cached;
    private bool _loaded;

    /// <summary>Raised after the account is created or its password changes.</summary>
    public event Action? Changed;

    /// <summary>DI constructor - resolves the database location from options.</summary>
    public SqliteAccountStore(IOptionsMonitor<RiparrOptions> options)
        : this(options.CurrentValue.DataPath) { }

    private SqliteAccountStore(string dataPath)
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
            CREATE TABLE IF NOT EXISTS accounts (
                Username      TEXT PRIMARY KEY,
                PasswordHash  TEXT NOT NULL,
                SecurityStamp TEXT NOT NULL,
                CreatedAt     TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Build a store for a resolved data directory (tests, recovery).</summary>
    public static SqliteAccountStore ForDataPath(string dataPath) => new(dataPath);

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    /// <summary>The account, or null before one is set up. Cached: the cookie check reads it on every request.</summary>
    public RiparrAccount? Get()
    {
        lock (_gate)
        {
            if (_loaded) return _cached;
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Username, PasswordHash, SecurityStamp, CreatedAt FROM accounts LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            _cached = reader.Read()
                ? new RiparrAccount(reader.GetString(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3)))
                : null;
            _loaded = true;
            return _cached;
        }
    }

    /// <summary>Create the account. False if there already is one (there's only ever one).</summary>
    public bool Create(string username, string passwordHash)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO accounts (Username, PasswordHash, SecurityStamp, CreatedAt)
                SELECT $user, $hash, $stamp, $created
                WHERE NOT EXISTS (SELECT 1 FROM accounts);
                """;
            cmd.Parameters.AddWithValue("$user", username);
            cmd.Parameters.AddWithValue("$hash", passwordHash);
            cmd.Parameters.AddWithValue("$stamp", NewStamp());
            cmd.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
            var created = cmd.ExecuteNonQuery() == 1;
            _loaded = false;
            if (!created) return false;
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Replace the password hash. <paramref name="newStamp"/> false keeps the security stamp (a rehash of the same
    /// password on sign-in); true signs out every browser.
    /// </summary>
    public void SetPasswordHash(string passwordHash, bool newStamp = true)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = newStamp
                ? "UPDATE accounts SET PasswordHash = $hash, SecurityStamp = $stamp;"
                : "UPDATE accounts SET PasswordHash = $hash;";
            cmd.Parameters.AddWithValue("$hash", passwordHash);
            if (newStamp) cmd.Parameters.AddWithValue("$stamp", NewStamp());
            cmd.ExecuteNonQuery();
            _loaded = false;
        }
        Changed?.Invoke();
    }

    /// <summary>Remove the account (sign-in can't be on without one). Used to start over from the command line.</summary>
    public void Delete()
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM accounts;";
            cmd.ExecuteNonQuery();
            _loaded = false;
        }
        Changed?.Invoke();
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
