using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Agents;
using Riparr.Infrastructure.Drives;

namespace Riparr.Infrastructure.Services;

/// <summary>Snapshot of what the host can do, surfaced in the UI's degraded banner.</summary>
public sealed record HealthStatus(
    bool MakeMkvAvailable, bool DriveAccess, string Platform, bool ExtensionSyncEnabled, DateTimeOffset? ExtensionLastSyncedAt,
    string? FfmpegVersion = null, IReadOnlyList<MachineHealth>? Machines = null,
    Riparr.Core.Models.MakeMkvInstallStatus? MakeMkvInstall = null)
{
    /// <summary>True when the app can actually scan/rip (MakeMKV present and at least one drive).</summary>
    public bool IsHealthy => MakeMkvAvailable && DriveAccess;
}

/// <summary>
/// One machine whose drives Riparr uses: this server, or a Riparr Agent. <see cref="Connected"/> is always
/// true for the server. <see cref="KeySet"/> and <see cref="Space"/> are only known for agents.
/// </summary>
public sealed record MachineHealth(
    string Name, bool IsLocal, bool Connected, bool MakeMkv, int Drives, bool? KeySet = null,
    string? MakeMkvVersion = null, Riparr.Core.Agents.AgentSpace? Space = null, DateTimeOffset? LastSeen = null)
{
    /// <summary>This machine can rip right now.</summary>
    public bool CanRip => Connected && MakeMkv && Drives > 0;
}

/// <summary>
/// Reports whether MakeMKV and an optical drive are available, plus the platform - the inputs to the UI's
/// "degraded mode" banner. With Riparr Agents, each machine is reported too, and the app is healthy when any
/// machine can rip (an offline agent's drives, and unplugged ones, don't count).
/// </summary>
public sealed class HealthService(
    IMakeMkvClient makeMkv, IDriveService drives, IOptionsMonitor<RiparrOptions> options, IFrameExtractor? frames = null,
    DriveSourceCatalog? catalog = null, AgentRegistry? agents = null, MakeMkv.MakeMkvInstallStatusStore? install = null)
{
    public async Task<HealthStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var available = await makeMkv.IsAvailableAsync(ct);
        var driveList = await drives.ListDrivesAsync(ct);
        var opts = options.CurrentValue;
        var extEnabled = !string.IsNullOrEmpty(opts.Contribution.CookieSyncToken);
        var ffmpeg = frames is null ? null : await frames.GetVersionAsync(ct);
        return new HealthStatus(available, driveList.Any(d => !d.Offline && !d.Disconnected), DescribePlatform(), extEnabled,
            opts.Contribution.CookieLastSyncedAt, ffmpeg, await MachinesAsync(driveList, ct), install?.Read());
    }

    // Every machine, when there's more than this server to report (an agent paired, or local drives off).
    private async Task<IReadOnlyList<MachineHealth>?> MachinesAsync(IReadOnlyList<Core.Models.OpticalDrive> driveList, CancellationToken ct)
    {
        if (catalog is null) return null;
        var agentSources = options.CurrentValue.Agents.Enabled ? agents?.Agents ?? [] : [];
        if (agentSources.Count == 0 && catalog.LocalSource is not null) return null;

        var machines = new List<MachineHealth>();
        if (catalog.LocalSource is { } local)
        {
            machines.Add(new MachineHealth(DriveSource.LocalName, true, true,
                await local.MakeMkv.IsAvailableAsync(ct), driveList.Count(d => d.IsLocal && !d.Disconnected)));
        }
        foreach (var a in agentSources)
        {
            machines.Add(new MachineHealth(a.Name, false, a.Connected, a.Hello?.MakeMkvPresent == true,
                a.Connected ? a.ReportedDrives.Count : 0, a.Hello?.MakeMkvKeySet, a.Hello?.MakeMkvVersion, a.Space, a.LastSeen));
        }
        return machines;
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
