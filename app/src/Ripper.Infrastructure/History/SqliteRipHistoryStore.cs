using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.History;

/// <summary>
/// SQLite-backed rip-job history. One row per job (keyed by job id; re-recording replaces it), with
/// the per-title detail stored as a JSON column. The DB lives under <see cref="RipperOptions.DataPath"/>
/// so it persists across restarts (map a Docker volume there). Self-contained — no EF Core.
/// </summary>
public sealed class SqliteRipHistoryStore : IRipHistoryStore
{
    private readonly string _connectionString;
    private readonly ILogger<SqliteRipHistoryStore> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new();

    public SqliteRipHistoryStore(IOptionsMonitor<RipperOptions> options, ILogger<SqliteRipHistoryStore> logger)
    {
        _logger = logger;
        var dataDir = Path.GetFullPath(options.CurrentValue.DataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "ripper-history.db"),
        }.ToString();

        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = Open();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS rip_history (
                Id                  TEXT PRIMARY KEY,
                DiscName            TEXT NOT NULL,
                OutputDirectory     TEXT NOT NULL,
                Status              TEXT NOT NULL,
                TitleCount          INTEGER NOT NULL,
                CompletedTitleCount INTEGER NOT NULL,
                CreatedAt           TEXT NOT NULL,
                RecordedAt          TEXT NOT NULL,
                TitlesJson          TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        // Additive migration for the multi-disc release columns (Session 20). Existing rows get NULLs,
        // which read back as a single-disc rip. ADD COLUMN is the only ALTER SQLite needs here.
        var existing = ExistingColumns(conn);
        foreach (var (name, type) in new[]
                 {
                     ("ReleaseKey", "TEXT"),
                     ("ReleaseTitle", "TEXT"),
                     ("DiscNumber", "INTEGER"),
                     ("DiscCount", "INTEGER"),
                 })
        {
            if (existing.Contains(name)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE rip_history ADD COLUMN {name} {type};";
            alter.ExecuteNonQuery();
        }
    }

    private static HashSet<string> ExistingColumns(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(rip_history);";
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1)); // column 1 = "name"
        }
        return cols;
    }

    public async Task RecordAsync(RipJob job, CancellationToken ct = default)
    {
        var titles = job.Titles
            .Select(t => new RipHistoryTitle(t.TitleIndex, t.OutputFileName, t.Status, t.Error))
            .ToList();

        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO rip_history
                (Id, DiscName, OutputDirectory, Status, TitleCount, CompletedTitleCount, CreatedAt, RecordedAt, TitlesJson,
                 ReleaseKey, ReleaseTitle, DiscNumber, DiscCount)
            VALUES
                ($id, $disc, $out, $status, $count, $completed, $created, $recorded, $titles,
                 $releaseKey, $releaseTitle, $discNumber, $discCount);
            """;
        cmd.Parameters.AddWithValue("$id", job.Id.ToString());
        cmd.Parameters.AddWithValue("$disc", job.DiscName);
        cmd.Parameters.AddWithValue("$out", job.OutputDirectory);
        cmd.Parameters.AddWithValue("$status", job.Status.ToString());
        cmd.Parameters.AddWithValue("$count", titles.Count);
        cmd.Parameters.AddWithValue("$completed", titles.Count(t => t.Status == RipJobStatus.Completed));
        cmd.Parameters.AddWithValue("$created", job.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$recorded", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$titles", JsonSerializer.Serialize(titles, JsonOptions));
        cmd.Parameters.AddWithValue("$releaseKey", (object?)job.ReleaseKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$releaseTitle", (object?)job.ReleaseTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$discNumber", (object?)job.DiscNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$discCount", job.DiscCount);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<RipHistoryEntry>> GetRecentAsync(int limit = 200, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, DiscName, OutputDirectory, Status, TitleCount, CompletedTitleCount, CreatedAt, RecordedAt, TitlesJson,
                   ReleaseKey, ReleaseTitle, DiscNumber, DiscCount
            FROM rip_history
            ORDER BY RecordedAt DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        var entries = new List<RipHistoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var titles = JsonSerializer.Deserialize<List<RipHistoryTitle>>(reader.GetString(8), JsonOptions) ?? [];
            entries.Add(new RipHistoryEntry(
                Id: Guid.Parse(reader.GetString(0)),
                DiscName: reader.GetString(1),
                OutputDirectory: reader.GetString(2),
                Status: Enum.TryParse<RipJobStatus>(reader.GetString(3), out var s) ? s : RipJobStatus.Completed,
                TitleCount: reader.GetInt32(4),
                CompletedTitleCount: reader.GetInt32(5),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(6)),
                RecordedAt: DateTimeOffset.Parse(reader.GetString(7)),
                Titles: titles,
                ReleaseKey: reader.IsDBNull(9) ? null : reader.GetString(9),
                ReleaseTitle: reader.IsDBNull(10) ? null : reader.GetString(10),
                DiscNumber: reader.IsDBNull(11) ? null : reader.GetInt32(11),
                DiscCount: reader.IsDBNull(12) ? 1 : reader.GetInt32(12)));
        }

        return entries;
    }

    private SqliteConnection Open() => new(_connectionString);
}
