using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Identify;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Tracks;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Status;

namespace Riparr.Infrastructure.Identify;

/// <summary>
/// The "Suggest names" pipeline for a stored release: gather the evidence (contact sheets, playlist
/// graph, disc hints, TMDB candidates), ask the <see cref="IDiscIdentifier"/>, and record the proposals
/// on the release's titles. Applying them to the editable names is the caller's choice
/// (<see cref="ProposalApplier"/>), except for the opt-in auto-apply after an identify rip.
/// </summary>
public sealed partial class AiIdentifyService(
    IReleaseStore releases,
    IDiscIdentifier identifier,
    ContactSheetService sheets,
    ITmdbClient tmdb,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<AiIdentifyService> logger) : IReleaseTaskSource
{
    private readonly ConcurrentDictionary<Guid, string> _status = new();

    /// <summary>Raised when a release's run starts, progresses or ends.</summary>
    public event Action<Guid>? Changed;

    public string TaskKind => "ai_identify";

    public IReadOnlyDictionary<Guid, string> RunningTasks => _status.ToDictionary();

    public bool Enabled => options.CurrentValue.Ai.Enabled;

    public ResolvedAiSettings Settings => AiProviders.Resolve(options.CurrentValue.Ai);

    // ---- Availability (for Health) ----

    /// <summary>The latest word on whether the provider works: a check, or a real suggestion run.</summary>
    public sealed record AiAvailability(bool Ok, string Message, DateTimeOffset At, bool FromSuggestion);

    /// <summary>How long an answer stands before Health checks again.</summary>
    public static readonly TimeSpan AvailabilityMaxAge = TimeSpan.FromMinutes(5);

    private AiAvailability? _availability;
    private string? _availabilityFor;

    /// <summary>Raised when <see cref="Availability"/> changes.</summary>
    public event Action? AvailabilityChanged;

    // An answer only stands for the provider, URL, model and key it was got with.
    private string AvailabilityKey => Settings is var s ? $"{s.Provider.Name}|{s.BaseUrl}|{s.Model}|{s.ApiKey}" : "";

    /// <summary>The last recorded availability for the current settings, or null.</summary>
    public AiAvailability? Availability => _availabilityFor == AvailabilityKey ? _availability : null;

    /// <summary>The last answer while it's fresh, else a new check (<see cref="CheckProviderAsync"/>).</summary>
    public async Task<AiAvailability> GetAvailabilityAsync(bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && Availability is { } known && DateTimeOffset.UtcNow - known.At < AvailabilityMaxAge) return known;
        var (ok, message) = await CheckProviderAsync(ct);
        return NoteAvailability(ok, message, fromSuggestion: false);
    }

    private AiAvailability NoteAvailability(bool ok, string message, bool fromSuggestion)
    {
        var availability = new AiAvailability(ok, message, DateTimeOffset.UtcNow, fromSuggestion);
        _availabilityFor = AvailabilityKey;
        _availability = availability;
        AvailabilityChanged?.Invoke();
        return availability;
    }

    /// <summary>Health check: can we reach the provider, and does it list the configured model?</summary>
    public async Task<(bool Ok, string Message)> CheckProviderAsync(CancellationToken ct = default)
    {
        var settings = Settings;
        if (settings.Problem is { } problem) return (false, problem);
        try
        {
            var models = (await ModelClient(settings).GetModelsAsync(ct)).Value.Select(m => m.Id).ToList();
            var model = settings.Model!;
            return models.Any(id => id == model || id.EndsWith("/" + model, StringComparison.Ordinal))
                ? (true, $"{settings.Provider.Name} reachable · {model}")
                : (false, $"{settings.Provider.Name} reachable, but it doesn't list model {model}.");
        }
        catch (Exception ex) when (ex is System.ClientModel.ClientResultException or HttpRequestException or TaskCanceledException)
        {
            return (false, OpenAiCompatibleIdentifier.Describe(ex));
        }
    }

    /// <summary>
    /// The provider's models that could name titles (<see cref="AiModelList.ForNaming"/>), for the Settings
    /// dropdown; or why they couldn't be listed. Needs only the base URL and key, not a model.
    /// </summary>
    public async Task<(IReadOnlyList<string> Models, string? Error)> ListModelsAsync(CancellationToken ct = default)
    {
        var settings = Settings;
        if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _)) return ([], "set a base URL first.");
        if (settings.ApiKey is null && settings.Provider.KeyEnvVar is not null) return ([], "add an API key first.");
        try
        {
            var ids = (await ModelClient(settings).GetModelsAsync(ct)).Value.Select(m => m.Id);
            return (AiModelList.ForNaming(ids, settings.Provider.DefaultModel), null);
        }
        catch (Exception ex) when (ex is System.ClientModel.ClientResultException or HttpRequestException or TaskCanceledException)
        {
            return ([], OpenAiCompatibleIdentifier.Describe(ex));
        }
    }

    private static OpenAI.Models.OpenAIModelClient ModelClient(ResolvedAiSettings settings) =>
        new OpenAI.OpenAIClient(
                new System.ClientModel.ApiKeyCredential(settings.ApiKey ?? "none"),
                new OpenAI.OpenAIClientOptions { Endpoint = new Uri(settings.BaseUrl), NetworkTimeout = TimeSpan.FromSeconds(20) })
            .GetOpenAIModelClient();

    /// <summary>Progress text while a run is going, else null.</summary>
    public string? StatusFor(Guid releaseId) => _status.GetValueOrDefault(releaseId);

    /// <param name="discNumber">Only that disc's titles (the others are still named for context); null for all.</param>
    public async Task<ReleaseEvidence?> BuildEvidenceAsync(Guid releaseId, int? discNumber = null, CancellationToken ct = default)
    {
        var release = await releases.GetAsync(releaseId, ct);
        return release is null ? null : await BuildEvidenceAsync(release, discNumber, ct);
    }

    public async Task<ReleaseEvidence> BuildEvidenceAsync(Release release, int? discNumber = null, CancellationToken ct = default)
    {
        var preferred = TrackSelector.ParseLanguages(options.CurrentValue.Tracks.PreferredAudioLanguages);
        var titles = new List<TitleEvidence>();
        var hints = new List<string>();
        var discNames = new List<string>();

        foreach (var disc in release.Discs.OrderBy(d => d.DiscNumber))
        {
            discNames.Add($"Disc {disc.DiscNumber}: {disc.DiscName} ({disc.Format})");
            if (discNumber is int only && disc.DiscNumber != only) continue;
            var local = disc.DiscInfo.Titles.ToDictionary(t => t.Index);
            var features = options.CurrentValue.Features;
            var roles = features.PlaylistGraph
                ? PlaylistGraph.Classify(disc.DiscInfo.Titles, preferred)
                : new Dictionary<int, TitleRole>();
            var hintsOn = features.DiscHints;

            if (hintsOn && disc.Hints?.BluRay is { } bd)
            {
                if (bd.Title is { } name) hints.Add($"Disc {disc.DiscNumber} metadata title: {name}");
                if (bd.Metadata.FirstOrDefault(m => m.SetCount > 1) is { SetNumber: int n, SetCount: int of })
                    hints.Add($"Disc {disc.DiscNumber} metadata: disc {n} of {of}");
                hints.AddRange(bd.AuthoringStrings);
            }

            foreach (var t in disc.Titles.Where(t => t.RipStatus == RipJobStatus.Completed).OrderBy(t => t.Index))
            {
                local.TryGetValue(t.Index, out var lt);
                // A split title is looked at episode by episode: each has its own file, sheet and dialogue.
                if (t.IsSplit)
                {
                    foreach (var part in t.Parts.OrderBy(p => p.Number))
                    {
                        var (partSheet, partSubs, partDialogue) = await ReadEvidenceAsync(
                            release.Id, disc.DiscNumber, t.Index, part.Number,
                            features.ContactSheets && part.HasContactSheet, features.DialogueSamples && part.SubtitlesSampled, ct);
                        titles.Add(new TitleEvidence(
                            disc.DiscNumber, t.Index, part.Duration, (int)(part.EndSeconds - part.StartSeconds), "",
                            part.LastChapter - part.FirstChapter + 1,
                            string.IsNullOrEmpty(t.SourceFile) ? null : t.SourceFile, null, null, null,
                            lt is null ? [] : TrackSelector.DistinctLanguages(lt.Tracks, TrackType.Audio).ToList(),
                            partSheet, partSubs, partDialogue, part.Number));
                    }
                    continue;
                }
                var sheetPath = sheets.SheetPath(release.Id, disc.DiscNumber, t.Index);
                byte[]? sheet = null;
                if (features.ContactSheets && t.HasContactSheet && File.Exists(sheetPath))
                {
                    try { sheet = await File.ReadAllBytesAsync(sheetPath, ct); }
                    catch (IOException ex) { logger.LogDebug(ex, "Couldn't read contact sheet {Path}", sheetPath); }
                }

                string? menu = null;
                if (hintsOn && disc.Hints?.Dvd is { } dvd && int.TryParse(lt?.OriginalTitleId, out var dvdTitle))
                    menu = dvd.MenuSummary(dvdTitle);

                byte[]? subtitles = null;
                string? dialogue = null;
                if (features.DialogueSamples && t.SubtitlesSampled)
                {
                    var subsPath = sheets.SubtitleSheetPath(release.Id, disc.DiscNumber, t.Index);
                    var textPath = sheets.DialoguePath(release.Id, disc.DiscNumber, t.Index);
                    try
                    {
                        if (File.Exists(subsPath)) subtitles = await File.ReadAllBytesAsync(subsPath, ct);
                        if (File.Exists(textPath)) dialogue = await File.ReadAllTextAsync(textPath, ct);
                    }
                    catch (IOException ex) { logger.LogDebug(ex, "Couldn't read subtitle sample for {Title}", t.Index); }
                }

                titles.Add(new TitleEvidence(
                    disc.DiscNumber, t.Index, t.Duration, lt?.DurationSeconds, t.DisplaySize, t.Chapters,
                    string.IsNullOrEmpty(t.SourceFile) ? null : t.SourceFile,
                    hintsOn && lt is { Comment.Length: > 0, SourceFile.Length: > 0 } ? lt.Comment : null,
                    roles.GetValueOrDefault(t.Index),
                    menu,
                    lt is null ? [] : TrackSelector.DistinctLanguages(lt.Tracks, TrackType.Audio).ToList(),
                    sheet, subtitles, dialogue));
            }
        }

        return new ReleaseEvidence(
            release.MediaTitle ?? release.DisplayName, release.Year, release.MediaType, discNames, titles,
            hints.Distinct().ToList(), await TmdbCandidatesAsync(release, ct), await EpisodesAsync(release, ct));
    }

    // A title's (or split-off episode's) stored contact sheet, subtitle strip and dialogue, when there are any.
    private async Task<(byte[]? Sheet, byte[]? Subtitles, string? Dialogue)> ReadEvidenceAsync(
        Guid releaseId, int discNumber, int titleIndex, int? part, bool hasSheet, bool sampled, CancellationToken ct)
    {
        byte[]? sheet = null, subtitles = null;
        string? dialogue = null;
        try
        {
            var sheetPath = sheets.SheetPath(releaseId, discNumber, titleIndex, part);
            if (hasSheet && File.Exists(sheetPath)) sheet = await File.ReadAllBytesAsync(sheetPath, ct);
            if (sampled)
            {
                var subsPath = sheets.SubtitleSheetPath(releaseId, discNumber, titleIndex, part);
                var textPath = sheets.DialoguePath(releaseId, discNumber, titleIndex, part);
                if (File.Exists(subsPath)) subtitles = await File.ReadAllBytesAsync(subsPath, ct);
                if (File.Exists(textPath)) dialogue = await File.ReadAllTextAsync(textPath, ct);
            }
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Couldn't read evidence for title {Title} part {Part}", titleIndex, part);
        }
        return (sheet, subtitles, dialogue);
    }

    /// <summary>A TV release's TMDB episode list for the season it names (<see cref="ReleaseSeason.Find"/>).
    /// None when it names no season: another season's episodes would only mislead.</summary>
    private async Task<IReadOnlyList<string>?> EpisodesAsync(Release release, CancellationToken ct)
    {
        if (!tmdb.IsConfigured || release.TmdbId is not { Length: > 0 } tvId
            || !string.Equals(release.MediaType, "Series", StringComparison.OrdinalIgnoreCase)
            || ReleaseSeason.Find(release) is not { } guess)
            return null;

        try
        {
            var found = await tmdb.GetSeasonAsync(tvId, guess.Season, ct);
            return found?.Episodes.Select(e =>
                    $"S{found.Number:00}E{e.Number:00} \"{e.Name}\" ({e.RuntimeMinutes?.ToString() ?? "?"} min): {e.Overview}")
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "TMDB season lookup failed");
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> TmdbCandidatesAsync(Release release, CancellationToken ct)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(release.TmdbId)) candidates.Add($"Chosen by the user: TMDB {release.MediaType ?? "title"} {release.TmdbId}");
        if (!tmdb.IsConfigured || string.IsNullOrWhiteSpace(release.MediaTitle)) return candidates;
        try
        {
            var search = await tmdb.SearchAsync(release.MediaTitle, release.MediaType, ct);
            candidates.AddRange(search.Hits.Take(5).Select(h => $"{h.Title}{(h.Year is int y ? $" ({y})" : "")} [{h.MediaType}, TMDB {h.Id}]"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "TMDB search for AI evidence failed");
        }
        return candidates;
    }

    /// <summary>Run the identifier for a release - or one of its discs - and record its proposals (other
    /// discs' proposals are left as they are). Doesn't touch the names.</summary>
    public async Task<IdentificationResult> SuggestAsync(Guid releaseId, int? discNumber = null, CancellationToken ct = default)
    {
        if (!_status.TryAdd(releaseId, "Gathering evidence…"))
            return IdentificationResult.Fail("Suggestions are already running for this release.");
        Changed?.Invoke(releaseId);
        try
        {
            var evidence = await BuildEvidenceAsync(releaseId, discNumber, ct);
            if (evidence is null) return IdentificationResult.Fail("Release not found.");

            logger.LogInformation("AI identify for {Release}{Disc}: starting ({Titles} titles, {Sheets} contact sheets)",
                evidence.ReleaseTitle, discNumber is int n ? $" disc {n}" : "", evidence.Titles.Count,
                evidence.Titles.Count(t => t.ContactSheet is not null));
            var progress = new Progress<string>(text =>
            {
                _status[releaseId] = text;
                Changed?.Invoke(releaseId);
            });
            var result = await identifier.IdentifyAsync(evidence, progress, ct);
            logger.LogInformation(
                "AI identify for {Release}: {Ok}, {Count} proposal(s), {Requests} request(s), {Tokens} tokens ({Model})",
                evidence.ReleaseTitle, result.Ok ? "ok" : result.Error, result.Proposals.Count, result.Requests,
                result.TotalTokens, result.Model);

            if (result.Ok)
            {
                NoteAvailability(true, $"{result.Model} answered the last suggestions ({result.Requests} requests)", fromSuggestion: true);
                await releases.UpdateAsync(releaseId, r => ProposalApplier.Record(r, result, DateTimeOffset.UtcNow), ct);
            }
            // Only the provider's own failures say anything about availability (not "no ripped titles").
            else if (result.Error?.StartsWith("The AI provider", StringComparison.Ordinal) == true)
            {
                NoteAvailability(false, result.Error, fromSuggestion: true);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteAvailability(false, ex.Message, fromSuggestion: true);
            logger.LogWarning(ex, "AI identify failed for release {ReleaseId}", releaseId);
            return IdentificationResult.Fail(ex.Message);
        }
        finally
        {
            _status.TryRemove(releaseId, out _);
            Changed?.Invoke(releaseId);
        }
    }

    /// <summary>After an identify rip of one disc: when the user opted in (AI enabled + automatic
    /// suggestions), suggest names for that disc's titles and fill blank ones at or above the confidence.
    /// Per disc, so a set's first disc is named while the next one rips.</summary>
    public async Task AutoSuggestAsync(Guid releaseId, int? discNumber = null, CancellationToken ct = default)
    {
        var ai = options.CurrentValue.Ai;
        if (!ai.Enabled || !ai.AutoSuggest) return;
        var threshold = Math.Clamp(ai.AutoApplyConfidence, 0, 1);
        // Another disc of the set finished first and is still being named: queue behind it, don't skip.
        while (_status.ContainsKey(releaseId)) await Task.Delay(1000, ct);
        var result = await SuggestAsync(releaseId, discNumber, ct);
        if (result.Ok)
            await releases.UpdateAsync(releaseId, r => ProposalApplier.Apply(r, threshold), ct);
    }
}
