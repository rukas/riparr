namespace Riparr.Core.Models;

/// <summary>The on-disc filesystem layout MakeMKV-independent hashing reads.</summary>
public enum DiscMediaType
{
    Unknown,
    BluRay,
    Dvd,
}

/// <summary>
/// The media files on a disc needed to compute the DiscDB content hash. Ports what
/// <c>Get-DiscContentHash</c> (Rip-Disc.ps1) gathers from <c>BDMV/STREAM/*.m2ts</c> or
/// <c>VIDEO_TS/*.VOB</c> before handing off to <see cref="Hashing.DiscContentHasher"/>.
/// </summary>
public sealed record DiscStructure(DiscMediaType MediaType, IReadOnlyList<DiscFile> Files);
