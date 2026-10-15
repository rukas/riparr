namespace Riparr.Core.Promotion;

/// <summary>One planned title move: identify-staging file → library-layout path.</summary>
/// <param name="SourcePath">Absolute source path (the title's recorded <c>OutputPath</c> in staging).</param>
/// <param name="RelativePath">Library-relative path, forward-slash separated (e.g.
/// <c>Season 01/Show - S01E01 - Name.mkv</c>), already deduped within the plan. On-disk collisions are the
/// executor's job.</param>
/// <param name="DestinationPath">Absolute destination: <see cref="PromotionPlan.DestinationDirectory"/> +
/// <paramref name="RelativePath"/>.</param>
/// <param name="SourceMissing">The source file is gone from disk — the executor skips it and reports;
/// not a blocker.</param>
/// <param name="PartNumber">For a title split into episodes, which part's file this is; null for a whole title.</param>
public sealed record PromotionMove(
    int DiscNumber,
    int TitleIndex,
    string SourcePath,
    string RelativePath,
    string DestinationPath,
    bool SourceMissing,
    int? PartNumber = null);

/// <summary>
/// The full move plan for promoting a release's identify rips into the media library, computed by
/// <see cref="PromotionPlanner"/>. Pure data — executing it (and re-checking the file system) is
/// <c>PromotionService</c>'s job.
/// </summary>
public sealed class PromotionPlan
{
    /// <summary>The library folder name (e.g. <c>Movie (Year)</c>), recomputed from the user-corrected
    /// title/year/type — not the stale volume-label guess stored at scan time.</summary>
    public required string MediaFolderName { get; init; }

    /// <summary>Absolute destination folder: <c>{movie-or-TV library root}/{MediaFolderName}</c> — or
    /// the library root itself for a box set, whose per-movie folders ride in the moves' relative paths.</summary>
    public required string DestinationDirectory { get; init; }

    /// <summary>Box set: moves fan out into per-movie folders under the root (so e.g. cover art has
    /// no single release folder to land in).</summary>
    public bool IsBoxset { get; init; }

    public required IReadOnlyList<PromotionMove> Moves { get; init; }

    /// <summary>Excluded titles' leftover staged .mkv files, deleted after a fully successful promote.</summary>
    public required IReadOnlyList<string> CleanupFiles { get; init; }

    /// <summary>Staging directories to delete when empty after the moves, deepest-first. Every entry is
    /// guaranteed to be inside the identify staging area — never library content.</summary>
    public required IReadOnlyList<string> StagingDirectories { get; init; }

    /// <summary>Human-readable blockers (unnamed titles, missing season/episode, …); empty when promotable.</summary>
    public required IReadOnlyList<string> Problems { get; init; }

    public bool CanPromote => Problems.Count == 0 && Moves.Count > 0;
}
