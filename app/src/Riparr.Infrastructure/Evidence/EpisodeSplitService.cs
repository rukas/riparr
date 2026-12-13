using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Splitting;
using Riparr.Core.Tracks;
using Riparr.Core.Util;
using Riparr.Infrastructure.Status;

namespace Riparr.Infrastructure.Evidence;

/// <summary>
/// Finds ripped titles that hold several TV episodes back to back and splits them into one file per
/// episode. After an identify rip, <see cref="DetectAsync"/> reads each candidate's chapters, measures
/// every chapter mark (fades, silence), checks the DVD's episode menu and records a
/// <see cref="SplitProposal"/>; the user confirms it on the naming grid and <see cref="SplitAsync"/> cuts
/// the parts (a stream copy, next to the ripped file). Best-effort: a failure leaves the title as it was.
/// </summary>
public sealed class EpisodeSplitService(
    IReleaseStore releases,
    IEpisodeSplitTools tools,
    ContactSheetService sheets,
    ITmdbClient tmdb,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<EpisodeSplitService> logger,
    ISplitBoundaryJudge? judge = null) : IReleaseTaskSource
{
    private readonly ConcurrentDictionary<Guid, string> _running = new();

    /// <summary>Most chapter marks one title's check shows the AI (one request each).</summary>
    public const int MaxAiMarks = 24;

    /// <summary>Raised when a release's check or split starts, progresses or ends (UI refresh).</summary>
    public event Action<Guid>? Changed;

    public string TaskKind => "episode_split";

    public IReadOnlyDictionary<Guid, string> RunningTasks => _running.ToDictionary();

    public bool Enabled => options.CurrentValue.Features.EpisodeSplitting;

    /// <summary>What's happening for a release right now, or null.</summary>
    public string? ProgressFor(Guid releaseId) => _running.GetValueOrDefault(releaseId);

    /// <summary>The picture of the mark where an episode of a title starts (frames before and after it).</summary>
    public string MarkSheetPath(Guid releaseId, int discNumber, int titleIndex, int chapter) =>
        Path.ChangeExtension(sheets.SheetPath(releaseId, discNumber, titleIndex), $".mark{chapter:00}.jpg");

    private void Report(Guid releaseId, string text)
    {
        _running[releaseId] = text;
        Changed?.Invoke(releaseId);
    }

    /// <summary>
    /// Check a release's ripped titles for several episodes each and record what's found. Titles already
    /// split or already checked are left alone unless <paramref name="recheck"/>. With
    /// <paramref name="askAi"/> (and AI on), pictures of the likeliest marks go to the AI provider: the
    /// caller decides, since that sends frames off the machine. With <paramref name="only"/>, just that title
    /// is checked, even if it looks like a play-all or isn't a whole number of episodes long: the user picked
    /// it. Returns how many titles now carry a proposal.
    /// </summary>
    public async Task<int> DetectAsync(
        Guid releaseId, bool recheck = false, bool askAi = false, (int Disc, int Title)? only = null, CancellationToken ct = default)
    {
        if (!Enabled || !_running.TryAdd(releaseId, "Looking for episodes joined together")) return 0;
        Changed?.Invoke(releaseId);
        try
        {
            var release = await releases.GetAsync(releaseId, ct);
            if (release is null || IsMovie(release)) return 0;

            var episodeSeconds = await EpisodeSecondsAsync(release, ct);
            var preferred = TrackSelector.ParseLanguages(options.CurrentValue.Tracks.PreferredAudioLanguages);
            var found = new List<(int Disc, int Title, List<double> Starts, SplitProposal? Proposal)>();
            // Every ripped title a release-wide check looked at, even ones it passed over, so the set-wide
            // "check and name" button knows the check isn't needed for them again.
            var looked = new List<(int Disc, int Title)>();

            foreach (var disc in release.Discs)
            {
                var roles = PlaylistGraph.Classify(disc.DiscInfo.Titles, preferred);
                foreach (var title in disc.Titles.Where(t => t.RipStatus == RipJobStatus.Completed && !t.IsSplit))
                {
                    ct.ThrowIfCancellationRequested();
                    if (only is { } o && (disc.DiscNumber != o.Disc || title.Index != o.Title)) continue;
                    if (only is null && !title.SplitChecked) looked.Add((disc.DiscNumber, title.Index));
                    if (!recheck && title.ChapterStarts is not null) continue;
                    if (title.OutputPath is not { Length: > 0 } path || !File.Exists(path)) continue;
                    var seconds = DurationParser.ToSeconds(title.Duration) ?? 0;
                    // A play-all or duplicate of titles that exist on their own isn't split: its episodes
                    // are already there.
                    if (only is null && roles.GetValueOrDefault(title.Index)?.Redundant == true) continue;
                    if (only is null && !EpisodeSplitPlanner.IsCandidate(seconds, episodeSeconds)) continue;

                    Report(releaseId, $"Checking title {title.Index} for joined episodes");
                    var lt = disc.DiscInfo.Titles.FirstOrDefault(t => t.Index == title.Index);
                    var (starts, proposal) = await CheckTitleAsync(release, disc, title, path, seconds, episodeSeconds, lt, askAi, ct);
                    if (starts is not null) found.Add((disc.DiscNumber, title.Index, starts, proposal));
                }
            }

            if (found.Count > 0 || looked.Count > 0)
            {
                await releases.UpdateAsync(releaseId, r =>
                {
                    foreach (var (discNo, index) in looked)
                        if (r.Discs.FirstOrDefault(d => d.DiscNumber == discNo)?.Titles.FirstOrDefault(x => x.Index == index) is { } t)
                            t.SplitChecked = true;
                    foreach (var (discNo, index, starts, proposal) in found)
                    {
                        var t = r.Discs.FirstOrDefault(d => d.DiscNumber == discNo)?.Titles.FirstOrDefault(x => x.Index == index);
                        if (t is null || t.IsSplit) continue;
                        t.ChapterStarts = starts;
                        // Keep a dismissal: the user already said this title isn't several episodes.
                        if (t.SplitProposal is { Dismissed: true } && !recheck) continue;
                        t.SplitProposal = proposal;
                    }
                }, ct);
            }
            var proposed = found.Count(f => f.Proposal is not null);
            logger.LogInformation("Episode split check for {Release}: {Checked} title(s) checked, {Proposed} look like several episodes",
                release.DisplayName, found.Count, proposed);
            return proposed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Episode split check failed for release {ReleaseId}", releaseId);
            return 0;
        }
        finally
        {
            _running.TryRemove(releaseId, out _);
            Changed?.Invoke(releaseId);
        }
    }

    private async Task<(List<double>? Starts, SplitProposal? Proposal)> CheckTitleAsync(
        Release release, ReleaseDisc disc, ReleaseTitle title, string path, double seconds, double? episodeSeconds,
        LocalTitle? local, bool askAi, CancellationToken ct)
    {
        var raw = await tools.ReadChapterStartsAsync(path, ct);
        if (raw is null) return (null, null);
        var starts = EpisodeSplitPlanner.CleanStarts(raw, seconds);
        if (starts.Count < 2) return ([.. raw], null);

        IReadOnlyList<int>? menu = null;
        if (options.CurrentValue.Features.DiscHints && disc.Hints?.Dvd is { } dvd && int.TryParse(local?.OriginalTitleId, out var dvdTitle))
            menu = EpisodeSplitPlanner.MenuEpisodeStarts(dvd, dvdTitle, starts.Count);

        // Every mark is measured (about a second each): the planner judges each one against the rest.
        var signals = new Dictionary<int, BoundarySignal>();
        for (var c = 2; c <= starts.Count; c++)
            if (await tools.MeasureMarkAsync(path, c, starts[c - 1], ct) is { } s)
                signals[c] = s;

        var input = new SplitInput(seconds, starts, episodeSeconds, MenuStarts: menu, Signals: signals);
        var plan = EpisodeSplitPlanner.Plan(input);

        // The AI looks only at the marks worth asking about, then the plan is made again with its answers.
        if (askAi && judge is { Enabled: true } && plan is not { Source: "menu" })
            plan = await JudgeAsync(release, disc, title, path, seconds, input, plan, ct) ?? plan;

        if (plan is null) return ([.. raw], null);

        foreach (var part in plan.Parts.Skip(1))
            await tools.CreateBoundarySheetAsync(path, part.Start, seconds,
                MarkSheetPath(release.Id, disc.DiscNumber, title.Index, part.FirstChapter), ct);

        return ([.. raw], new SplitProposal
        {
            StartChapters = [.. plan.StartChapters],
            PartSeconds = [.. plan.Parts.Select(p => Math.Round(p.Seconds, 3))],
            Source = plan.Source,
            Confidence = plan.Confidence,
            Reason = plan.Reason,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    // The AI is shown the chosen marks and the best alternatives (by the local score), each as a picture
    // of the frames either side; a mark it was asked about carries its answer into the second plan.
    private async Task<SplitPlan?> JudgeAsync(
        Release release, ReleaseDisc disc, ReleaseTitle title, string path, double seconds, SplitInput input,
        SplitPlan? plan, CancellationToken ct)
    {
        var starts = input.ChapterStarts;
        var scores = EpisodeSplitPlanner.MarkScores(starts, seconds, input.Signals);
        var chosen = plan?.StartChapters.Skip(1).ToList() ?? [];
        // The chosen marks, then the ones any plausible episode count would use (and their neighbours), then
        // the strongest of the rest: at least twice as many runners-up as chosen marks, at most MaxAiMarks.
        var worth = EpisodeSplitPlanner.MarksWorthAsking(input, MaxAiMarks);
        var limit = Math.Min(MaxAiMarks, Math.Max(Math.Max(4, 3 * chosen.Count), chosen.Union(worth).Count()));
        var ask = chosen.Concat(worth).Concat(scores.OrderByDescending(kv => kv.Value).Select(kv => kv.Key))
            .Distinct()
            .Take(limit)
            .ToList();

        var signals = input.Signals?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? [];
        var asked = 0;
        foreach (var chapter in ask)
        {
            Report(release.Id, $"Asking the AI about chapter {chapter} of title {title.Index}");
            var sheet = MarkSheetPath(release.Id, disc.DiscNumber, title.Index, chapter);
            if (!File.Exists(sheet) && !await tools.CreateBoundarySheetAsync(path, starts[chapter - 1], seconds, sheet, ct)) continue;
            var answer = await judge!.JudgeAsync(await File.ReadAllBytesAsync(sheet, ct),
                new BoundaryQuestion(release.MediaTitle ?? release.DisplayName, title.Index, chapter, starts[chapter - 1], seconds), ct);
            if (answer is null) continue;
            asked++;
            var s = signals.GetValueOrDefault(chapter) ?? new BoundarySignal(chapter, 0, 0);
            signals[chapter] = s with { AiEnding = answer.Ending, AiBeginning = answer.Beginning };
        }
        return asked == 0 ? plan : EpisodeSplitPlanner.Plan(input with { Signals = signals });
    }

    /// <summary>
    /// Cut a title into one file per episode, starting at <paramref name="startChapters"/> (1 first), and
    /// record the parts. Any part that fails is cleaned up and the title is left unsplit.
    /// </summary>
    public async Task<(bool Ok, string? Error)> SplitAsync(
        Guid releaseId, int discNumber, int titleIndex, IReadOnlyList<int> startChapters, CancellationToken ct = default)
    {
        if (!_running.TryAdd(releaseId, $"Splitting title {titleIndex}")) return (false, "Something else is running for this release.");
        Changed?.Invoke(releaseId);
        var made = new List<string>();
        try
        {
            var release = await releases.GetAsync(releaseId, ct);
            var title = release?.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)?.Titles.FirstOrDefault(t => t.Index == titleIndex);
            if (title is null) return (false, "Title not found.");
            if (title.IsSplit) return (false, "This title is already split.");
            if (title.OutputPath is not { Length: > 0 } path || !File.Exists(path)) return (false, "The ripped file isn't there any more.");

            var seconds = DurationParser.ToSeconds(title.Duration) ?? 0;
            var raw = title.ChapterStarts ?? await tools.ReadChapterStartsAsync(path, ct) ?? [];
            var starts = EpisodeSplitPlanner.CleanStarts(raw, seconds);
            if (EpisodeSplitPlanner.FromStarts(startChapters, starts, seconds) is not { Count: >= 2 } parts)
                return (false, "Those chapters don't split the title into episodes.");

            var titleParts = TitleSplit.CreateParts(title, parts);
            foreach (var part in titleParts)
            {
                Report(releaseId, $"Splitting title {titleIndex}: episode {part.Number} of {titleParts.Count}");
                var target = TitleSplit.PartPath(path, part.Number);
                var last = part.Number == titleParts.Count;
                if (!await tools.CutAsync(path, part.StartSeconds, last ? null : part.EndSeconds, seconds, raw, target, ct))
                    return (false, $"ffmpeg couldn't cut episode {part.Number}.");
                made.Add(target);
                part.OutputPath = target;
            }

            await releases.UpdateAsync(releaseId, r =>
            {
                var t = r.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)?.Titles.FirstOrDefault(x => x.Index == titleIndex);
                if (t is null) return;
                t.ChapterStarts ??= [.. raw];
                t.Parts = titleParts;
                TitleSplit.SyncTitle(t);
            }, ct);
            made.Clear();
            logger.LogInformation("Split title {Title} of {Release} into {Count} episodes at chapters {Chapters}",
                titleIndex, release!.DisplayName, titleParts.Count, string.Join(", ", startChapters));
            // Each episode gets its own contact sheet (and dialogue sample) for naming, in the background.
            if (options.CurrentValue.Features.ContactSheets)
                _ = Task.Run(() => sheets.GenerateAsync(releaseId), CancellationToken.None);
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Splitting title {Title} of release {ReleaseId} failed", titleIndex, releaseId);
            return (false, ex.Message);
        }
        finally
        {
            foreach (var file in made) TryDelete(file);
            _running.TryRemove(releaseId, out _);
            Changed?.Invoke(releaseId);
        }
    }

    /// <summary>Undo a split: delete the part files and keep the title whole again.</summary>
    public async Task<bool> UnsplitAsync(Guid releaseId, int discNumber, int titleIndex, CancellationToken ct = default)
    {
        var release = await releases.GetAsync(releaseId, ct);
        var title = release?.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)?.Titles.FirstOrDefault(t => t.Index == titleIndex);
        if (title is null || !title.IsSplit) return false;
        // Parts already promoted live in the library now; only staged ones are removed.
        if (release!.PromotedAt is not null) return false;
        foreach (var part in title.Parts)
            if (part.OutputPath is { } p && p != title.OutputPath) TryDelete(p);
        await releases.UpdateAsync(releaseId, r =>
        {
            var t = r.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)?.Titles.FirstOrDefault(x => x.Index == titleIndex);
            if (t is null) return;
            t.Parts = [];
            t.DiscDbName = null;
        }, ct);
        Changed?.Invoke(releaseId);
        return true;
    }

    /// <summary>Hide a title's proposal: the user says it isn't several episodes.</summary>
    public Task DismissAsync(Guid releaseId, int discNumber, int titleIndex, CancellationToken ct = default) =>
        releases.UpdateAsync(releaseId, r =>
        {
            var t = r.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)?.Titles.FirstOrDefault(x => x.Index == titleIndex);
            if (t?.SplitProposal is { } p) p.Dismissed = true;
        }, ct);

    // A movie disc's long titles are features and galleries, not joined episodes.
    private static bool IsMovie(Release release) =>
        string.Equals(release.MediaType, "Movie", StringComparison.OrdinalIgnoreCase);

    /// <summary>The release's typical episode length: TMDB's runtimes for the season when the show and the
    /// season are known, else the median of its own episode-length titles, else null (the marks decide the
    /// count).</summary>
    private async Task<double?> EpisodeSecondsAsync(Release release, CancellationToken ct)
    {
        if (tmdb.IsConfigured && release.TmdbId is { Length: > 0 } tvId && release.IsSeries
            && ReleaseSeason.Find(release) is { } guess)
        {
            try
            {
                var season = await tmdb.GetSeasonAsync(tvId, guess.Season, ct);
                var runtimes = season?.Episodes.Select(e => e.RuntimeMinutes).OfType<int>().Where(m => m > 0)
                    .Select(m => m * 60.0).ToList();
                if (runtimes is { Count: > 0 } && EpisodeSplitPlanner.TypicalEpisodeSeconds([.. runtimes, .. runtimes]) is { } fromTmdb)
                    return fromTmdb;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogDebug(ex, "TMDB season lookup for episode lengths failed");
            }
        }
        return EpisodeSplitPlanner.TypicalEpisodeSeconds(release.Discs.SelectMany(d => d.Titles)
            .Where(t => t.RipStatus == RipJobStatus.Completed)
            .Select(t => (double)(DurationParser.ToSeconds(t.Duration) ?? 0)));
    }

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't delete {File}", path);
        }
    }
}
