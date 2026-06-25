using System.Security.Cryptography;
using Ripper.Core.Models;

namespace Ripper.Core.Hashing;

/// <summary>
/// Computes the DiscDB content hash for a disc. Direct port of <c>Calculate-DiscHash</c>
/// (Rip-Disc.ps1 509-537), mirroring <c>TheDiscDb.Core.DiscHash.HashingExtensions.CalculateHash</c>:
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
}
