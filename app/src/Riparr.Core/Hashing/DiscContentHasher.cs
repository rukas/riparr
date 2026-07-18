using System.Security.Cryptography;
using System.Text;
using Riparr.Core.Models;

namespace Riparr.Core.Hashing;

/// <summary>
/// Computes the DiscDB content hash for a disc, mirroring
/// <c>TheDiscDb.Core.DiscHash.HashingExtensions.CalculateHash</c>:
/// sort the media files by name (case-insensitive), then MD5 over each file's <see cref="long"/>
/// size in <see cref="BitConverter"/> byte order (little-endian on every target platform), and
/// return the digest as uppercase hex with no separators.
/// </summary>
/// <remarks>
/// Byte-exact: the result must match DiscDB's catalogue, so the size encoding (8-byte little-endian
/// Int64) and the upper-case, separator-free hex output are pinned by a known-vector test.
/// </remarks>
public static class DiscContentHasher
{
    public static string ComputeHash(IEnumerable<DiscFile> files)
    {
        // Sort by name (case-insensitive), required by DiscDB. Ordinal keeps it culture-independent
        // for Docker/Linux parity; disc filenames are numeric so case never actually differs.
        var sorted = files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

        using var md5 = MD5.Create();
        foreach (var file in sorted)
        {
            var sizeBytes = BitConverter.GetBytes(file.Size);
            md5.TransformBlock(sizeBytes, 0, sizeBytes.Length, null, 0);
        }

        md5.TransformFinalBlock([], 0, 0);

        var hash = md5.Hash ?? throw new InvalidOperationException("Unable to create disc hash");
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// A stable fallback identifier synthesized from the <em>parsed MakeMKV structure</em> when the on-disc
    /// file structure can't be read (so <see cref="ComputeHash"/> would produce ""). MD5 over the ordered
    /// (Index, Size, Duration) tuples, prefixed <c>mkv:</c> so it can never collide with a real
    /// (uppercase-hex) content hash. Lets a disc with an empty content hash still resolve back to its
    /// <c>Release</c> disc on a re-scan (and stops rip results from being dropped / discs duplicated).
    /// </summary>
    /// <summary>
    /// Whether <paramref name="hash"/> is a real DiscDB content hash (as opposed to empty or the
    /// <c>mkv:</c>-prefixed structure pseudo-hash below) and is therefore worth looking up in DiscDB.
    /// </summary>
    public static bool IsRealHash(string? hash) =>
        !string.IsNullOrEmpty(hash) && !hash.StartsWith("mkv:", StringComparison.Ordinal);

    public static string ComputeStructureHash(IEnumerable<LocalTitle> titles)
    {
        var sb = new StringBuilder();
        foreach (var t in titles.OrderBy(t => t.Index))
            sb.Append(t.Index).Append('|').Append(t.Size).Append('|').Append(t.Duration).Append(';');

        var digest = MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return "mkv:" + Convert.ToHexString(digest);
    }
}
