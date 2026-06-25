using System.Runtime.InteropServices;
using Ripper.Core.Abstractions;

namespace Ripper.Infrastructure.Services;

/// <summary>Snapshot of what the host can do, surfaced in the UI's degraded banner.</summary>
public sealed record HealthStatus(bool MakeMkvAvailable, bool DriveAccess, string Platform)
{
    /// <summary>True when the app can actually scan/rip (MakeMKV present and at least one drive).</summary>
    public bool IsHealthy => MakeMkvAvailable && DriveAccess;
}

/// <summary>
/// Reports whether MakeMKV and an optical drive are available on this host, plus the platform — the
/// inputs to the UI's "degraded mode" banner (Phase 2/4 of the plan).
/// </summary>
public sealed class HealthService(IMakeMkvClient makeMkv, IDriveService drives)
{
    public async Task<HealthStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var available = await makeMkv.IsAvailableAsync(ct);
        var driveList = await drives.ListDrivesAsync(ct);
        return new HealthStatus(available, driveList.Count > 0, DescribePlatform());
    }

    private static string DescribePlatform()
    {
        var os = OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsLinux() ? "Linux"
            : OperatingSystem.IsMacOS() ? "macOS"
            : "Unknown";
        return $"{os} ({RuntimeInformation.OSArchitecture})";
    }
}
