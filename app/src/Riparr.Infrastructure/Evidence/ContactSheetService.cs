using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Evidence;

/// <summary>
/// Makes and stores contact sheets for a release's ripped titles, under
/// <c>{DataPath}/evidence/{releaseId}/disc{NN}/title{NN}.jpg</c> (served by release id + disc + title —
/// never by client path). Best-effort throughout: a missing ffmpeg or an unreadable file just means
/// no sheet. One release at a time, so a burst of finished rips doesn't start a dozen ffmpegs.
/// </summary>
public sealed class ContactSheetService(
    IReleaseStore releases,
    IFrameExtractor frames,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<ContactSheetService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _running = new();

    /// <summary>Raised when a release starts or finishes generating (UI refresh).</summary>
    public event Action<Guid>? Changed;

    public string EvidenceRoot => Path.Combine(Path.GetFullPath(options.CurrentValue.DataPath), "evidence");

    public string ReleaseDirectory(Guid releaseId) => Path.Combine(EvidenceRoot, releaseId.ToString("N"));

    public string SheetPath(Guid releaseId, int discNumber, int titleIndex) =>
        Path.Combine(ReleaseDirectory(releaseId), $"disc{discNumber:00}", $"title{titleIndex:00}.jpg");

    public bool IsRunning(Guid releaseId) => _running.ContainsKey(releaseId);

    /// <summary>Generate sheets for every completed title that has a file on disk but no sheet yet.
    /// Returns how many were made.</summary>
    public async Task<int> GenerateAsync(Guid releaseId, CancellationToken ct = default)
    {
        if (!_running.TryAdd(releaseId, 0)) return 0;
        Changed?.Invoke(releaseId);
        var entered = false;
        try
        {
            await _gate.WaitAsync(ct);
            entered = true;
            var release = await releases.GetAsync(releaseId, ct);
            if (release is null) return 0;

            var made = new List<(int Disc, int Title)>();
            foreach (var disc in release.Discs)
            foreach (var title in disc.Titles.Where(NeedsSheet))
            {
                ct.ThrowIfCancellationRequested();
                var sheet = SheetPath(releaseId, disc.DiscNumber, title.Index);
                if (File.Exists(sheet) || await frames.CreateContactSheetAsync(title.OutputPath!, sheet, ct))
                    made.Add((disc.DiscNumber, title.Index));
            }

            if (made.Count > 0)
            {
                await releases.UpdateAsync(releaseId, r =>
                {
                    foreach (var (discNo, index) in made)
                    {
                        var t = r.Discs.FirstOrDefault(d => d.DiscNumber == discNo)?.Titles.FirstOrDefault(x => x.Index == index);
                        if (t is not null) t.HasContactSheet = true;
                    }
                }, ct);
            }
            logger.LogInformation("Made {Count} contact sheet(s) for release {Release}", made.Count, release.DisplayName);
            return made.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Contact sheet generation failed for release {ReleaseId}", releaseId);
            return 0;
        }
        finally
        {
            if (entered) _gate.Release();
            _running.TryRemove(releaseId, out _);
            Changed?.Invoke(releaseId);
        }
    }

    /// <summary>Remove the evidence of releases that no longer exist or have been promoted (their staged
    /// files are gone, and the sheets were only for naming them).</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(EvidenceRoot)) return 0;
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(EvidenceRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id) || IsRunning(id)) continue;
            var release = await releases.GetAsync(id, ct);
            if (release is not null && release.PromotedAt is null) continue;
            try
            {
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Couldn't remove evidence folder {Dir}", dir);
            }
        }
        return removed;
    }

    private static bool NeedsSheet(ReleaseTitle t) =>
        t is { RipStatus: RipJobStatus.Completed, HasContactSheet: false, OutputPath: { Length: > 0 } path }
        && File.Exists(path);
}
