namespace Ripper.Infrastructure.Io;

/// <summary>
/// Builds the media-server library folder <c>Base/&lt;Media (Year)&gt;</c> that holds a release's
/// rips + metadata (the per-title sub-path, e.g. <c>Season 01/…</c>, comes from
/// <see cref="Ripper.Core.Naming.MediaNamer"/>), and resolves filename collisions
/// (<c>Get-NonCollidingPath</c>, Rip-Disc.ps1).
/// </summary>
public static class OutputPathBuilder
{
    /// <summary><paramref name="mediaFolder"/> is already sanitized by <c>MediaNamer.GetMediaFolderName</c>.</summary>
    public static string BuildMediaDirectory(string basePath, string mediaFolder) =>
        Path.Combine(basePath, mediaFolder);

    public static string EnsureMediaDirectory(string basePath, string mediaFolder)
    {
        var dir = BuildMediaDirectory(basePath, mediaFolder);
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
