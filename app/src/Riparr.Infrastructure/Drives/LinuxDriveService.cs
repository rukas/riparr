using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Linux optical-drive service (the Docker/Unraid runtime). Enumerates <c>/dev/sr*</c> nodes ordered
/// numerically so the index matches MakeMKV's <c>disc:N</c>, reads the disc's mounted
/// <c>BDMV/STREAM</c> / <c>VIDEO_TS</c> tree for hashing (mount point resolved from
/// <c>/proc/mounts</c>), and ejects via the <c>CDROMEJECT</c> ioctl, falling back to the
/// <c>eject</c> command. The Windows counterpart is <see cref="WindowsDriveService"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxDriveService : IDriveService
{
    public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
        Task.FromResult(ListDrives());

    public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
        Task.FromResult(ReadDiscStructure(driveIndex));

    public Task EjectAsync(int driveIndex, CancellationToken ct = default)
    {
        var drives = ListDrives();
        if (driveIndex >= 0 && driveIndex < drives.Count) Eject(drives[driveIndex].Name);
        return Task.CompletedTask;
    }

    private static IReadOnlyList<OpticalDrive> ListDrives()
    {
        if (!Directory.Exists("/dev")) return [];

        var nodes = new List<(int Number, string Path)>();
        foreach (var entry in Directory.EnumerateFileSystemEntries("/dev"))
        {
            var name = Path.GetFileName(entry);
            var match = SrNodeRegex().Match(name);
            if (match.Success) nodes.Add((int.Parse(match.Groups[1].Value), entry));
        }

        var sorted = nodes
            .OrderBy(n => n.Number)
            .Select(n =>
            {
                var node = Path.GetFileName(n.Path);
                var model = ReadDeviceAttribute(node, "model");
                var serial = ReadUnitSerial(node);
                var byId = FindByIdName(n.Path);
                var hardware = new DriveHardwareInfo(
                    ReadDeviceAttribute(node, "vendor"), model, ReadDeviceAttribute(node, "rev"), serial,
                    Connection: DriveHardwareId.LinuxConnection(ResolveSysfsPath(node)),
                    DevicePath: byId is null ? null : "/dev/disk/by-id/" + byId);
                return (n.Path, Model: model, Hardware: hardware,
                    Id: new DriveHardwareId.Source(model, serial, DriveHardwareId.ByIdPath(byId)));
            })
            .ToList();
        var sources = sorted.Select(d => d.Id).ToList();
        var ids = DriveHardwareId.Assign(sources);
        var shared = DriveHardwareId.SharedSerials(sources);
        return sorted
            .Select((d, i) => new OpticalDrive(i, d.Path, d.Model, HasMedia(d.Path), HardwareId: ids[i],
                Hardware: d.Hardware with { SerialShared = shared[i] }))
            .ToList();
    }

    // The drive's own serial from SCSI VPD page 0x80, when the kernel exposes it. sysfs is visible inside
    // the container, so this works under Docker where /dev/disk/by-id usually isn't mapped.
    private static string? ReadUnitSerial(string node)
    {
        try
        {
            var path = $"/sys/block/{node}/device/vpd_pg80";
            return File.Exists(path) ? DriveHardwareId.ParseVpdUnitSerial(File.ReadAllBytes(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    // udev's persistent name for the node (e.g. "ata-HL-DT-ST_BD-RE_WH16NS40_K9OF..." or a USB path),
    // preferring the ata-/usb- names, which carry the model and serial, over wwn-/path-style ones.
    private static string? FindByIdName(string device)
    {
        const string dir = "/dev/disk/by-id";
        try
        {
            if (!Directory.Exists(dir)) return null;
            var full = Path.GetFullPath(device);
            return Directory.EnumerateFileSystemEntries(dir)
                .Where(link =>
                {
                    var target = new FileInfo(link).ResolveLinkTarget(returnFinalTarget: true);
                    return target is not null && string.Equals(target.FullName, full, StringComparison.Ordinal);
                })
                .Select(Path.GetFileName)
                .OrderBy(name => name!.StartsWith("ata-") || name.StartsWith("usb-") || name.StartsWith("scsi-") ? 0 : 1)
                .ThenBy(name => name, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    // Cheap media-presence probe: CDROM_DRIVE_STATUS returns CDS_DISC_OK only when a disc is loaded
    // and ready. O_NONBLOCK keeps the open from blocking on an empty/spinning-up drive. When the
    // ioctl is unavailable (permissions, exotic device) fall back to "is it mounted".
    private static bool HasMedia(string device)
    {
        var fd = open(device, O_RDONLY | O_NONBLOCK);
        if (fd >= 0)
        {
            try
            {
                var status = ioctl(fd, CDROM_DRIVE_STATUS, CDSL_CURRENT);
                if (status >= 0) return status == CDS_DISC_OK;
            }
            finally
            {
                close(fd);
            }
        }

        try
        {
            return LinuxMountTable.FindMountPoint(File.ReadAllText("/proc/mounts"), device) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static DiscStructure? ReadDiscStructure(int driveIndex)
    {
        var drives = ListDrives();
        if (driveIndex < 0 || driveIndex >= drives.Count) return null;

        var device = drives[driveIndex].Name;
        string mounts;
        try { mounts = File.ReadAllText("/proc/mounts"); }
        catch { return null; }

        var mountPoint = LinuxMountTable.FindMountPoint(mounts, device);
        return mountPoint is null ? null : DiscStructureReader.ReadFromRoot(mountPoint);
    }

    // Best-effort SCSI inquiry field from sysfs: vendor ("PIONEER"), model ("BD-RW BDR-212M"), rev ("1.01").
    private static string? ReadDeviceAttribute(string node, string attribute)
    {
        try
        {
            var path = $"/sys/block/{node}/device/{attribute}";
            return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } value ? value : null;
        }
        catch
        {
            return null;
        }
    }

    // Where the node sits in the device tree (/sys/block/srN links into /sys/devices/…), which says
    // whether it hangs off a USB or an ATA controller.
    private static string? ResolveSysfsPath(string node)
    {
        try
        {
            return new DirectoryInfo($"/sys/block/{node}").ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static void Eject(string device)
    {
        var fd = open(device, O_RDONLY | O_NONBLOCK);
        if (fd >= 0)
        {
            try
            {
                if (ioctl(fd, CDROMEJECT, 0) == 0) return;
            }
            finally
            {
                close(fd);
            }
        }

        // ioctl unavailable (e.g. permissions) — fall back to the eject(1) command if present.
        EjectViaCommand(device);
    }

    private static void EjectViaCommand(string device)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "eject",
                ArgumentList = { device },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            });
            proc?.WaitForExit(5000);
        }
        catch
        {
            // best effort — eject is non-critical, matching the Windows service's silent failure.
        }
    }

    [GeneratedRegex(@"^sr(\d+)$")]
    private static partial Regex SrNodeRegex();

    private const int O_RDONLY = 0x0000;
    private const int O_NONBLOCK = 0x0800;
    private const uint CDROMEJECT = 0x5309;
    private const uint CDROM_DRIVE_STATUS = 0x5326;
    private const int CDSL_CURRENT = int.MaxValue;
    private const int CDS_DISC_OK = 4;

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPStr)] string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request, int arg);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
