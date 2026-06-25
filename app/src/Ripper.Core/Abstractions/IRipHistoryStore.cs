using Ripper.Core.Models;

namespace Ripper.Core.Abstractions;

/// <summary>
/// Persists finished rip jobs so history survives an app restart (the in-memory
/// <c>IRipJobStore</c> only holds live/recent jobs for the current process). Backed by SQLite.
/// </summary>
public interface IRipHistoryStore
{
    /// <summary>Record (or replace, by job id) a job's snapshot. Best-effort; called when a job ends.</summary>
    Task RecordAsync(RipJob job, CancellationToken ct = default);

    /// <summary>Most-recent-first history, capped at <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<RipHistoryEntry>> GetRecentAsync(int limit = 200, CancellationToken ct = default);
}
