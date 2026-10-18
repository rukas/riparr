namespace Riparr.Core.Models;

/// <summary>
/// What the platform says about an optical drive's hardware, for the drive dialog. Every field is
/// best-effort and null when the platform didn't report it. <see cref="SerialShared"/> marks a serial
/// that another drive reports too — USB enclosures often report the bridge chip's serial, not the drive's.
/// <see cref="DevicePath"/> is the platform's persistent device path (Windows PnP device id, Linux
/// <c>/dev/disk/by-id</c> link).
/// </summary>
public sealed record DriveHardwareInfo(
    string? Vendor = null,
    string? Model = null,
    string? Firmware = null,
    string? Serial = null,
    bool SerialShared = false,
    string? Connection = null,
    string? DevicePath = null);
