using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Status;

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
    ISpeechTranscriber? speech = null) : IReleaseTaskSource
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Releases being worked on, with what's happening now ("Making contact sheets (3 of 30)").
    private readonly ConcurrentDictionary<Guid, string> _running = new();

    /// <summary>Raised when a release starts, progresses or finishes generating (UI refresh).</summary>
    public event Action<Guid>? Changed;

    public string TaskKind => "contact_sheets";

    public IReadOnlyDictionary<Guid, string> RunningTasks => _running.ToDictionary();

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

    /// <summary>The sheet of one episode of a split title (<c>title00.part2.jpg</c>), or the title's own
    /// when <paramref name="part"/> is null; the subtitle strip and dialogue follow the same pattern.</summary>
    public string SheetPath(Guid releaseId, int discNumber, int titleIndex, int? part) =>
        part is int p ? Path.ChangeExtension(SheetPath(releaseId, discNumber, titleIndex), $".part{p}.jpg") : SheetPath(releaseId, discNumber, titleIndex);

    public string SubtitleSheetPath(Guid releaseId, int discNumber, int titleIndex, int? part) =>
        Path.ChangeExtension(SheetPath(releaseId, discNumber, titleIndex, part), ".subs.jpg");

    public string DialoguePath(Guid releaseId, int discNumber, int titleIndex, int? part) =>
        Path.ChangeExtension(SheetPath(releaseId, discNumber, titleIndex, part), ".subs.txt");

    // One file to make a sheet / sample dialogue for: a ripped title, or one episode of a split title.
    private sealed record Item(int Disc, int Title, int? Part, string Path, int Seconds, bool HasSheet, bool Sampled);

    private static IEnumerable<Item> Items(Release release) =>
        release.Discs.SelectMany(d => d.Titles
            .Where(t => t.RipStatus == RipJobStatus.Completed)
            .SelectMany(t => t.IsSplit
                ? t.Parts.Where(p => p.OutputPath is { Length: > 0 })
                    .Select(p => new Item(d.DiscNumber, t.Index, p.Number, p.OutputPath!,
                        (int)(p.EndSeconds - p.StartSeconds), p.HasContactSheet, p.SubtitlesSampled))
                : t.OutputPath is { Length: > 0 } path
                    ? [new Item(d.DiscNumber, t.Index, null, path, Seconds(t.Duration), t.HasContactSheet, t.SubtitlesSampled)]
                    : []));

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

            var made = new List<Item>();
            var sampled = new List<Item>();
            // Dialogue is only gathered for AI suggestions, so it needs both switches.
            var episodic = options.CurrentValue.Features.DialogueSamples && options.CurrentValue.Ai.Enabled && IsEpisodic(release);
            var preferred = Core.Tracks.TrackSelector.ParseLanguages(options.CurrentValue.Tracks.PreferredAudioLanguages);
            var work = Items(release).Where(i => File.Exists(i.Path)).ToList();
            var sheetsToMake = work.Count(w => !w.HasSheet);
            var toSample = episodic ? work.Count(w => !w.Sampled && w.Seconds >= MinSubtitleSeconds) : 0;
            foreach (var item in work)
            {
                ct.ThrowIfCancellationRequested();
                if (!item.HasSheet)
                {
                    Report(releaseId, $"Making contact sheets ({made.Count + 1} of {sheetsToMake})");
                    var sheet = SheetPath(releaseId, item.Disc, item.Title, item.Part);
                    if (File.Exists(sheet) || await frames.CreateContactSheetAsync(item.Path, sheet, ct))
                        made.Add(item);
                }
                if (episodic && !item.Sampled && item.Seconds >= MinSubtitleSeconds)
                {
                    Report(releaseId, $"Sampling dialogue ({sampled.Count + 1} of {toSample})");
                    var sample = await frames.SampleSubtitlesAsync(
                        item.Path, SubtitleSheetPath(releaseId, item.Disc, item.Title, item.Part), preferred, ct);
                    var text = sample?.Text;
                    // No subtitles at all: fall back to local speech-to-text when a model is configured.
                    if (sample is null && speech is { Enabled: true })
                    {
                        Report(releaseId, $"Transcribing dialogue ({sampled.Count + 1} of {toSample})");
                        text = await speech.TranscribeAsync(item.Path, item.Seconds, ct);
                    }
                    if (text is { Length: > 0 })
                        await File.WriteAllTextAsync(DialoguePath(releaseId, item.Disc, item.Title, item.Part), text, ct);
                    sampled.Add(item);
                }
            }

            if (made.Count > 0 || sampled.Count > 0)
            {
                await releases.UpdateAsync(releaseId, r =>
                {
                    void Mark(Item item, bool sheet)
                    {
                        var t = r.Discs.FirstOrDefault(d => d.DiscNumber == item.Disc)?.Titles.FirstOrDefault(x => x.Index == item.Title);
                        if (t is null) return;
                        if (item.Part is int number)
                        {
                            if (t.Parts.FirstOrDefault(p => p.Number == number) is not { } part) return;
                            if (sheet) part.HasContactSheet = true;
                            else part.SubtitlesSampled = true;
                        }
                        else if (sheet) t.HasContactSheet = true;
                        else t.SubtitlesSampled = true;
                    }
                    foreach (var item in made) Mark(item, sheet: true);
                    foreach (var item in sampled) Mark(item, sheet: false);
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
                        foreach (var part in t.Parts)
                        {
                            part.HasContactSheet = false;
                            part.SubtitlesSampled = false;
                        }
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
        && Core.Identify.ReleaseEvidence.LooksEpisodic(Items(release).Select(i => (int?)i.Seconds));

    private static int Seconds(string duration) => Core.Util.DurationParser.ToSeconds(duration) ?? 0;
}
