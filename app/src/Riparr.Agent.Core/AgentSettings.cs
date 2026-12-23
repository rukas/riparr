using Microsoft.Extensions.Options;
using Riparr.Core.Agents;

namespace Riparr.Agent.Core;

/// <summary>
/// The agent's own settings, kept on the agent's PC (the Windows app saves them, the token protected for the
/// signed-in user). The MakeMKV path and minimum free space are this PC's, separate from the server's.
/// </summary>
public sealed class AgentSettings
{
    /// <summary>The Riparr server's address, e.g. <c>http://192.168.1.10:5193</c>.</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>The pairing token from the server's Agents tab.</summary>
    public string Token { get; set; } = "";

    /// <summary>What the server calls this PC.</summary>
    public string Name { get; set; } = Environment.MachineName;

    /// <summary>Where rips are written before they're uploaded.</summary>
    public string StagingPath { get; set; } = DefaultStagingPath;

    /// <summary>Never let staging fill the disk below this.</summary>
    public double MinFreeSpaceGb { get; set; } = 20;

    /// <summary><c>makemkvcon64.exe</c>; blank uses MakeMKV's default install location.</summary>
    public string? MakeMkvPath { get; set; }

    /// <summary>Upload each finished title while the next one rips (one-pass rips always do). Off, a
    /// title-by-title rip waits for each upload (for a staging disk too slow to rip and upload at once).</summary>
    public bool OverlapUploads { get; set; } = true;

    /// <summary>Settings, log and default staging: <c>%LOCALAPPDATA%\Riparr\Agent</c>, or <c>RIPARR_AGENT_DATA</c>
    /// when set (a second, test agent on the same PC).</summary>
    public static string DataDirectory =>
        Environment.GetEnvironmentVariable("RIPARR_AGENT_DATA") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Riparr", "Agent");

    public static string DefaultStagingPath => Path.Combine(DataDirectory, "staging");

    public long MinFreeBytes => (long)(Math.Max(0, MinFreeSpaceGb) * 1024 * 1024 * 1024);

    /// <summary>Whether there's enough here to try connecting.</summary>
    public bool IsPaired => Uri.TryCreate(ServerUrl, UriKind.Absolute, out _) && Token.StartsWith("rpa_", StringComparison.Ordinal);

    public AgentSettings Clone() => (AgentSettings)MemberwiseClone();
}

/// <summary>How the agent's connection to the server stands.</summary>
public enum AgentConnectionState
{
    /// <summary>No server URL or token yet.</summary>
    NotPaired,
    Connecting,
    Connected,

    /// <summary>Dropped; retrying.</summary>
    Reconnecting,

    /// <summary>The server said no (bad token, or a version it doesn't speak). Not retried until settings change.</summary>
    Refused,
    Stopped,
}

/// <summary>One of this PC's drives as the agent window shows it. <paramref name="Disconnected"/>: it was plugged in
/// earlier and isn't now.</summary>
public sealed record AgentDriveView(
    int Index, string Name, string? Description, bool HasMedia, AgentDriveSummary? Summary, bool Disconnected = false);

/// <summary>
/// A rip running on this PC: MakeMKV's progress, then the upload's. <paramref name="FilesWaiting"/> counts its files
/// not yet uploaded, the one going up included; uploads go one at a time for the whole PC, so a finished rip's files
/// can wait behind another's. <paramref name="Label"/> is the disc's name in Riparr, when known.
/// </summary>
public sealed record AgentOpView(
    Guid Id, int DriveIndex, string TitleId, int RipPercent, string? RipStep, bool Ripping,
    string? UploadingFile, int UploadPercent, double UploadBytesPerSecond, int FilesWaiting, string? Label = null);

/// <summary>Everything the agent window shows. <paramref name="UpdateVersion"/> is the server's version when it's a
/// newer release than this agent (<paramref name="AgentVersion"/>), so the window can offer that download.</summary>
public sealed record AgentStatus(
    AgentConnectionState State, string? Error, string? ServerName, string ServerUrl,
    IReadOnlyList<AgentDriveView> Drives, AgentSpace? Space, IReadOnlyList<AgentOpView> Ops,
    string AgentVersion = "", string? UpdateVersion = null)
{
    public bool Busy => Ops.Count > 0;
}

/// <summary>A fixed <see cref="IOptionsMonitor{T}"/>, for building the shared drive and MakeMKV services
/// outside a host.</summary>
public sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
