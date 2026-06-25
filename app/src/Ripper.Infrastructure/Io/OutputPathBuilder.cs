using Ripper.Core.Naming;

namespace Ripper.Infrastructure.Io;

/// <summary>
/// Builds the output folder layout <c>Base/&lt;Media (Year)&gt;/&lt;Release Title&gt;/Disc_N</c>
/// (port of <c>New-OutputDirectory</c> + the path sanitization in <c>Invoke-DiscRip</c>) and resolves
/// filename collisions (<c>Get-NonCollidingPath</c>, Rip-Disc.ps1).
/// </summary>
public static class OutputPathBuilder
{
    public static string BuildDiscDirectory(
        string basePath, string mediaTitle, int? year, string? releaseFullTitle, int discIndex)
    {
        var mediaName = FileNameSanitizer.SanitizePathSegment($"{mediaTitle} ({year})");
        var releaseName = FileNameSanitizer.SanitizePathSegment(
            string.IsNullOrEmpty(releaseFullTitle) ? "Release" : releaseFullTitle);
        return Path.Combine(basePath, mediaName, releaseName, $"Disc_{discIndex}");
    }

    public static string EnsureDiscDirectory(
        string basePath, string mediaTitle, int? year, string? releaseFullTitle, int discIndex)
    {
        var dir = BuildDiscDirectory(basePath, mediaTitle, year, releaseFullTitle, discIndex);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Return <paramref name="path"/> if free, else "name (2).ext", "name (3).ext", ...</summary>
    public static string NonColliding(string path)
    {
        if (!File.Exists(path)) return path;

        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        var i = 2;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            i++;
        }
        while (File.Exists(candidate));

        return candidate;
    }
}
