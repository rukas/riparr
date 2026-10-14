using Riparr.Core.Evidence;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// <see cref="IDiscFileSource"/> over a mounted disc root. Path segments are matched
/// case-insensitively so the same relative paths work on a case-sensitive Linux mount
/// (<c>video_ts/vts_01_0.ifo</c>) and on Windows. Read failures return null.
/// </summary>
public sealed class FileSystemDiscSource(string root) : IDiscFileSource
{
    private const int SectorSize = 2048;

    public byte[]? ReadFile(string path, int maxBytes)
    {
        var full = Resolve(path);
        if (full is null) return null;
        try
        {
            var info = new FileInfo(full);
            return info.Length > maxBytes ? null : File.ReadAllBytes(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public byte[]? ReadSector(string path, long sector)
    {
        var full = Resolve(path);
        if (full is null) return null;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            if ((sector + 1) * SectorSize > stream.Length) return null;
            stream.Seek(sector * SectorSize, SeekOrigin.Begin);
            var buffer = new byte[SectorSize];
            return stream.ReadAtLeast(buffer, SectorSize, throwOnEndOfStream: false) == SectorSize ? buffer : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public long? FileSize(string path)
    {
        var full = Resolve(path);
        try { return full is null ? null : new FileInfo(full).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<string> ListFiles(string directory, bool recursive)
    {
        var full = Resolve(directory, directory: true);
        if (full is null) return [];
        try
        {
            return Directory.EnumerateFiles(full, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Select(f => directory.TrimEnd('/') + "/" + Path.GetRelativePath(full, f).Replace(Path.DirectorySeparatorChar, '/'))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // Walk the relative path one segment at a time, matching each case-insensitively.
    private string? Resolve(string path, bool directory = false)
    {
        var current = root;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var wantDir = directory || i < parts.Length - 1;
                var exact = Path.Combine(current, parts[i]);
                if (wantDir ? Directory.Exists(exact) : File.Exists(exact)) { current = exact; continue; }

                var entries = wantDir ? Directory.EnumerateDirectories(current) : Directory.EnumerateFiles(current);
                var match = entries.FirstOrDefault(e => Path.GetFileName(e).Equals(parts[i], StringComparison.OrdinalIgnoreCase));
                if (match is null) return null;
                current = match;
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
