namespace Riparr.Infrastructure.Io;

/// <summary>
/// Moves a file and reports how many bytes have been written. On one volume that's a rename (instant, no
/// progress to report). Across volumes - staging on a local disk, the library on a NAS - <see cref="File.Move(string, string)"/>
/// copies the whole file before returning and says nothing meanwhile, so a 40 GB remux would sit at "file 1 of
/// 1" for half an hour. This copies in blocks instead, into <c>{destination}.partial</c> (which Plex/Jellyfin
/// ignore), renames it into place once complete, and only then deletes the source.
/// </summary>
public static class ProgressFileMover
{
    public const string PartialSuffix = ".partial";

    // Large blocks: the far side is usually SMB/NFS, where small writes cost round trips.
    private const int BufferSize = 4 * 1024 * 1024;

    /// <summary>Move <paramref name="source"/> to <paramref name="destination"/>, calling
    /// <paramref name="onBytes"/> with the bytes written so far after each block of a cross-volume copy.
    /// Returns whether it was copied (false: a same-volume rename). A source left behind because it couldn't
    /// be deleted after a complete copy is reported through <paramref name="sourceDeleteFailed"/>, not thrown:
    /// the destination is whole by then.</summary>
    public static bool Move(string source, string destination, Action<long>? onBytes = null,
        Action<Exception>? sourceDeleteFailed = null)
    {
        var destinationDir = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var sourceDir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        return Move(source, destination, DiskSpace.SameVolume(sourceDir, destinationDir), onBytes, sourceDeleteFailed);
    }

    /// <summary><see cref="Move(string, string, Action{long}?, Action{Exception}?)"/> with the volume question
    /// already answered (tests force the copy path on one disk). Unresolvable volumes count as different, so
    /// the worst case is a copy where a rename would have done.</summary>
    internal static bool Move(string source, string destination, bool sameVolume, Action<long>? onBytes,
        Action<Exception>? sourceDeleteFailed)
    {
        if (sameVolume)
        {
            File.Move(source, destination);
            return false;
        }

        var partial = destination + PartialSuffix;
        try
        {
            Copy(source, partial, onBytes);
            File.SetLastWriteTimeUtc(partial, File.GetLastWriteTimeUtc(source));
            File.Move(partial, destination);
        }
        catch
        {
            try { File.Delete(partial); } catch { /* best effort: a re-run overwrites it */ }
            throw;
        }

        try { File.Delete(source); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sourceDeleteFailed?.Invoke(ex);
        }
        return true;
    }

    private static void Copy(string source, string target, Action<long>? onBytes)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        // Create, not CreateNew: a .partial left by an interrupted run is just overwritten.
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);
        output.SetLength(input.Length); // reserve the space up front; fails fast when the share is full

        var buffer = new byte[BufferSize];
        long written = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, read);
            written += read;
            onBytes?.Invoke(written);
        }
        if (written != output.Length) output.SetLength(written); // the source changed size under us
        output.Flush(flushToDisk: true);
    }
}
