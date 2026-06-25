namespace Ripper.Core.Models;

/// <summary>Lifecycle state of a rip job or one of its titles.</summary>
public enum RipJobStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Canceled,
}

/// <summary>One selected title to rip within a job: source title index → output filename.</summary>
public sealed class RipJobTitle
{
    public required int TitleIndex { get; init; }
    public required string OutputFileName { get; init; }
    public string? SourceFile { get; init; }
    public RipJobStatus Status { get; set; } = RipJobStatus.Queued;
    public string? Error { get; set; }
}

/// <summary>
/// A queued rip of one disc's selected titles. Replaces the script's interactive
/// <c>while</c>/<c>Read-Host</c> loop with a queue/worker model (Phase 3).
/// </summary>
public sealed class RipJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public required int DriveIndex { get; init; }
    public required string DiscName { get; init; }
    public required string OutputDirectory { get; init; }
    public required IReadOnlyList<RipJobTitle> Titles { get; init; }

    public RipJobStatus Status { get; set; } = RipJobStatus.Queued;
    public string? Error { get; set; }

    /// <summary>Latest progress snapshot for the title currently ripping.</summary>
    public RipProgress? Progress { get; set; }

    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    // Carried for the metadata files written beside the MKVs (best-effort).
    public string? RawMakeMkvOutput { get; init; }
    public string? CoverUrl { get; init; }
    public DiscInfo? DiscInfo { get; init; }

    /// <summary>Per-job cancellation; the UI's Cancel button triggers this and the worker kills the rip.</summary>
    public CancellationTokenSource Cancellation { get; } = new();
}
