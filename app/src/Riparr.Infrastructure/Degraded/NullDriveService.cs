using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Degraded;

/// <summary>
/// Degraded-mode drive service: no drives, nothing to read or eject. Used when the host has no
/// supported optical-drive access so the app reports "no drive" instead of crashing.
/// </summary>
public sealed class NullDriveService : IDriveService
{
    public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OpticalDrive>>([]);

    public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
        Task.FromResult<DiscStructure?>(null);

    public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
}
