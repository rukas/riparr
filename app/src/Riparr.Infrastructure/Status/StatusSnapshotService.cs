using System.Reflection;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Status;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Gathers the live state <see cref="StatusComposer"/> turns into the status document. Drives and jobs are
/// read fresh every time (they're in memory); the slower inputs are cached briefly because an open event
/// stream recomposes every couple of seconds during a rip: MakeMKV's presence for a minute, and the
/// release counts and the last rip before startup (a full read of the release table) for a minute or until a
/// rip finishes.
/// </summary>
public sealed class StatusSnapshotService
{
    private static readonly TimeSpan HealthTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReleaseTtl = TimeSpan.FromMinutes(1);
    private const double BytesPerGb = 1024d * 1024 * 1024;

    private readonly DriveMonitor _monitor;
    private readonly IRipJobStore _jobs;
    private readonly IReleaseStore _releases;
    private readonly IMakeMkvClient _makeMkv;
    private readonly IOptionsMonitor<RiparrOptions> _options;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (bool Available, DateTimeOffset At)? _makeMkvCache;
    private readonly IReadOnlyList<IReleaseTaskSource> _tasks;
    private readonly Jobs.RipQueuePause? _pause;
    private readonly Agents.AgentRegistry? _agents;
    private readonly MakeMkv.MakeMkvInstallStatusStore? _install;
    private readonly Auth.LinkSigner? _links;
    private (StatusReleaseCounts Counts, StatusLastRip? LastRip, IReadOnlyDictionary<Guid, string> Names, DateTimeOffset At)? _releaseCache;

    public StatusSnapshotService(
        DriveMonitor monitor,
        IRipJobStore jobs,
        IReleaseStore releases,
        IMakeMkvClient makeMkv,
        IOptionsMonitor<RiparrOptions> options,
        RiparrEventHub hub,
        IEnumerable<IReleaseTaskSource>? tasks = null,
        Jobs.RipQueuePause? pause = null,
        Agents.AgentRegistry? agents = null,
        MakeMkv.MakeMkvInstallStatusStore? install = null,
        Auth.LinkSigner? links = null)
    {
        _links = links;
        _install = install;
        _agents = agents;
        // An agent connecting, leaving or reporting space changes the status.
        if (agents is not null) agents.Changed += hub.MarkChanged;
        _pause = pause;
        // Pausing or resuming changes the status without any event of its own.
        if (pause is not null) pause.Changed += hub.MarkChanged;
        _tasks = tasks?.ToList() ?? [];
        _monitor = monitor;
        _jobs = jobs;
        _releases = releases;
        _makeMkv = makeMkv;
        _options = options;
        // A finished rip changes the release counts: don't wait out the cache.
        hub.Published += e =>
        {
            if (e.Type is RiparrEventTypes.RipCompleted or RiparrEventTypes.RipFailed or RiparrEventTypes.RipCanceled
                or RiparrEventTypes.TaskFinished)
                _releaseCache = null;
        };
    }

    /// <summary>Every release task running now, named from the release list.</summary>
    public IReadOnlyList<StatusTask> RunningTasks(IReadOnlyDictionary<Guid, string> names) =>
        [.. _tasks.SelectMany(source => source.RunningTasks.Select(t => source.BytesFor(t.Key) is { } b
                ? new StatusTask(t.Key, names.GetValueOrDefault(t.Key), source.TaskKind, t.Value,
                    b.Percent, b.BytesDone, b.BytesTotal, b.BytesPerSecond, b.EtaSeconds)
                : new StatusTask(t.Key, names.GetValueOrDefault(t.Key), source.TaskKind, t.Value)))
            .OrderBy(t => t.Release).ThenBy(t => t.Kind)];

    /// <summary>Riparr's version (the informational version without its "+commit" suffix).</summary>
    public static string Version { get; } = ReadVersion();

    public async Task<RiparrStatus> GetAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var drives = _monitor.GetStatuses();

        bool makeMkv;
        StatusReleaseCounts releases;
        StatusLastRip? historyLastRip;
        IReadOnlyDictionary<Guid, string> names;
        await _gate.WaitAsync(ct);
        try
        {
            if (_makeMkvCache is not { } m || now - m.At > HealthTtl)
                _makeMkvCache = m = (await _makeMkv.IsAvailableAsync(ct), now);
            makeMkv = m.Available;

            if (_releaseCache is not { } r || now - r.At > ReleaseTtl)
            {
                var all = await _releases.GetAllAsync(ct);
                _releaseCache = r = (StatusComposer.CountReleases(all), StatusComposer.LastRipFromHistory(all, DiscFileTime),
                    all.ToDictionary(x => x.Id, StatusComposer.DisplayName), now);
            }
            releases = r.Counts;
            historyLastRip = r.LastRip;
            names = r.Names;
        }
        finally
        {
            _gate.Release();
        }

        var status = StatusComposer.Compose(
            Version,
            new StatusHealth(makeMkv, drives.Any(d => d.State != DriveDiscState.Offline),
                StatusMakeMkvInstall.From(_install?.Read())),
            [.. Libraries(_options.CurrentValue), .. AgentLibraries()],
            drives,
            _jobs.GetAll(),
            releases,
            now,
            historyLastRip,
            RunningTasks(names),
            _pause?.IsPaused ?? false);
        return status.LastRip is { CoverUrl: { } cover } last
            ? status with { LastRip = last with { CoverUrl = ApiCover(cover) } }
            : status;
    }

    /// <summary>
    /// A cover's address as the status API hands it out: a photo Riparr stores gets a signed link, since Home
    /// Assistant (and a phone showing a notification's picture) can't sign in. Remote covers pass as they are.
    /// </summary>
    public string? ApiCover(string? url) =>
        _links is not null && Riparr.Core.Releases.CoverUrls.IsLocal(url) ? _links.Sign(url!) : url;

    // Discs ripped before ReleaseDisc.RippedAt existed: when the last title's file was written. One file per disc
    // (titles rip in order, so the last one finished last), checked once: an old rip's files don't change, and
    // new rips record RippedAt. Called under _gate.
    private readonly Dictionary<(Guid Release, int Disc), DateTimeOffset?> _fileTimes = [];

    private DateTimeOffset? DiscFileTime(Release release, ReleaseDisc disc)
    {
        var key = (release.Id, disc.DiscNumber);
        if (_fileTimes.TryGetValue(key, out var cached)) return cached;
        DateTimeOffset? at = null;
        try
        {
            var path = disc.Titles
                .Where(t => t.RipStatus == RipJobStatus.Completed && !string.IsNullOrEmpty(t.OutputPath))
                .OrderByDescending(t => t.Index)
                .Select(t => t.OutputPath!)
                .FirstOrDefault();
            if (path is not null && File.Exists(path)) at = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            // Unreadable (share offline, file moved): fall back to the release's UpdatedAt.
        }
        _fileTimes[key] = at;
        return at;
    }

    /// <summary>Free space on the movie and TV library roots and the identify staging folder. All are listed even
    /// when they share a volume, so the integration's entities don't come and go with the folder layout.</summary>
    public static IReadOnlyList<StatusLibrary> Libraries(RiparrOptions options)
    {
        var floor = (long)(Math.Max(0, options.Output.MinFreeSpaceGb) * BytesPerGb);
        var staging = options.Output.IdentifyPath;
        return
        [
            new StatusLibrary("movies", options.Output.MoviesPath, CachedFreeBytes(options.Output.MoviesPath), floor),
            new StatusLibrary("tv", options.Output.SeriesPath, CachedFreeBytes(options.Output.SeriesPath), floor),
            new StatusLibrary("identify", staging, CachedFreeBytes(staging), floor, CachedUsedBytes(staging)),
        ];
    }

    /// <summary>Each paired agent's staging folder, as <c>agent:{name}</c>, with the space it last reported and
    /// its own floor (so <c>low</c> means under the agent's minimum free space).</summary>
    private IEnumerable<StatusLibrary> AgentLibraries() =>
        _agents is null || !_options.CurrentValue.Agents.Enabled
            ? []
            : _agents.Agents.Select(a => new StatusLibrary(
                $"agent:{a.Name}", a.Space?.Volume ?? "", a.Space?.FreeBytes, a.Space?.MinFreeBytes ?? 0));

    private static readonly TimeSpan UsedSpaceTtl = TimeSpan.FromMinutes(1);
    private static readonly Dictionary<string, (long? Bytes, DateTimeOffset At)> UsedSpaceCache = [];

    // Size of everything under the staging folder, in-progress rips included. Walked at most once a minute.
    private static long? CachedUsedBytes(string path)
    {
        var now = DateTimeOffset.UtcNow;
        lock (UsedSpaceCache)
            if (UsedSpaceCache.TryGetValue(path, out var hit) && now - hit.At < UsedSpaceTtl) return hit.Bytes;
        var bytes = FolderSize(path);
        lock (UsedSpaceCache) UsedSpaceCache[path] = (bytes, now);
        return bytes;
    }

    /// <summary>Total size of the files under <paramref name="path"/>: 0 when it doesn't exist yet (staging is
    /// created on the first identify rip), <c>null</c> when it can't be read.</summary>
    public static long? FolderSize(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            if (!dir.Exists) return 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            return dir.EnumerateFiles("*", options).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static readonly TimeSpan FreeSpaceTtl = TimeSpan.FromSeconds(30);
    private static readonly Dictionary<string, (long? Bytes, DateTimeOffset At)> FreeSpaceCache = [];

    // Free space changes slowly, and asking a network share can take seconds (much longer when the NAS is
    // offline): don't ask on every 2-second recompose during a rip.
    private static long? CachedFreeBytes(string path)
    {
        var now = DateTimeOffset.UtcNow;
        lock (FreeSpaceCache)
            if (FreeSpaceCache.TryGetValue(path, out var hit) && now - hit.At < FreeSpaceTtl) return hit.Bytes;
        var bytes = DiskSpace.FreeBytes(path);
        lock (FreeSpaceCache) FreeSpaceCache[path] = (bytes, now);
        return bytes;
    }

    private static string ReadVersion()
    {
        var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(StatusSnapshotService).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }
}
