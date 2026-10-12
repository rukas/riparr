namespace Riparr.Core.Evidence;

/// <summary>
/// Read access to a mounted disc's files for the hint readers, so the parsing stays pure and testable.
/// Paths are disc-root-relative with '/' separators and matched case-insensitively (a Linux mount of
/// a DVD may present <c>video_ts/vts_01_0.ifo</c>). Every method returns null instead of throwing when
/// a file is missing or unreadable (scrambled sectors, an ejected disc).
/// </summary>
public interface IDiscFileSource
{
    /// <summary>The whole file, or null when it's missing, unreadable, or larger than <paramref name="maxBytes"/>.</summary>
    byte[]? ReadFile(string path, int maxBytes);

    /// <summary>One 2048-byte sector of a file, or null.</summary>
    byte[]? ReadSector(string path, long sector);

    /// <summary>The file's size in bytes, or null when it's missing.</summary>
    long? FileSize(string path);

    /// <summary>Files under a directory (relative paths), or empty when it doesn't exist.</summary>
    IReadOnlyList<string> ListFiles(string directory, bool recursive);
}
