using System.Text;
using System.Text.RegularExpressions;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Builds <see cref="Core.Models.OpticalDrive.HardwareId"/>: a name for the physical drive that survives
/// drive-letter / device-node changes. The preferred form is <c>model#serial</c> (the drive's own serial
/// number, so it follows the drive between ports); without a serial it falls back to the platform's
/// persistent device path (<c>pnp:…</c> on Windows, <c>by-id:…</c> on Linux), which stays put as long as
/// the drive stays on the same port.
/// <para>
/// USB enclosures often report the bridge chip's serial rather than the drive's, and cheap bridges share
/// one serial across units - so two identical drives in identical enclosures can come out the same.
/// <see cref="Assign"/> catches that: drives whose <c>model#serial</c> collides use their device path.
/// </para>
/// </summary>
public static partial class DriveHardwareId
{
    /// <summary>What one drive offers to identify it by.</summary>
    /// <param name="Model">Model / caption.</param>
    /// <param name="Serial">The serial the drive (or its USB bridge) reports.</param>
    /// <param name="DevicePath">The platform's persistent device path, already prefixed (<c>pnp:</c>/<c>by-id:</c>).</param>
    public sealed record Source(string? Model, string? Serial, string? DevicePath);

    /// <summary>Hardware ids for every drive in one listing, in order; null where a drive offers nothing.</summary>
    public static IReadOnlyList<string?> Assign(IReadOnlyList<Source> drives)
    {
        var preferred = drives.Select(d => FromSerial(d.Model, d.Serial)).ToList();
        var taken = preferred.Where(id => id is not null)
            .GroupBy(id => id!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return drives
            .Select((d, i) => preferred[i] is { } id && !taken.Contains(id) ? id : Clean(d.DevicePath) ?? preferred[i])
            .ToList();
    }

    /// <summary>Which drives report a serial that another drive in the listing reports too.</summary>
    public static IReadOnlyList<bool> SharedSerials(IReadOnlyList<Source> drives)
    {
        var serials = drives.Select(d => Clean(d.Serial)).ToList();
        return serials
            .Select(serial => serial is not null && serials.Count(s => string.Equals(s, serial, StringComparison.OrdinalIgnoreCase)) > 1)
            .ToList();
    }

    /// <summary>
    /// The bus, vendor, product and firmware revision encoded in a Windows PnP device id, e.g.
    /// <c>USBSTOR\CDROM&amp;VEN_PIONEER&amp;PROD_BD-RW___BDR-S13U&amp;REV_1.03\…</c> → USB, PIONEER,
    /// BD-RW BDR-S13U, 1.03. The vendor/product strings are the drive's own SCSI inquiry data (a USB
    /// bridge passes it through), padded with underscores.
    /// </summary>
    public static (string? Connection, string? Vendor, string? Product, string? Revision) ParsePnpDeviceId(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId)) return default;
        var parts = pnpDeviceId.Split('\\');
        var connection = parts[0].ToUpperInvariant() switch
        {
            "USBSTOR" or "USB" => "USB",
            "SCSI" => "SATA / SCSI",
            "IDE" => "IDE / ATA",
            "" => null,
            var other => other,
        };
        string? vendor = null, product = null, revision = null;
        if (parts.Length > 1)
        {
            foreach (var field in parts[1].Split('&'))
            {
                if (field.StartsWith("VEN_", StringComparison.OrdinalIgnoreCase)) vendor = Clean(field[4..].Replace('_', ' '));
                else if (field.StartsWith("PROD_", StringComparison.OrdinalIgnoreCase)) product = Clean(field[5..].Replace('_', ' '));
                else if (field.StartsWith("REV_", StringComparison.OrdinalIgnoreCase)) revision = Clean(field[4..].Replace('_', ' '));
            }
        }
        return (connection, vendor, product, revision);
    }

    /// <summary>How a Linux drive is attached, from its resolved sysfs device path
    /// (<c>/sys/devices/…/usb2/…/block/sr0</c> → USB, <c>…/ata3/…</c> → SATA).</summary>
    public static string? LinuxConnection(string? sysfsPath)
    {
        if (string.IsNullOrEmpty(sysfsPath)) return null;
        var segments = sysfsPath.Split('/');
        if (segments.Any(s => s.StartsWith("usb", StringComparison.Ordinal))) return "USB";
        if (segments.Any(s => s.StartsWith("ata", StringComparison.Ordinal))) return "SATA";
        return null;
    }

    /// <summary>Windows' device-path fallback from <c>Win32_CDROMDrive.PNPDeviceID</c>.</summary>
    public static string? PnpPath(string? pnpDeviceId) => Clean(pnpDeviceId) is { } p ? "pnp:" + p : null;

    /// <summary>Linux's device-path fallback from the node's <c>/dev/disk/by-id</c> link name.</summary>
    public static string? ByIdPath(string? byIdName) => Clean(byIdName) is { } p ? "by-id:" + p : null;

    private static string? FromSerial(string? model, string? serial)
    {
        serial = Clean(serial);
        if (serial is null) return null;
        model = Clean(model);
        return model is null ? serial : $"{model}#{serial}";
    }

    // Trimmed with inner whitespace runs collapsed (CIM pads captions: "BD-RW   BDR-S13U"); null if blank.
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Whitespace().Replace(value.Trim(), " ");
    }

    /// <summary>
    /// The unit serial number out of a SCSI VPD page 0x80 (<c>/sys/block/srN/device/vpd_pg80</c>):
    /// a 4-byte header (device type, page code, 2-byte big-endian length) followed by ASCII, often
    /// space-padded. Null when the page is malformed or the serial is blank.
    /// </summary>
    public static string? ParseVpdUnitSerial(ReadOnlySpan<byte> page)
    {
        if (page.Length < 4 || page[1] != 0x80) return null;
        var length = Math.Min((page[2] << 8) | page[3], page.Length - 4);
        var serial = Encoding.ASCII.GetString(page.Slice(4, length)).Trim('\0', ' ');
        return serial.Length == 0 ? null : serial;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
