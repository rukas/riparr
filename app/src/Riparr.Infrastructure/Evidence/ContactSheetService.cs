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
    ILogger<ContactSheetService> logger,
    ISpeechTranscriber? speech = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Releases being worked on, with what's happening now ("Making contact sheets (3 of 30)").
    private readonly ConcurrentDictionary<Guid, string> _running = new();

    /// <summary>Raised when a release starts, progresses or finishes generating (UI refresh).</summary>
    public event Action<Guid>? Changed;

    public string EvidenceRoot => Path.Combine(Path.GetFullPath(options.CurrentValue.DataPath), "evidence");

    public string ReleaseDirectory(Guid releaseId) => Path.Combine(EvidenceRoot, releaseId.ToString("N"));

    public string SheetPath(Guid releaseId, int discNumber, int titleIndex) =>
        Path.Combine(ReleaseDirectory(releaseId), $"disc{discNumber:00}", $"title{titleIndex:00}.jpg");

    /// <summary>Rendered subtitle strip (bitmap subtitles).</summary>
    public string SubtitleSheetPath(Guid releaseId, int discNumber, int titleIndex) =>
        Path.ChangeExtension(SheetPath(releaseId, discNumber, titleIndex), ".subs.jpg");

    /// <summary>Dialogue text (text subtitles).</summary>
    public string DialoguePath(Guid releaseId, int discNumber, int titleIndex) =>
        Path.ChangeExtension(SheetPath(releaseId, discNumber, titleIndex), ".subs.txt");

    /// <summary>Titles shorter than this aren't worth a subtitle sample (it's for telling episodes apart).</summary>
    private const int MinSubtitleSeconds = 180;

    public bool IsRunning(Guid releaseId) => _running.ContainsKey(releaseId);

    /// <summary>What generation is doing for a release right now, or null when it isn't running.</summary>
    public string? ProgressFor(Guid releaseId) => _running.GetValueOrDefault(releaseId);

    private void Report(Guid releaseId, string text)
    {
        _running[releaseId] = text;
        Changed?.Invoke(releaseId);
    }

    /// <summary>Generate sheets for every completed title that has a file on disk but no sheet yet.
    /// Returns how many were made.</summary>
    public async Task<int> GenerateAsync(Guid releaseId, CancellationToken ct = default)
    {
        if (!_running.TryAdd(releaseId, "Waiting to make contact sheets"))
        {
            // A pass for this release is already running (another of its discs finished meanwhile) and it
            // only covers the titles it started with: wait it out, then make a pass for this disc's titles.
            while (_running.ContainsKey(releaseId)) await Task.Delay(500, ct);
            return await GenerateAsync(releaseId, ct);
        }
        Changed?.Invoke(releaseId);
        var entered = false;
        try
        {
            await _gate.WaitAsync(ct);
            entered = true;
            var release = await releases.GetAsync(releaseId, ct);
            if (release is null) return 0;

            var made = new List<(int Disc, int Title)>();
            var sampled = new List<(int Disc, int Title)>();
            // Dialogue is only gathered for AI suggestions, so it needs both switches.
            var episodic = options.CurrentValue.Features.DialogueSamples && options.CurrentValue.Ai.Enabled && IsEpisodic(release);
            var preferred = Core.Tracks.TrackSelector.ParseLanguages(options.CurrentValue.Tracks.PreferredAudioLanguages);
            var work = release.Discs
                .SelectMany(d => d.Titles.Where(t => t.RipStatus == RipJobStatus.Completed
                                                     && t.OutputPath is { Length: > 0 } p && File.Exists(p))
                    .Select(t => (Disc: d, Title: t)))
                .ToList();
            var sheetsToMake = work.Count(w => !w.Title.HasContactSheet);
            var toSample = episodic ? work.Count(w => !w.Title.SubtitlesSampled && Seconds(w.Title.Duration) >= MinSubtitleSeconds) : 0;
            foreach (var (disc, title) in work)
            {
                ct.ThrowIfCancellationRequested();
                if (!title.HasContactSheet)
                {
                    Report(releaseId, $"Making contact sheets ({made.Count + 1} of {sheetsToMake})");
                    var sheet = SheetPath(releaseId, disc.DiscNumber, title.Index);
                    if (File.Exists(sheet) || await frames.CreateContactSheetAsync(title.OutputPath!, sheet, ct))
                        made.Add((disc.DiscNumber, title.Index));
                }
                if (episodic && !title.SubtitlesSampled && Seconds(title.Duration) >= MinSubtitleSeconds)
                {
                    Report(releaseId, $"Sampling dialogue ({sampled.Count + 1} of {toSample})");
                    var sample = await frames.SampleSubtitlesAsync(
                        title.OutputPath!, SubtitleSheetPath(releaseId, disc.DiscNumber, title.Index), preferred, ct);
                    var text = sample?.Text;
                    // No subtitles at all: fall back to local speech-to-text when a model is configured.
                    if (sample is null && speech is { Enabled: true })
                    {
                        Report(releaseId, $"Transcribing dialogue ({sampled.Count + 1} of {toSample})");
                        text = await speech.TranscribeAsync(title.OutputPath!, Seconds(title.Duration), ct);
                    }
                    if (text is { Length: > 0 })
                        await File.WriteAllTextAsync(DialoguePath(releaseId, disc.DiscNumber, title.Index), text, ct);
                    sampled.Add((disc.DiscNumber, title.Index));
                }
            }

            if (made.Count > 0 || sampled.Count > 0)
            {
                await releases.UpdateAsync(releaseId, r =>
                {
                    ReleaseTitle? Find(int discNo, int index) =>
                        r.Discs.FirstOrDefault(d => d.DiscNumber == discNo)?.Titles.FirstOrDefault(x => x.Index == index);
                    foreach (var (discNo, index) in made)
                        if (Find(discNo, index) is { } t) t.HasContactSheet = true;
                    foreach (var (discNo, index) in sampled)
                        if (Find(discNo, index) is { } t) t.SubtitlesSampled = true;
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
                continue;
            }
            // A promoted release stays listed: its titles mustn't keep pointing at sheets that are gone.
            if (release is not null)
                await releases.UpdateAsync(id, r =>
                {
                    foreach (var t in r.Discs.SelectMany(d => d.Titles))
                    {
                        t.HasContactSheet = false;
                        t.SubtitlesSampled = false;
                    }
                }, ct);
        }
        return removed;
    }

    /// <summary>A TV release, or one shaped like one (several distinct episode-length titles).</summary>
    // Dialogue samples only help match TV episodes, so a release typed as a Movie never needs them (a movie
    // disc's long galleries and play-alls would otherwise pass for episodes); untyped ones go by lengths.
    public static bool IsEpisodic(Release release) =>
        string.Equals(release.MediaType, "Series", StringComparison.OrdinalIgnoreCase)
        || !string.Equals(release.MediaType, "Movie", StringComparison.OrdinalIgnoreCase)
        && Core.Identify.ReleaseEvidence.LooksEpisodic(release.Discs
            .SelectMany(d => d.Titles.Where(t => t.RipStatus == RipJobStatus.Completed))
            .Select(t => (int?)Seconds(t.Duration)));

    private static int Seconds(string duration) => Core.Util.DurationParser.ToSeconds(duration) ?? 0;
}
