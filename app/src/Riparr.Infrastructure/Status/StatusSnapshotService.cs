using System.Reflection;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Status;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure.Status;

/// <summary>
/// Gathers the live state <see cref="StatusComposer"/> turns into the status document. Drives and jobs are
/// read fresh every time (they're in memory); the slower inputs are cached briefly because an open event
/// stream recomposes every couple of seconds during a rip: MakeMKV's presence for a minute, and the
/// release counts (a full read of the release table) for a minute or until a rip finishes.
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
    private (StatusReleaseCounts Counts, DateTimeOffset At)? _releaseCache;

    public StatusSnapshotService(
        DriveMonitor monitor,
        IRipJobStore jobs,
        IReleaseStore releases,
        IMakeMkvClient makeMkv,
        IOptionsMonitor<RiparrOptions> options,
        RiparrEventHub hub)
    {
        _monitor = monitor;
        _jobs = jobs;
        _releases = releases;
        _makeMkv = makeMkv;
        _options = options;
        // A finished rip changes the release counts: don't wait out the cache.
        hub.Published += e =>
        {
            if (e.Type is RiparrEventTypes.RipCompleted or RiparrEventTypes.RipFailed or RiparrEventTypes.RipCanceled)
                _releaseCache = null;
        };
    }

    /// <summary>Riparr's version (the informational version without its "+commit" suffix).</summary>
    public static string Version { get; } = ReadVersion();

    public async Task<RiparrStatus> GetAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var drives = _monitor.GetStatuses();

        bool makeMkv;
        StatusReleaseCounts releases;
        await _gate.WaitAsync(ct);
        try
        {
            if (_makeMkvCache is not { } m || now - m.At > HealthTtl)
                _makeMkvCache = m = (await _makeMkv.IsAvailableAsync(ct), now);
            makeMkv = m.Available;

            if (_releaseCache is not { } r || now - r.At > ReleaseTtl)
                _releaseCache = r = (StatusComposer.CountReleases(await _releases.GetAllAsync(ct)), now);
            releases = r.Counts;
        }
        finally
        {
            _gate.Release();
        }

        return StatusComposer.Compose(
            Version,
            new StatusHealth(makeMkv, drives.Count > 0),
            Libraries(_options.CurrentValue),
            drives,
            _jobs.GetAll(),
            releases,
            now);
    }

    /// <summary>Free space on the movie and TV library roots. Both are listed even when they share a volume,
    /// so the integration's entities don't come and go with the folder layout.</summary>
    public static IReadOnlyList<StatusLibrary> Libraries(RiparrOptions options)
    {
        var floor = (long)(Math.Max(0, options.Output.MinFreeSpaceGb) * BytesPerGb);
        return
        [
            new StatusLibrary("movies", options.Output.MoviesPath, DiskSpace.FreeBytes(options.Output.MoviesPath), floor),
            new StatusLibrary("tv", options.Output.SeriesPath, DiskSpace.FreeBytes(options.Output.SeriesPath), floor),
        ];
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
