namespace Riparr.Core.Models;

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
    /// <summary>Title runtime as reported by MakeMKV (e.g. "1:38:42") - shown on the rip status view.</summary>
    public string Duration { get; init; } = "";
    /// <summary>Human-readable title size as reported by MakeMKV (e.g. "24.1 GB").</summary>
    public string DisplaySize { get; init; } = "";

    /// <summary>Title size in bytes as reported by MakeMKV, used by the pre-rip disk-space check to sum
    /// the space in-progress rips will still consume. 0 when unknown.</summary>
    public long Size { get; init; }

    /// <summary>Exact MakeMKV selection string for this title's chosen tracks; <c>null</c> when the
    /// scan had no parsed track info (rip then uses MakeMKV's own defaults).</summary>
    public string? SelectionRule { get; init; }

    /// <summary>Human-readable "what's kept" line, e.g. <c>Audio: TrueHD 7.1 eng - Subs: eng (forced)</c>.</summary>
    public string TrackSummary { get; init; } = "";

    public RipJobStatus Status { get; set; } = RipJobStatus.Queued;
    public string? Error { get; set; }

    /// <summary>Where the finished file actually landed, set by the worker once the title completes. Can
    /// differ from <see cref="OutputFileName"/> when the name was taken and the file got a " (2)" suffix.</summary>
    public string? OutputPath { get; set; }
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

    /// <summary>Per-job staging folder MakeMKV rips into, so parallel jobs sharing one
    /// <see cref="OutputDirectory"/> (two discs of a release) can't grab each other's output.
    /// Dot-prefixed so Plex/Jellyfin ignore in-progress files.</summary>
    public string StagingDirectory => Path.Combine(OutputDirectory, $".riparr-{Id:N}");

    /// <summary>The persistent <c>Release</c> this rip belongs to, so the worker can write results back.</summary>
    public Guid? ReleaseId { get; init; }

    /// <summary>True when the release matched TheDiscDB (Track A) - for UI branding on the rip/done view.</summary>
    public bool Identified { get; init; }

    /// <summary>True for a "rip to identify" job (title-number filenames into a staging folder). Carried
    /// so a retry re-enqueues in the same mode instead of defaulting to a real-library rip.</summary>
    public bool IdentifyMode { get; init; }

    // Multi-disc release grouping: lets the UI tie discs of one release together instead of
    // showing each disc as a standalone job. Defaults below describe a plain single-disc rip.
    /// <summary>Stable grouping key shared by every disc of a release (the release's media folder).</summary>
    public string? ReleaseKey { get; init; }
    /// <summary>Human-readable release name shown in the group header.</summary>
    public string? ReleaseTitle { get; init; }
    /// <summary>1-based disc number within the release, or <c>null</c> when not matched to a disc.</summary>
    public int? DiscNumber { get; init; }
    /// <summary>Total discs in the release; <c>1</c> (or less) means a single-disc rip.</summary>
    public int DiscCount { get; init; } = 1;

    public RipJobStatus Status { get; set; } = RipJobStatus.Queued;
    public string? Error { get; set; }

    /// <summary>Latest progress snapshot for the title currently ripping.</summary>
    public RipProgress? Progress { get; set; }

    /// <summary>Ripping every title in one MakeMKV run (see <c>RipBatchPlanner</c>): progress is MakeMKV's
    /// whole-run percentage rather than titles finished.</summary>
    public bool OnePass { get; set; }

    /// <summary>Every title has been read and the disc ejected, while the job finishes uploading from a Riparr
    /// Agent: the drive is free for the next disc to be scanned and ripped while those uploads finish.</summary>
    public bool DiscReleased { get; set; }

    /// <summary>The job has the drive: queued or running, and not just finishing uploads after ejecting. A drive
    /// held by a job can't be scanned, ejected or given another rip; a released one can, and that rip starts at once.</summary>
    public bool HoldsDrive => Status is RipJobStatus.Queued or RipJobStatus.Running && !DiscReleased;

    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>When the worker started ripping (left the drive's queue); <c>null</c> while queued. The base for
    /// the status API's ETA and a finished rip's duration.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When the job reached a terminal status; <c>null</c> while queued/running. Lets the UI
    /// re-attach to a rip that finished while its Blazor circuit was disconnected.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    // Carried for the artwork written beside the MKVs + the release write-back (best-effort).
    public string? CoverUrl { get; init; }
    public DiscInfo? DiscInfo { get; init; }

    /// <summary>Per-job cancellation; the UI's Cancel button triggers this and the worker kills the rip.</summary>
    public CancellationTokenSource Cancellation { get; } = new();
}
