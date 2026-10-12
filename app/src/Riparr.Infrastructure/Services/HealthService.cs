using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Infrastructure.Services;

/// <summary>Snapshot of what the host can do, surfaced in the UI's degraded banner.</summary>
public sealed record HealthStatus(
    bool MakeMkvAvailable, bool DriveAccess, string Platform, bool ExtensionSyncEnabled, DateTimeOffset? ExtensionLastSyncedAt,
    string? FfmpegVersion = null)
{
    /// <summary>True when the app can actually scan/rip (MakeMKV present and at least one drive).</summary>
    public bool IsHealthy => MakeMkvAvailable && DriveAccess;
}

/// <summary>
/// Reports whether MakeMKV and an optical drive are available on this host, plus the platform — the
/// inputs to the UI's "degraded mode" banner (Phase 2/4 of the plan).
/// </summary>
public sealed class HealthService(
    IMakeMkvClient makeMkv, IDriveService drives, IOptionsMonitor<RiparrOptions> options, IFrameExtractor? frames = null)
{
    public async Task<HealthStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var available = await makeMkv.IsAvailableAsync(ct);
        var driveList = await drives.ListDrivesAsync(ct);
        var opts = options.CurrentValue;
        var extEnabled = !string.IsNullOrEmpty(opts.Contribution.CookieSyncToken);
        var ffmpeg = frames is null ? null : await frames.GetVersionAsync(ct);
        return new HealthStatus(available, driveList.Count > 0, DescribePlatform(), extEnabled, opts.Contribution.CookieLastSyncedAt,
            ffmpeg);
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
