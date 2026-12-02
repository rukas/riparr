using Riparr.Core.Releases;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Persists <see cref="Release"/> aggregates - the single system of record for scanned/ripped/contributed
/// discs. Backed by SQLite (one row per release; identity as columns for cheap UPC/ASIN lookups, discs +
/// titles as a JSON column). A release is keyed by its id and can be looked up by release identifiers or a
/// disc content hash so a re-inserted disc of a set resolves back to the release it belongs to.
/// </summary>
public interface IReleaseStore
{
    /// <summary>Insert or replace a release (by id). Use only for <em>creating</em> a brand-new release;
    /// mutate an existing one with <see cref="UpdateAsync"/> so a stale in-memory copy can't clobber
    /// writes made by another owner (e.g. the rip worker).</summary>
    Task UpsertAsync(Release release, CancellationToken ct = default);

    /// <summary>Atomically re-read the release, apply <paramref name="mutate"/>, and persist.
    /// Returns the updated aggregate, or null if the id doesn't exist. Serialized so concurrent owners
    /// (SessionState, the rip worker, the Contributions page) each apply their intent onto the freshest
    /// copy instead of a last-writer-wins whole-row overwrite.</summary>
    Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default);

    /// <summary>All releases, most-recently-updated first.</summary>
    Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default);

    /// <summary>A single release by id, or <c>null</c>.</summary>
    Task<Release?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>The newest release matching the UPC or ASIN, or <c>null</c> (for joining the next disc of a set).</summary>
    Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default);

    /// <summary>The newest release that already contains a disc with this content hash, or <c>null</c>.</summary>
    Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default);

    /// <summary>Delete a release by id (no-op if it doesn't exist).</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
