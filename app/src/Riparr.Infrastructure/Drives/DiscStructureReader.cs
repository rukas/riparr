using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// Reads a mounted disc's media files for content hashing, given the filesystem root the disc is
/// mounted at. Shared by <see cref="WindowsDriveService"/> (root = drive letter) and
/// <see cref="LinuxDriveService"/> (root = the device's mount point). Mirrors the PS script's
/// <c>BDMV/STREAM/*.m2ts</c> (Blu-ray) → <c>VIDEO_TS/*.VOB</c> (DVD) probe order.
/// </summary>
public static class DiscStructureReader
{
    /// <summary>
    /// Probe <paramref name="root"/> for a recognized disc layout and gather its media files,
    /// or <c>null</c> if neither a Blu-ray nor a DVD structure is present.
    /// </summary>
    public static DiscStructure? ReadFromRoot(string root)
    {
        if (string.IsNullOrEmpty(root)) return null;

        var bdmvStream = Path.Combine(root, "BDMV", "STREAM");
        if (Directory.Exists(bdmvStream))
        {
            var files = EnumerateDiscFiles(bdmvStream, ".m2ts");
            if (files.Count > 0)
            {
                var type = IsUhd(Path.Combine(root, "BDMV")) ? DiscMediaType.UhdBluRay : DiscMediaType.BluRay;
                return new DiscStructure(type, files);
            }
        }

        var videoTs = Path.Combine(root, "VIDEO_TS");
        if (Directory.Exists(videoTs))
        {
            var files = EnumerateDiscFiles(videoTs, ".VOB");
            if (files.Count > 0) return new DiscStructure(DiscMediaType.Dvd, files);
        }

        return null;
    }

    // A UHD Blu-ray is BDMV spec v3: index.bdmv starts "INDX0300", a version that exists only for
    // UHD (regular BD is 0100/0200). The file is unencrypted, so this works even on drives that
    // can't decrypt UHD content. Best-effort: unreadable/missing header just means "regular BD".
    private static bool IsUhd(string bdmvDir)
    {
        try
        {
            // Locate index.bdmv case-insensitively (a Linux mount is case-sensitive).
            var index = new DirectoryInfo(bdmvDir).GetFiles()
                .FirstOrDefault(f => f.Name.Equals("index.bdmv", StringComparison.OrdinalIgnoreCase));
            if (index is null) return false;

            using var stream = index.OpenRead();
            Span<byte> header = stackalloc byte[8];
            return stream.ReadAtLeast(header, 8, throwOnEndOfStream: false) == 8
                && System.Text.Encoding.ASCII.GetString(header) == "INDX0300";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Match by extension case-insensitively: optical media uses uppercase VIDEO_TS/.VOB but a
    // Linux mount is case-sensitive, so a literal "*.VOB" glob would miss lowercased copies.
    private static List<DiscFile> EnumerateDiscFiles(string dir, string extension) =>
        [.. new DirectoryInfo(dir).GetFiles()
            .Where(f => f.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new DiscFile(f.Name, f.Length))];
}
