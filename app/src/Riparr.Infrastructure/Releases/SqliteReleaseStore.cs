using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Releases;

/// <summary>
/// SQLite-backed <see cref="IReleaseStore"/>. One row per release; release identity lives in columns (so
/// UPC/ASIN lookups are cheap) and the discs (with their cached log + parsed structure + titles) ride in a
/// JSON column. The DB lives under <see cref="RiparrOptions.DataPath"/> so releases persist across restarts
/// (map a Docker volume there). Self-contained — no EF Core. Mirrors the old <c>SqliteContributionDraftStore</c>
/// / <c>SqliteRipHistoryStore</c>, which this replaces.
/// </summary>
public sealed class SqliteReleaseStore : IReleaseStore
{
    private readonly string _connectionString;
    private readonly ILogger<SqliteReleaseStore> _logger;

    // Serializes read-modify-write so no owner overwrites another's changes with a stale copy.
    // A single SemaphoreSlim is sufficient — this is a single-process app.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public SqliteReleaseStore(IOptionsMonitor<RiparrOptions> options, ILogger<SqliteReleaseStore> logger)
    {
        _logger = logger;
        var dataDir = Path.GetFullPath(options.CurrentValue.DataPath);
        Directory.CreateDirectory(dataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDir, "riparr-releases.db"),
        }.ToString();

        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = Open();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS releases (
                Id               TEXT PRIMARY KEY,
                MediaTitle       TEXT,
                Year             INTEGER,
                Upc              TEXT,
                Asin             TEXT,
                RegionCode       TEXT,
                Locale           TEXT,
                ReleaseTitle     TEXT,
                ReleaseSlug      TEXT,
                ReleaseDate      TEXT,
                CoverUrl         TEXT,
                Source           TEXT,
                MediaType        TEXT,
                Identified       INTEGER NOT NULL,
                MediaFolder      TEXT NOT NULL,
                CatalogDiscCount INTEGER,
                Status           TEXT NOT NULL,
                CreatedAt        TEXT NOT NULL,
                UpdatedAt        TEXT NOT NULL,
                DiscsJson        TEXT NOT NULL,
                PromotedAt       TEXT,
                TmdbId           TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        // DBs created before MediaType existed need the column added (additive, nullable — safe).
        using var alter = conn.CreateCommand();
        alter.CommandText = "ALTER TABLE releases ADD COLUMN MediaType TEXT;";
        try { alter.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for PromotedAt (added with the promote-to-library feature).
        using var alterPromoted = conn.CreateCommand();
        alterPromoted.CommandText = "ALTER TABLE releases ADD COLUMN PromotedAt TEXT;";
        try { alterPromoted.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for TmdbId (added with automated GraphQL contribution — the contribution's externalId).
        using var alterTmdb = conn.CreateCommand();
        alterTmdb.CommandText = "ALTER TABLE releases ADD COLUMN TmdbId TEXT;";
        try { alterTmdb.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for IsBoxset (user-asserted box set on unmatched releases; NULL reads as false).
        using var alterBoxset = conn.CreateCommand();
        alterBoxset.CommandText = "ALTER TABLE releases ADD COLUMN IsBoxset INTEGER;";
        try { alterBoxset.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for BoxsetContributionId (the TheDiscDB boxset draft id — automated submit resume state).
        using var alterBoxsetId = conn.CreateCommand();
        alterBoxsetId.CommandText = "ALTER TABLE releases ADD COLUMN BoxsetContributionId TEXT;";
        try { alterBoxsetId.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for ReidentifiedAt (background DiscDB re-check found the release upstream).
        using var alterReidentified = conn.CreateCommand();
        alterReidentified.CommandText = "ALTER TABLE releases ADD COLUMN ReidentifiedAt TEXT;";
        try { alterReidentified.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for RipComplete (user marked a partly-ripped catalogued release done; NULL reads as false).
        using var alterRipComplete = conn.CreateCommand();
        alterRipComplete.CommandText = "ALTER TABLE releases ADD COLUMN RipComplete INTEGER;";
        try { alterRipComplete.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }

        // Same for ContributionSkipped (user opted out of contributing; NULL reads as false).
        using var alterSkipped = conn.CreateCommand();
        alterSkipped.CommandText = "ALTER TABLE releases ADD COLUMN ContributionSkipped INTEGER;";
        try { alterSkipped.ExecuteNonQuery(); }
        catch (SqliteException) { /* duplicate column name — schema already current */ }
    }

    public async Task UpsertAsync(Release release, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await WriteAsync(release, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var release = await ReadAsync(id, ct);
            if (release is null) return null;

            mutate(release);
            release.RecomputeStatus();
            await WriteAsync(release, ct);
            return release;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteAsync(Release release, CancellationToken ct)
    {
        release.UpdatedAt = DateTimeOffset.UtcNow;

        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO releases
                (Id, MediaTitle, Year, Upc, Asin, RegionCode, Locale, ReleaseTitle, ReleaseSlug, ReleaseDate,
                 CoverUrl, Source, MediaType, Identified, MediaFolder, CatalogDiscCount, Status, CreatedAt, UpdatedAt, DiscsJson,
                 PromotedAt, TmdbId, IsBoxset, BoxsetContributionId, ReidentifiedAt, RipComplete, ContributionSkipped)
            VALUES
                ($id, $title, $year, $upc, $asin, $region, $locale, $relTitle, $relSlug, $relDate,
                 $cover, $source, $mediaType, $identified, $folder, $catalogCount, $status, $created, $updated, $discs,
                 $promotedAt, $tmdbId, $isBoxset, $boxsetContributionId, $reidentifiedAt, $ripComplete, $contributionSkipped);
            """;
        cmd.Parameters.AddWithValue("$id", release.Id.ToString());
        cmd.Parameters.AddWithValue("$title", (object?)release.MediaTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$year", (object?)release.Year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$upc", (object?)release.Upc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$asin", (object?)release.Asin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$region", (object?)release.RegionCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$locale", (object?)release.Locale ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relTitle", (object?)release.ReleaseTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relSlug", (object?)release.ReleaseSlug ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relDate", (object?)release.ReleaseDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cover", (object?)release.CoverUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source", (object?)release.Source?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mediaType", (object?)release.MediaType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$identified", release.Identified ? 1 : 0);
        cmd.Parameters.AddWithValue("$folder", release.MediaFolder);
        cmd.Parameters.AddWithValue("$catalogCount", (object?)release.CatalogDiscCount ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", release.Status.ToString());
        cmd.Parameters.AddWithValue("$created", release.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", release.UpdatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$discs", JsonSerializer.Serialize(release.Discs, JsonOptions));
        cmd.Parameters.AddWithValue("$promotedAt", (object?)release.PromotedAt?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tmdbId", (object?)release.TmdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$isBoxset", release.IsBoxset ? 1 : 0);
        cmd.Parameters.AddWithValue("$boxsetContributionId", (object?)release.BoxsetContributionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$reidentifiedAt", (object?)release.ReidentifiedAt?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ripComplete", release.RipComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$contributionSkipped", release.ContributionSkipped ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM releases ORDER BY UpdatedAt DESC;";

        var releases = new List<Release>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) releases.Add(Read(reader));
        return releases;
    }

    public Task<Release?> GetAsync(Guid id, CancellationToken ct = default) => ReadAsync(id, ct);

    private async Task<Release?> ReadAsync(Guid id, CancellationToken ct)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM releases WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(upc) && string.IsNullOrWhiteSpace(asin)) return null;

        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // Newest release whose UPC or ASIN matches. A NULL arg never matches (the guards keep a missing
        // UPC from matching rows whose UPC is also NULL).
        cmd.CommandText = $"""
            SELECT {Columns} FROM releases
            WHERE ($upc IS NOT NULL AND Upc = $upc) OR ($asin IS NOT NULL AND Asin = $asin)
            ORDER BY UpdatedAt DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$upc", string.IsNullOrWhiteSpace(upc) ? DBNull.Value : upc);
        cmd.Parameters.AddWithValue("$asin", string.IsNullOrWhiteSpace(asin) ? DBNull.Value : asin);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return null;

        // Disc hashes live inside the JSON column; data volume is tiny (personal app), so scan in memory.
        foreach (var release in await GetAllAsync(ct))
        {
            if (release.FindDisc(contentHash) is not null)
                return release;
        }
        return null;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM releases WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Columns are read by name (see Read), so this order and the physical column order are both free to
    // change without corrupting reads — only the names must stay in sync with the schema.
    private const string Columns =
        "Id, MediaTitle, Year, Upc, Asin, RegionCode, Locale, ReleaseTitle, ReleaseSlug, ReleaseDate, " +
        "CoverUrl, Source, Identified, MediaFolder, CatalogDiscCount, Status, CreatedAt, UpdatedAt, DiscsJson, " +
        "MediaType, PromotedAt, TmdbId, IsBoxset, BoxsetContributionId, ReidentifiedAt, RipComplete, ContributionSkipped";

    // Read by column name (not ordinal): adding a column or reordering the SELECT list can no longer
    // silently shift every field and corrupt the mapping — a wrong/missing name throws instead.
    private static Release Read(SqliteDataReader r)
    {
        string? Str(string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetString(i); }
        int? Int(string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetInt32(i); }
        DateTimeOffset? Date(string col) => Str(col) is { } s ? DateTimeOffset.Parse(s) : null;

        var release = new Release
        {
            Id = Guid.Parse(Str("Id")!),
            MediaTitle = Str("MediaTitle"),
            Year = Int("Year"),
            Upc = Str("Upc"),
            Asin = Str("Asin"),
            RegionCode = Str("RegionCode"),
            Locale = Str("Locale"),
            ReleaseTitle = Str("ReleaseTitle"),
            ReleaseSlug = Str("ReleaseSlug"),
            ReleaseDate = Str("ReleaseDate"),
            CoverUrl = Str("CoverUrl"),
            Source = Str("Source") is { } src && Enum.TryParse<Core.Models.ReleaseSource>(src, out var parsedSrc)
                ? parsedSrc
                : null,
            Identified = Int("Identified") == 1,
            MediaFolder = Str("MediaFolder")!,
            CatalogDiscCount = Int("CatalogDiscCount"),
            Status = Enum.TryParse<ReleaseStatus>(Str("Status"), out var s) ? s : ReleaseStatus.Scanned,
            CreatedAt = Date("CreatedAt")!.Value,
            UpdatedAt = Date("UpdatedAt")!.Value,
            Discs = JsonSerializer.Deserialize<List<ReleaseDisc>>(Str("DiscsJson")!, JsonOptions) ?? [],
            MediaType = Str("MediaType"),
            PromotedAt = Date("PromotedAt"),
            TmdbId = Str("TmdbId"),
            IsBoxset = Int("IsBoxset") == 1,
            BoxsetContributionId = Str("BoxsetContributionId"),
            ReidentifiedAt = Date("ReidentifiedAt"),
            RipComplete = Int("RipComplete") == 1,
            ContributionSkipped = Int("ContributionSkipped") == 1,
        };
        // Status is fully derived from the discs (+ RipComplete). Recompute on read so releases stored under
        // older logic — e.g. a partly-ripped catalogued set frozen at "Ripping" — heal to the correct value
        // without a migration. Never persisted here; the next write records it.
        release.RecomputeStatus();
        return release;
    }

    private SqliteConnection Open() => new(_connectionString);
}
