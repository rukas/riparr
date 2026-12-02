using Riparr.Core.Evidence;

namespace Riparr.Core.Models;

/// <summary>The on-disc filesystem layout MakeMKV-independent hashing reads.</summary>
public enum DiscMediaType
{
    Unknown,
    BluRay,
    Dvd,
    /// <summary>4K UHD Blu-ray - same BDMV layout as <see cref="BluRay"/> but BDMV spec v3
    /// (<c>index.bdmv</c> header "INDX0300"), which only exists for UHD.</summary>
    UhdBluRay,
}

/// <summary>
/// The media files on a disc needed to compute the DiscDB content hash, gathered from
/// <c>BDMV/STREAM/*.m2ts</c> or <c>VIDEO_TS/*.VOB</c> before handing off to
/// <see cref="Hashing.DiscContentHasher"/>, plus the naming <see cref="DiscHints"/> read from the same
/// mounted filesystem (null when none could be read).
/// </summary>
public sealed record DiscStructure(DiscMediaType MediaType, IReadOnlyList<DiscFile> Files, DiscHints? Hints = null);
