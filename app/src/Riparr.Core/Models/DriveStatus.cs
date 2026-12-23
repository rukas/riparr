using Riparr.Core.Parsing;

namespace Riparr.Core.Models;

/// <summary>Where a drive's inserted disc is in the detect → identify → scan pipeline.</summary>
public enum DriveDiscState
{
    /// <summary>No disc in the drive.</summary>
    NoDisc,

    /// <summary>A disc was just detected; reading its structure and looking it up in TheDiscDB.</summary>
    Reading,

    /// <summary>Disc detected (and identified when possible) but not scanned - auto-scan is off.</summary>
    Detected,

    /// <summary>The full MakeMKV title scan is running.</summary>
    Scanning,

    /// <summary>The scan finished; a <see cref="ScanResult"/> is ready to review and rip.</summary>
    Scanned,

    /// <summary>The scan failed (unreadable disc, MakeMKV error) - retryable.</summary>
    ScanFailed,

    /// <summary>The drive has a queued or running rip job.</summary>
    Ripping,

    /// <summary>The drive isn't answering: Windows is stuck waiting on it, usually on a disc it can't read.</summary>
    NotResponding,

    /// <summary>The drive is on a Riparr Agent that isn't connected. It keeps its place (and number) on the board.</summary>
    Offline,

    /// <summary>The drive was unplugged or switched off. It keeps its place (and number) on the board.</summary>
    Disconnected,
}

/// <summary>
/// A drive's slot on the scan page's drive board: the physical drive plus the state of the disc
/// pipeline the insertion monitor is running for it. <see cref="MatchLabel"/> is the fast
/// content-hash identification ("Title (Year)") available seconds after insertion, while the full
/// scan (<see cref="Scan"/>) may still be minutes away. <see cref="MatchedByUpc"/> marks a scan that
/// was identified from a typed UPC rather than the disc hash, so the board keeps the UPC box editable.
/// <see cref="Alias"/> is the user's name for the drive, keyed by its <see cref="HardwareId"/>.
/// <see cref="Source"/>/<see cref="SourceName"/> say which machine the drive is in (see
/// <see cref="OpticalDrive.Source"/>).
/// </summary>
public sealed record DriveStatus(
    int Index,
    string Name,
    string? Description,
    DriveDiscState State,
    string? MatchLabel = null,
    ScanResult? Scan = null,
    string? Error = null,
    bool MatchedByUpc = false,
    // Identified by accepting the scan's MatchSuggestion (its title layout), rather than its hash or a UPC.
    bool MatchedBySuggestion = false,
    string? HardwareId = null,
    string? Alias = null,
    DriveHardwareInfo? Hardware = null,
    string Source = OpticalDrive.LocalSource,
    string? SourceName = null,
    // Why a scan found no titles, when that's what failed (Error is its message).
    DiscScanFailure? ScanFailure = null)
{
    /// <summary>True for a drive in this server rather than on an agent.</summary>
    public bool IsLocal => Source == OpticalDrive.LocalSource;

    /// <summary>False while the drive can't be reached at all: unplugged, or its agent isn't connected.</summary>
    public bool Reachable => State is not (DriveDiscState.Offline or DriveDiscState.Disconnected);

    /// <summary>The alias when one is set, otherwise the platform name (drive letter or device node).</summary>
    public string DisplayName => Alias ?? Name;
}
