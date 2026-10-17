using Riparr.Core.Models;

namespace Riparr.Core.Status;

/// <summary>
/// Everything an outside observer (the Home Assistant integration) needs to show Riparr's state, as one
/// document: <c>GET /api/v1/status</c> returns it and the <c>/api/v1/events</c> stream pushes it as each
/// <c>status</c> event. Built by <see cref="StatusComposer"/>. Field names and enum values are an API
/// contract — the integration's enum sensors list them — so a change here is an API version bump.
/// </summary>
public sealed record RiparrStatus(
    string Version,
    StatusHealth Health,
    IReadOnlyList<StatusLibrary> Libraries,
    IReadOnlyList<StatusDrive> Drives,
    StatusQueue Queue,
    StatusLastRip? LastRip,
    StatusReleaseCounts Releases)
{
    /// <summary>The API contract's version: bumped when a field or enum value changes meaning or goes away, so
    /// the integration can tell an incompatible Riparr from a newer one. (<see cref="Version"/> is the app's
    /// build version, which Riparr doesn't set yet.)</summary>
    public const int CurrentApiVersion = 1;

    public int ApiVersion => CurrentApiVersion;
}

/// <summary>Whether the host can scan and rip: MakeMKV installed and at least one drive seen.</summary>
public sealed record StatusHealth(bool MakeMkv, bool DriveAccess)
{
    public bool Healthy => MakeMkv && DriveAccess;
}

/// <summary>Free space on one library root's volume. <see cref="Low"/> uses
/// <c>Output:MinFreeSpaceGb</c>, so it's never true while that floor is 0.</summary>
public sealed record StatusLibrary(string Name, string Path, long? FreeBytes, long MinFreeBytes)
{
    public bool Low => MinFreeBytes > 0 && FreeBytes is long free && free < MinFreeBytes;
}

/// <summary>One optical drive and the disc in it. <see cref="Job"/> is the drive's queued or running rip.</summary>
public sealed record StatusDrive(
    int Index,
    string Name,
    DriveDiscState State,
    string? DiscLabel,
    bool Identified,
    string? MatchedBy,
    string? Error,
    StatusJob? Job);

/// <summary>A queued or running rip. <see cref="Percent"/> and <see cref="EtaSeconds"/> come from
/// <see cref="RipJobProgress"/>.</summary>
public sealed record StatusJob(
    Guid Id,
    RipJobStatus Status,
    string Release,
    int? Disc,
    int DiscCount,
    int TitlesDone,
    int TitlesTotal,
    int Percent,
    string? CurrentOp,
    DateTimeOffset? StartedAt,
    int? EtaSeconds);

public sealed record StatusQueue(int Queued, int Running);

/// <summary>The most recently finished rip (completed, failed or canceled).</summary>
public sealed record StatusLastRip(
    Guid Id,
    string Release,
    int? Disc,
    RipJobStatus Status,
    DateTimeOffset CompletedAt,
    string? CoverUrl,
    string? Error);

/// <summary>Ripped releases waiting on the user, by what they're waiting for (see <see cref="ReleaseAttention"/>).</summary>
public sealed record StatusReleaseCounts(int NeedsNaming, int NeedsDetails, int ReadyToSubmit, int ReadyToPromote);
