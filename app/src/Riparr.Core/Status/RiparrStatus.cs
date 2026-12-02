using Riparr.Core.Models;

namespace Riparr.Core.Status;

/// <summary>
/// Everything an outside observer (the Home Assistant integration) needs to show Riparr's state, as one
/// document: <c>GET /api/v1/status</c> returns it and the <c>/api/v1/events</c> stream pushes it as each
/// <c>status</c> event. Built by <see cref="StatusComposer"/>. Field names and enum values are an API
/// contract - the integration's enum sensors list them - so a change here is an API version bump.
/// </summary>
public sealed record RiparrStatus(
    string Version,
    StatusHealth Health,
    IReadOnlyList<StatusLibrary> Libraries,
    IReadOnlyList<StatusDrive> Drives,
    StatusQueue Queue,
    StatusLastRip? LastRip,
    StatusReleaseCounts Releases,
    IReadOnlyList<StatusTask> Tasks)
{
    /// <summary>The API contract's version: bumped when a field or enum value changes meaning or goes away, so
    /// the integration can tell an incompatible Riparr from a newer one. (<see cref="Version"/> is the app's
    /// build version, which Riparr doesn't set yet.)</summary>
    public const int CurrentApiVersion = 1;

    public int ApiVersion => CurrentApiVersion;

    /// <summary>Drive states that mean Riparr is reading a disc.</summary>
    public static readonly IReadOnlySet<DriveDiscState> BusyDriveStates =
        new HashSet<DriveDiscState> { DriveDiscState.Reading, DriveDiscState.Scanning, DriveDiscState.Ripping };

    /// <summary>Something would be cut short by a restart: a rip queued or running, a drive reading or
    /// scanning a disc, or background work on a release (a promote mid-copy would leave a partial file).</summary>
    public bool Busy => Queue.Queued > 0 || Queue.Running > 0 || Tasks.Count > 0
                        || Drives.Any(d => BusyDriveStates.Contains(d.State));
}

/// <summary>Background work running on a release: <see cref="Kind"/> is <c>ai_identify</c>,
/// <c>contact_sheets</c>, <c>episode_split</c> or <c>promote</c>; <see cref="Progress"/> is what it's doing now.
/// The byte fields are set for work that measures itself in bytes (a promote copying to the library):
/// <see cref="Percent"/> is of the whole task, <see cref="BytesPerSecond"/> and <see cref="EtaSeconds"/> are
/// null until there's a rate to go on. Null for everything else.</summary>
public sealed record StatusTask(
    Guid ReleaseId,
    string? Release,
    string Kind,
    string? Progress,
    int? Percent = null,
    long? BytesDone = null,
    long? BytesTotal = null,
    long? BytesPerSecond = null,
    int? EtaSeconds = null);

/// <summary>How far a byte-measured task has got (see <see cref="StatusTask"/>).</summary>
public sealed record StatusTaskBytes(int Percent, long BytesDone, long BytesTotal, long? BytesPerSecond, int? EtaSeconds);

/// <summary>Whether the host can scan and rip: MakeMKV installed and at least one drive seen.
/// <see cref="MakeMkvInstall"/> is the Docker image's last MakeMKV install (null outside Docker).</summary>
public sealed record StatusHealth(bool MakeMkv, bool DriveAccess, StatusMakeMkvInstall? MakeMkvInstall = null)
{
    public bool Healthy => MakeMkv && DriveAccess;
}

/// <summary>What the Docker image did about MakeMKV on its last start that changed something (see
/// <see cref="MakeMkvInstallStatus"/>): <see cref="Result"/> is <c>installed</c>, <c>updated</c>, <c>unchanged</c>
/// or <c>failed</c>; <see cref="Installed"/> is the version running now, which after a failure is the earlier one;
/// <see cref="Verified"/> is <c>pinned</c>, <c>published</c>, <c>none</c> or null.</summary>
public sealed record StatusMakeMkvInstall(
    string Result,
    string? Requested,
    string? Installed,
    string? Previous,
    string? Verified,
    string? Message,
    DateTimeOffset? At)
{
    public static StatusMakeMkvInstall? From(MakeMkvInstallStatus? s) =>
        s is null ? null : new(s.Result, s.Requested, s.Installed, s.Previous, s.Verified, s.Message, s.At);
}

/// <summary>Free space on one output root's volume: the movie and TV libraries, and the identify staging folder
/// unmatched discs rip into. <see cref="Low"/> uses <c>Output:MinFreeSpaceGb</c>, so it's never true while that
/// floor is 0. <see cref="UsedBytes"/> is how much the folder holds, reported for staging only (rips waiting to
/// be named and promoted); adding up a whole library, often on a NAS, every minute would be too slow.</summary>
public sealed record StatusLibrary(string Name, string Path, long? FreeBytes, long MinFreeBytes, long? UsedBytes = null)
{
    public bool Low => MinFreeBytes > 0 && FreeBytes is long free && free < MinFreeBytes;
}

/// <summary>One optical drive and the disc in it. <see cref="Job"/> is the drive's queued or running rip.
/// <see cref="Name"/> is the platform name (drive letter or device node), which can change when drives are
/// replugged; <see cref="HardwareId"/> doesn't, so clients key a drive by it when it's there.
/// <see cref="Alias"/> is the user's name for the drive, and <see cref="DisplayName"/> is that or the platform name.</summary>
public sealed record StatusDrive(
    int Index,
    string Name,
    DriveDiscState State,
    string? DiscLabel,
    bool Identified,
    string? MatchedBy,
    string? Error,
    StatusJob? Job,
    string? HardwareId = null,
    string? Alias = null,
    StatusDriveHardware? Hardware = null,
    string Source = OpticalDrive.LocalSource,
    string? SourceName = null)
{
    public string DisplayName => Alias ?? Name;
}

/// <summary>What the drive reports about itself. <see cref="Serial"/> is left out when several drives share it
/// (some USB enclosures report the bridge chip's serial, not the drive's).</summary>
public sealed record StatusDriveHardware(string? Vendor, string? Model, string? Firmware, string? Serial, string? Connection);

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
    int? EtaSeconds,
    bool DiscReleased = false);

/// <summary>Rips waiting and running. <see cref="Paused"/>: waiting rips are held and won't start until the
/// queue is resumed; running ones carry on.</summary>
public sealed record StatusQueue(int Queued, int Running, bool Paused = false);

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
