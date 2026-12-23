namespace Riparr.Core.Models;

/// <summary>
/// An optical drive available to the host. <see cref="Index"/> is the position in the
/// platform-sorted drive list (the value MakeMKV addresses as <c>disc:N</c>); <see cref="Name"/> is
/// a human-facing identifier (a Windows drive letter like <c>D:</c> or a Linux node like
/// <c>/dev/sr0</c>). <see cref="HasMedia"/> is the platform's cheap "is a disc loaded" probe
/// (CIM <c>MediaLoaded</c> on Windows, the <c>CDROM_DRIVE_STATUS</c> ioctl on Linux) - it drives
/// insertion detection without spinning the disc up for a read. <see cref="Responding"/> is false when
/// the drive didn't answer in time (stuck on a disc it can't read); <see cref="HasMedia"/> is then the
/// last known value. <see cref="HardwareId"/> identifies the physical drive across reboots, replugs and
/// drive-letter changes (model + serial where the drive reports one), so a user's alias for it sticks;
/// null when the platform couldn't read one. <see cref="Hardware"/> is the rest of what the platform
/// reports about the drive (make, firmware, serial, connection), shown in the drive dialog.
/// <para>
/// <see cref="Source"/> is the machine the drive is in: <see cref="LocalSource"/> for this server's own
/// drives, else the id of the Riparr Agent reporting it, with <see cref="SourceName"/> its display name
/// ("Laptop"). <see cref="Offline"/> marks an agent drive whose agent isn't connected: it stays on the board
/// (and keeps its number) but nothing can be done with it. <see cref="Disconnected"/> marks a drive its machine no
/// longer has: it was unplugged or switched off, and stays on the board the same way. A platform drive
/// service leaves these at their defaults; the drive router fills them in.
/// </para>
/// </summary>
public sealed record OpticalDrive(
    int Index, string Name, string? Description = null, bool HasMedia = false, bool Responding = true,
    string? HardwareId = null, DriveHardwareInfo? Hardware = null,
    string Source = OpticalDrive.LocalSource, string? SourceName = null, bool Offline = false,
    bool Disconnected = false)
{
    /// <summary>The <see cref="Source"/> of this server's own drives.</summary>
    public const string LocalSource = "local";

    /// <summary>True for a drive in this server rather than on an agent.</summary>
    public bool IsLocal => Source == LocalSource;
}
