using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Ripper.Core.Abstractions;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Drives;

/// <summary>
/// Windows optical-drive service. Ports the CIM enumeration and disc-structure reads from
/// Rip-Disc.ps1: <c>Win32_CDROMDrive</c> sorted by drive letter (so the index matches MakeMKV's
/// <c>disc:N</c>), <c>BDMV/STREAM/*.m2ts</c> or <c>VIDEO_TS/*.VOB</c> for hashing, and eject via
/// <c>IOCTL_STORAGE_EJECT_MEDIA</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDriveService : IDriveService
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
        var found = new List<(string Letter, string Caption)>();
        using var searcher = new ManagementObjectSearcher("SELECT Drive, Caption FROM Win32_CDROMDrive");
        foreach (var o in searcher.Get())
        {
            using var mo = (ManagementObject)o;
            if (mo["Drive"] is not string letter || string.IsNullOrEmpty(letter)) continue;
            found.Add((letter, mo["Caption"] as string ?? ""));
        }

        return found
            .OrderBy(d => d.Letter, StringComparer.OrdinalIgnoreCase)
            .Select((d, i) => new OpticalDrive(i, d.Letter, d.Caption))
            .ToList();
    }

    private static DiscStructure? ReadDiscStructure(int driveIndex)
    {
        var drives = ListDrives();
        if (driveIndex < 0 || driveIndex >= drives.Count) return null;

        // Drive letter comes back as "D:"; root it so Path.Combine doesn't treat it as drive-relative.
        var letter = drives[driveIndex].Name;
        var root = letter.EndsWith(':') ? letter + Path.DirectorySeparatorChar : letter;

        var bdmvStream = Path.Combine(root, "BDMV", "STREAM");
        if (Directory.Exists(bdmvStream))
        {
            var files = EnumerateDiscFiles(bdmvStream, "*.m2ts");
            if (files.Count > 0) return new DiscStructure(DiscMediaType.BluRay, files);
        }

        var videoTs = Path.Combine(root, "VIDEO_TS");
        if (Directory.Exists(videoTs))
        {
            var files = EnumerateDiscFiles(videoTs, "*.VOB");
            if (files.Count > 0) return new DiscStructure(DiscMediaType.Dvd, files);
        }

        return null;
    }

    private static List<DiscFile> EnumerateDiscFiles(string dir, string pattern) =>
        [.. new DirectoryInfo(dir).GetFiles(pattern)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new DiscFile(f.Name, f.Length))];

    private static void Eject(string driveLetter)
    {
        using var handle = CreateFile(
            $@"\\.\{driveLetter}", GenericRead, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return;
        DeviceIoControl(handle, IoctlStorageEjectMedia, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlStorageEjectMedia = 0x2D4808;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
