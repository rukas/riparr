using Ripper.Core.Models;

namespace Ripper.Infrastructure.Drives;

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
            if (files.Count > 0) return new DiscStructure(DiscMediaType.BluRay, files);
        }

        var videoTs = Path.Combine(root, "VIDEO_TS");
        if (Directory.Exists(videoTs))
        {
            var files = EnumerateDiscFiles(videoTs, ".VOB");
            if (files.Count > 0) return new DiscStructure(DiscMediaType.Dvd, files);
        }

        return null;
    }

    // Match by extension case-insensitively: optical media uses uppercase VIDEO_TS/.VOB but a
    // Linux mount is case-sensitive, so a literal "*.VOB" glob would miss lowercased copies.
    private static List<DiscFile> EnumerateDiscFiles(string dir, string extension) =>
        [.. new DirectoryInfo(dir).GetFiles()
            .Where(f => f.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new DiscFile(f.Name, f.Length))];
}
