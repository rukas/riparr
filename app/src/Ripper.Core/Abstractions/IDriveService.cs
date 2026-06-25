using Ripper.Core.Models;

namespace Ripper.Core.Abstractions;

/// <summary>
/// Platform abstraction over optical drives: enumeration, reading the on-disc structure for hashing,
/// and eject. Implemented per platform (Windows CIM, Linux <c>/dev/sr*</c>) with a Null fallback for
/// degraded mode.
/// </summary>
public interface IDriveService
{
    /// <summary>List the available optical drives, ordered so the index matches MakeMKV's <c>disc:N</c>.</summary>
    Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default);

    /// <summary>Read the disc's media files for content hashing, or <c>null</c> if no recognized structure.</summary>
    Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default);

    /// <summary>Eject the disc in the given drive.</summary>
    Task EjectAsync(int driveIndex, CancellationToken ct = default);
}
