namespace Riparr.Core.Models;

/// <summary>
/// A flat, persisted snapshot of a finished rip job for the History view. A <see cref="RipJob"/> is a
/// live runtime object (it owns a <see cref="System.Threading.CancellationTokenSource"/> and a mutating
/// progress field), so history records this serializable projection instead of the job itself.
/// </summary>
public sealed record RipHistoryEntry(
    Guid Id,
    string DiscName,
    string OutputDirectory,
    RipJobStatus Status,
    int TitleCount,
    int CompletedTitleCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset RecordedAt,
    IReadOnlyList<RipHistoryTitle> Titles,
    // Multi-disc release grouping (defaults describe a single-disc rip / pre-migration rows).
    string? ReleaseKey = null,
    string? ReleaseTitle = null,
    int? DiscNumber = null,
    int DiscCount = 1);

/// <summary>One title within a <see cref="RipHistoryEntry"/>.</summary>
public sealed record RipHistoryTitle(int TitleIndex, string OutputFileName, RipJobStatus Status, string? Error);
