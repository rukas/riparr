using Riparr.Core.Models;

namespace Riparr.Core.Agents;

/// <summary>
/// The wire contract between a Riparr server and a Riparr Agent (a small app on another PC that owns that
/// PC's optical drives and MakeMKV). The agent dials out to the server's SignalR hub at <see cref="HubPath"/>
/// with its pairing token, and the server calls it back over that connection (SignalR client results);
/// ripped MKVs go up separately by HTTP <c>PUT</c> to <see cref="UploadPath"/>. Drive indexes on this
/// contract are always the agent's own (its MakeMKV <c>disc:N</c>); the server maps them to its numbers.
/// </summary>
public static class AgentProtocol
{
    /// <summary>Bumped on any breaking change; the server refuses an agent with a different version.</summary>
    public const int Version = 1;

    /// <summary>The SignalR hub the agent connects to.</summary>
    public const string HubPath = "/agent/hub";

    /// <summary>Uploads: <c>PUT {UploadPath}/{opId}/{fileName}</c> with <c>Content-Range</c>, and
    /// <c>HEAD</c> for the bytes received so far (<see cref="UploadOffsetHeader"/>).</summary>
    public const string UploadPath = "/agent/upload";

    /// <summary>Response header carrying how many bytes of a file the server holds.</summary>
    public const string UploadOffsetHeader = "Upload-Offset";

    /// <summary>Server → agent calls (the agent answers each one).</summary>
    public static class ToAgent
    {
        /// <summary>() → <see cref="OpticalDrive"/>[]</summary>
        public const string ListDrives = nameof(ListDrives);

        /// <summary>(int drive) → <see cref="DiscStructure"/>?</summary>
        public const string ReadStructure = nameof(ReadStructure);

        /// <summary>(int drive, int minLengthSeconds) → <see cref="AgentScan"/></summary>
        public const string Scan = nameof(Scan);

        /// <summary>(int drive) → bool</summary>
        public const string Eject = nameof(Eject);

        /// <summary>() → <see cref="AgentSpace"/></summary>
        public const string GetSpace = nameof(GetSpace);

        /// <summary>(<see cref="AgentRipRequest"/>) → <see cref="AgentRipStart"/></summary>
        public const string StartRip = nameof(StartRip);

        /// <summary>(Guid opId) → bool. Stops the rip and any uploads, and clears its staging.</summary>
        public const string CancelRip = nameof(CancelRip);

        /// <summary>(<see cref="AgentDriveSummary"/>[]) - no answer. What the server knows about each of the
        /// agent's drives, for the agent's own window.</summary>
        public const string DriveSummaries = nameof(DriveSummaries);
    }

    /// <summary>Agent → server hub methods.</summary>
    public static class ToServer
    {
        /// <summary>(<see cref="AgentHello"/>) → <see cref="AgentWelcome"/>. First call after connecting.</summary>
        public const string Hello = nameof(Hello);

        /// <summary>(<see cref="OpticalDrive"/>[]) - the agent's drives changed.</summary>
        public const string DrivesChanged = nameof(DrivesChanged);

        /// <summary>(<see cref="AgentSpace"/>) - staging free space moved.</summary>
        public const string SpaceChanged = nameof(SpaceChanged);

        /// <summary>(Guid opId, <see cref="Models.RipProgress"/>) - MakeMKV progress for a rip.</summary>
        public const string RipProgress = nameof(RipProgress);

        /// <summary>(Guid opId, <see cref="AgentFile"/>) - MakeMKV has finished writing this file and it's
        /// queued for upload. Sent before <see cref="RipFinished"/> for every file the rip produced.</summary>
        public const string FileReady = nameof(FileReady);

        /// <summary>(Guid opId, bool success, string? error) - makemkvcon exited. The server's rip completes
        /// once this has arrived and every <see cref="FileReady"/> file has been uploaded.</summary>
        public const string RipFinished = nameof(RipFinished);
    }
}

/// <summary>What an agent says about itself on connecting. Never carries the MakeMKV key itself.
/// <paramref name="OverlapUploads"/>: a title-by-title rip's next title may start while the last one uploads.</summary>
public sealed record AgentHello(
    int ProtocolVersion, string Name, string AgentVersion,
    bool MakeMkvPresent, string? MakeMkvVersion, bool MakeMkvKeySet, AgentSpace? Space, bool OverlapUploads = false);

/// <summary>The server's answer to <see cref="AgentHello"/>. Refused (with why) on a version mismatch.
/// <paramref name="ServerVersion"/> is the server's release version (see <see cref="AgentVersions"/>), so an older
/// agent can offer its own download; servers before it was added leave it out.</summary>
public sealed record AgentWelcome(bool Accepted, string? Error, string ServerName, string? ServerVersion = null);

/// <summary>An agent's staging volume: its label ("C:"), free bytes (null when unknown) and the agent's own
/// minimum-free floor.</summary>
public sealed record AgentSpace(string Volume, long? FreeBytes, long MinFreeBytes);

/// <summary>A scan as MakeMKV printed it (the server parses it, exactly as for a local drive) and how long it
/// took on the agent. <paramref name="Disc"/> is the agent's own parse, sent only when the raw output doesn't
/// carry the titles (a mock agent's fixture discs); the server then uses it instead of parsing.</summary>
public sealed record AgentScan(string RawOutput, double ScanSeconds, DiscInfo? Disc = null);

/// <summary>
/// Start a rip on the agent: <paramref name="TitleId"/> is a title number or <c>"all"</c> (one pass),
/// numbered as by a scan at <paramref name="MinLengthSeconds"/>. <paramref name="ExpectedBytes"/> is how much
/// the rip will write (0 when unknown), for the agent's own free-space check.
/// </summary>
public sealed record AgentRipRequest(
    Guid OpId, int DriveIndex, string TitleId, int MinLengthSeconds, string? SelectionRule, long ExpectedBytes);

/// <summary>Whether the agent started the rip; <paramref name="Error"/> says why not (e.g. out of space).</summary>
public sealed record AgentRipStart(bool Started, string? Error);

/// <summary>A finished MKV waiting to go up: MakeMKV's own file name and its size.</summary>
public sealed record AgentFile(string FileName, long Size);

/// <summary>What the server shows for one of the agent's drives (by the agent's own index), for the agent
/// window: the release or disc label, and the job state when one is running.</summary>
public sealed record AgentDriveSummary(int DriveIndex, string? Label, string? State, int? Percent);
