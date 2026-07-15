using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Naming;
using Riparr.Core.Releases;
using Riparr.Core.Tracks;
using Riparr.Core.Util;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Services;

namespace Riparr.Web.Services;

/// <summary>
/// Circuit-scoped state for the disc scan/rip/contribute flow. Scoped (per Blazor circuit, not per
/// component) so an in-progress scan or rip survives navigating between pages. The flow forks on whether
/// the disc matched TheDiscDB:
/// <list type="bullet">
/// <item><b>Track A (identified):</b> we know the disc list + names — a confident, rip-only flow with an
/// authoritative disc count and a multi-disc checklist.</item>
/// <item><b>Track B (unidentified):</b> exploratory — the largest title is default-kept, names are editable,
/// contributing is offered after ripping, and multi-disc grouping is an explicit "part of a set" opt-in
/// that shares one folder.</item>
/// </list>
/// Every scan persists a <see cref="Release"/> (the single system of record), so the "rip set" is durable
/// across restart/reconnect and the disc metadata never needs to be written to disk.
/// </summary>
public sealed class SessionState
{
    public enum Phase { Idle, Scanning, Review, Error, Contributing }

    private readonly ScanService _scanner;
    private readonly IRipJobQueue _queue;
    private readonly IRipJobStore _store;
    private readonly IReleaseStore _releases;
    private readonly IDiscDbContributionClient _contrib;
    private readonly IOptionsMonitor<RiparrOptions> _options;
    private ReleaseDisc? _submittingDisc;

    public SessionState(
        ScanService scanner, IRipJobQueue queue, IRipJobStore store, IReleaseStore releases,
        IDiscDbContributionClient contrib, IOptionsMonitor<RiparrOptions> options)
    {
        _scanner = scanner;
        _queue = queue;
        _store = store;
        _releases = releases;
        _contrib = contrib;
        _options = options;
    }

    // Resolved fresh each enqueue so a Settings change to the output paths applies without a restart.
    // Unmatched discs always rip in identify mode → the staging root; matched rips go straight into the
    // movie/TV library root (the folders Plex watches).
    private string ResolveOutputRoot(bool identifyMode) =>
        Path.GetFullPath(identifyMode
            ? _options.CurrentValue.Output.IdentifyPath
            : CurrentRelease?.IsSeries == true
                ? _options.CurrentValue.Output.SeriesPath
                : _options.CurrentValue.Output.MoviesPath);

    public Phase Current { get; private set; } = Phase.Idle;
    public int DriveIndex { get; set; }
    public string Upc { get; set; } = "";

    /// <summary>Optional TMDB id / ASIN the user can type on the scan form to seed the resulting release
    /// up front — useful for discs not in TheDiscDB, so the contribution starts already linked. Applied
    /// after resolution and then cleared; blank leaves whatever resolution found untouched.</summary>
    public string ScanTmdbId { get; set; } = "";
    public string ScanAsin { get; set; } = "";

    public ScanResult? Result { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The persistent release the current scan belongs to (the multi-disc "set"), and the disc just scanned.</summary>
    public Release? CurrentRelease { get; private set; }
    public ReleaseDisc? CurrentDisc { get; private set; }

    public Dictionary<int, bool> Keep { get; } = [];

    /// <summary>Per-title editable name: the destination (Track A) or the title name (Track B), seeded from
    /// the naming template / local title.</summary>
    public Dictionary<int, string> NameOverride { get; } = [];

    /// <summary>Per-title chosen audio + subtitle languages (the Review grid's language checkboxes),
    /// seeded from the <see cref="TrackSelectionOptions"/> defaults. Selection is by language because
    /// that's what makemkvcon can execute. Titles without parsed track info have no entry — their rips
    /// use MakeMKV's own defaults, exactly as before track selection existed. "und" = untagged tracks.</summary>
    public Dictionary<int, HashSet<string>> AudioLangKeep { get; } = [];
    public Dictionary<int, HashSet<string>> SubLangKeep { get; } = [];

    /// <summary>Track B: the user asserts this disc is part of a multi-disc set (shared, named folder).</summary>
    public bool PartOfSet { get; set; }
    public string SetFolderName { get; set; } = "";

    /// <summary>Track B: user-confirmable disc format ("Blu-ray" / "4K UHD" / "DVD"), seeded from the
    /// structure-detected value — the physical probe can't tell BD from UHD, so let the user correct it.</summary>
    public string DiscFormat { get; set; } = "";

    /// <summary>Track A box set: whether to give each movie its own library folder. Seeded checked
    /// when the DiscDB match carries multiple movies; the user can uncheck to keep one shared folder.</summary>
    public bool TreatAsBoxset { get; private set; }

    /// <summary>Toggle box-set folder splitting and re-seed the per-title destination names
    /// accordingly (any manual name edits on the Review grid are re-derived).</summary>
    public void SetBoxsetMode(bool split)
    {
        TreatAsBoxset = split;
        if (Result is { } result)
        {
            foreach (var t in result.Titles)
                NameOverride[t.LocalIndex] = SeedName(result, t);
        }
        Notify();
    }

    // The seeded destination for a title: the template name (per-movie folder prefixed when box-set
    // splitting is on), else an editable local name for Track B.
    private string SeedName(ScanResult result, ScanTitle t)
    {
        var name = t.ResolvedName
            ?? (result.DiscInfo.Titles.FirstOrDefault(lt => lt.Index == t.LocalIndex)?.Name is { Length: > 0 } ln
                ? ln : $"Title_{t.LocalIndex:00}");
        return result.IsBoxset && TreatAsBoxset && t.MovieFolder is { Length: > 0 } folder
            ? $"{folder}/{name}"
            : name;
    }

    /// <summary>Banner text shown on the scan form right after a rip is enqueued ("Rip started —
    /// track it on Rips"). Cleared when dismissed or when the next scan/reset happens.</summary>
    public string? RipStartedMessage { get; private set; }

    /// <summary>True when the just-started rip was an identify (Track B) rip — the banner adds the
    /// "name titles later on Contributions" hint.</summary>
    public bool RipStartedIdentify { get; private set; }

    public void DismissRipStarted()
    {
        RipStartedMessage = null;
        Notify();
    }

    // Contribute-to-TheDiscDB hand-off state (see ContributionPanel). Sourced from the Release.
    public ContributionPlan? Contribution { get; private set; }
    public string LogsUrlInput { get; set; } = "";
    public bool ContributionBusy { get; private set; }
    public bool ContributionUploaded { get; private set; }
    public string? ContributionError { get; private set; }

    public int ContributionDiscNumber => _submittingDisc?.DiscNumber ?? 1;
    public int ContributionTotalDiscs => CurrentRelease?.DiscCount ?? 1;

    /// <summary>True while sitting on the scan form mid-way through a multi-disc set (carry-over context).</summary>
    public bool ContinuingSet => Current == Phase.Idle && Result is null && CurrentRelease is { Discs.Count: > 0 };

    public event Action? Changed;

    private void Notify() => Changed?.Invoke();

    // ---- Scan ---------------------------------------------------------------------------------------

    /// <summary>Kick off a scan (fire-and-forget) so it isn't tied to the calling component's lifetime.</summary>
    public void BeginScan()
    {
        if (Current == Phase.Scanning) return;
        // A UPC is required — Riparr is built around TheDiscDB. The scan form disables the button until a
        // valid barcode is entered; guard here too so a scan can never start without one.
        if (string.IsNullOrWhiteSpace(Upc))
        {
            Error = "A UPC is required to scan.";
            Current = Phase.Error;
            Notify();
            return;
        }
        // A drive can't scan while it's ripping — the form disables busy drives, but guard
        // server-side too (another circuit may have started a rip since the dropdown rendered).
        if (IsDriveBusy(DriveIndex))
        {
            Error = $"Drive {DriveIndex} is busy ripping — pick another drive.";
            Current = Phase.Error;
            Notify();
            return;
        }
        RipStartedMessage = null;
        Current = Phase.Scanning;
        Error = null;
        Result = null;
        Notify();
        _ = RunScanAsync(DriveIndex, Upc?.Trim() ?? "");
    }

    private async Task RunScanAsync(int driveIndex, string upc)
    {
        try
        {
            var result = await _scanner.ScanAsync(driveIndex, upc);
            Result = result;
            await ResolveReleaseForScanAsync(result);
            await ApplyScanIdentifierOverridesAsync();
            SeedReviewState(result);
            Current = Phase.Review;
        }
        catch (Exception ex)
        {
            Error = ErrorHintProvider.GetHint(ex) ?? ex.Message;
            Current = Phase.Error;
        }
        Notify();
    }

    /// <summary>Find (or create) the <see cref="Release"/> this disc belongs to, add/update the disc keyed by
    /// content hash, assign its disc number, and persist. Replaces the old in-memory-only session counters.</summary>
    private async Task ResolveReleaseForScanAsync(ScanResult scan)
    {
        var hash = scan.DiscInfo.ContentHash;

        // The carried release is only a hint — accept it only when the scan is consistent (re-scan of a
        // known disc, both unidentified, or matching identity); otherwise fork to a lookup. Then a
        // persisted release by UPC/ASIN (matched sets, reconnect); then by this disc's content hash.
        var release = CurrentRelease is { } carried && ReleaseScanMerger.CanAccept(carried, scan) ? carried : null;
        if (release is null && scan.Identified)
            release = await _releases.FindByReleaseAsync(scan.Upc, scan.Asin);
        release ??= await _releases.FindByContentHashAsync(hash);

        if (release is null)
        {
            // Brand-new release: create + persist.
            var fresh = new Release();
            CurrentDisc = ReleaseScanMerger.Merge(fresh, scan);
            fresh.RecomputeStatus();
            await _releases.UpsertAsync(fresh);
            CurrentRelease = fresh;
            return;
        }

        // Existing release: apply the merge atomically onto the freshest copy so a concurrent worker
        // write (rip results) is never clobbered by this scan's whole-row overwrite.
        ReleaseDisc? affected = null;
        var updated = await _releases.UpdateAsync(release.Id, r => affected = ReleaseScanMerger.Merge(r, scan));
        if (updated is null)
        {
            // Not persisted yet (shouldn't normally happen) — create it.
            affected = ReleaseScanMerger.Merge(release, scan);
            release.RecomputeStatus();
            await _releases.UpsertAsync(release);
            updated = release;
        }

        CurrentRelease = updated;
        CurrentDisc = affected ?? updated.FindDisc(hash);
    }

    /// <summary>Fill in the scan form's optional TMDB id / ASIN on the just-resolved release, then clear the
    /// inputs. These only fill a gap — whatever resolution found (e.g. a DiscDB/Amazon match) is never
    /// overwritten, so the fields matter only for discs that resolved without those ids. A TMDB URL/id is
    /// normalized (and its movie/series kind adopted) the same way the contribution editor does, and junk is
    /// ignored rather than stored.</summary>
    private async Task ApplyScanIdentifierOverridesAsync()
    {
        var tmdbRaw = ScanTmdbId?.Trim();
        var asinRaw = ScanAsin?.Trim();
        if (CurrentRelease is not { } rel || (string.IsNullOrEmpty(tmdbRaw) && string.IsNullOrEmpty(asinRaw)))
            return;

        string? tmdbId = null, tmdbKind = null;
        if (!string.IsNullOrEmpty(tmdbRaw) && TmdbReference.TryParse(tmdbRaw, out var id, out var kind))
            (tmdbId, tmdbKind) = (id, kind);

        var updated = await _releases.UpdateAsync(rel.Id, r =>
        {
            // Only fill when resolution left it empty — a real DiscDB/Amazon value always wins. The
            // synthetic disc-label ASIN sentinel counts as empty (it isn't a real Amazon id).
            if (tmdbId is not null && string.IsNullOrWhiteSpace(r.TmdbId))
            {
                r.TmdbId = tmdbId;
                if (tmdbKind is not null) r.MediaType = tmdbKind;
            }
            if (!string.IsNullOrEmpty(asinRaw)
                && (string.IsNullOrWhiteSpace(r.Asin) || LabelRelease.IsSyntheticAsin(r.Asin)))
            {
                r.Asin = asinRaw;
            }
        });
        if (updated is not null) CurrentRelease = updated;

        ScanTmdbId = "";
        ScanAsin = "";
    }

    // Seed the per-title Review UI state. Track A defaults to the DiscDB-mapped titles; Track B
    // default-selects the largest title (probable main feature) so the rip button isn't disabled at 0.
    private void SeedReviewState(ScanResult result)
    {
        Keep.Clear();
        NameOverride.Clear();
        AudioLangKeep.Clear();
        SubLangKeep.Clear();
        foreach (var lt in result.DiscInfo.Titles.Where(lt => lt.Tracks.Count > 0))
        {
            var selection = TrackSelector.SelectDefault(lt.Tracks, _options.CurrentValue.Tracks);
            AudioLangKeep[lt.Index] = selection.AudioLanguages;
            SubLangKeep[lt.Index] = selection.SubtitleLanguages;
        }

        PartOfSet = CurrentRelease is { Identified: false } r && r.Discs.Count > 1;
        SetFolderName = CurrentRelease?.MediaFolder ?? result.MediaFolder;
        DiscFormat = CurrentDisc?.Format ?? result.DiscFormat ?? "";
        // Box set nudge: default to per-movie folders when DiscDB says the release holds several
        // movies; the Review checkbox lets the user opt out.
        TreatAsBoxset = result.IsBoxset;

        foreach (var t in result.Titles)
        {
            // Track A keeps the DiscDB-mapped titles; Track B now defaults to keeping every title (the
            // user pares down with "Keep largest only" / "Keep un-ripped only" as needed).
            Keep[t.LocalIndex] = result.Identified ? t.SuggestedKeep : true;
            // Track A seeds the destination from the naming template; Track B seeds an editable name from
            // the local title so the user can rename before ripping.
            NameOverride[t.LocalIndex] = SeedName(result, t);
        }
    }

    // ---- Rip ----------------------------------------------------------------------------------------

    public Task RipSelectedAsync() =>
        Result is null
            ? Task.CompletedTask
            : EnqueueAsync(KeptIndices());

    /// <summary>Drives with an active (queued/running) rip — can't be scanned or re-ripped from.</summary>
    public HashSet<int> BusyDrives() =>
        [.. _store.GetAll()
            .Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running)
            .Select(j => j.DriveIndex)];

    public bool IsDriveBusy(int driveIndex) => BusyDrives().Contains(driveIndex);

    /// <summary>True when the carried release already has a queued/running rip — i.e. we're scanning the
    /// next disc of a set while one of its discs is still ripping. The shared set folder is then locked:
    /// a folder change would repoint <see cref="Release.MediaFolder"/> out from under the in-flight rip.</summary>
    public bool CurrentReleaseHasActiveRip =>
        CurrentRelease is { } rel && _store.GetAll()
            .Any(j => j.ReleaseId == rel.Id && j.Status is RipJobStatus.Queued or RipJobStatus.Running);

    /// <summary>Break out of a continuing set to rip an unrelated release while the current rip runs: drop
    /// the carried release + set context (and its UPC) so the next scan resolves a fresh release instead of
    /// being merged into the one being ripped. Stays on the scan form; the running rip is untouched.</summary>
    public void StartDifferentRelease()
    {
        Upc = "";
        CurrentRelease = null;
        CurrentDisc = null;
        PartOfSet = false;
        SetFolderName = "";
        DiscFormat = "";
        RipStartedMessage = null;
        Notify();
    }

    private List<int> KeptIndices() =>
        Result is null ? [] : [.. Result.Titles.Where(t => Keep.GetValueOrDefault(t.LocalIndex)).Select(t => t.LocalIndex)];

    private const long BytesPerGb = 1024L * 1024 * 1024;

    /// <summary>
    /// Error message when starting this rip would leave the target volume below the free-space floor, else
    /// <c>null</c>. Sums the selected titles' sizes with the sizes of every queued/running rip writing to
    /// the <em>same volume</em> (those will keep consuming space) plus the configured minimum-free floor,
    /// and compares against the volume's current free bytes. Returns <c>null</c> (doesn't block) when the
    /// free space can't be determined. Deliberately conservative — it counts each in-flight rip's full
    /// size rather than only its unwritten remainder, since exact progress bytes aren't tracked.
    /// </summary>
    private string? DiskSpaceError(string outputRoot, IReadOnlyCollection<int> selectedIndices)
    {
        if (Result is null) return null;
        if (DiskSpace.FreeBytes(outputRoot) is not { } freeBytes) return null; // undeterminable → don't block

        var newBytes = Result.Titles.Where(t => selectedIndices.Contains(t.LocalIndex)).Sum(t => t.Size);
        var inFlightBytes = _store.GetAll()
            .Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running)
            .Where(j => DiskSpace.SameVolume(j.OutputDirectory, outputRoot))
            .Sum(j => j.Titles.Sum(t => t.Size));
        var minFree = Math.Max(0, (long)(_options.CurrentValue.Output.MinFreeSpaceGb * BytesPerGb));

        if (freeBytes >= newBytes + inFlightBytes + minFree) return null;

        static string Gb(long b) => (b / (double)BytesPerGb).ToString("0.0");
        var volume = DiskSpace.VolumeFor(outputRoot)?.Name ?? outputRoot;
        var msg = $"Not enough free space on {volume}: this disc needs {Gb(newBytes)} GB";
        if (inFlightBytes > 0) msg += $", another {Gb(inFlightBytes)} GB is still ripping to this volume";
        if (minFree > 0) msg += $", and a {Gb(minFree)} GB minimum-free floor is set";
        msg += $" — but only {Gb(freeBytes)} GB is free. Free up space"
             + (minFree > 0 ? " or lower the minimum free space in Settings." : ".");
        return msg;
    }

    private async Task EnqueueAsync(IEnumerable<int> titleIndices)
    {
        if (Result is null || CurrentRelease is null || CurrentDisc is null) return;
        var indices = titleIndices.ToList();
        var discHash = CurrentDisc.ContentHash;

        // Unmatched (Track B) always rips in identify mode: title-number filenames in staging, named
        // later on /contributions and moved into the library via Promote. A retry naturally re-derives
        // the same mode, so an identify rip can never retry into the real library.
        var identifyMode = !CurrentRelease.Identified;

        // Library roots must already exist — never auto-create them (a typo'd Settings path would
        // silently build a library Plex never sees). The identify staging root is temp and auto-creates.
        var outputRoot = ResolveOutputRoot(identifyMode);
        if (!identifyMode && !Directory.Exists(outputRoot))
        {
            Error = $"{(CurrentRelease.IsSeries ? "TV" : "Movie")} library folder not found: {outputRoot} — " +
                    "create it or fix the path in Settings.";
            Notify();
            return;
        }

        // Pre-rip disk-space guard: the target volume must have room for this disc's selected titles plus
        // whatever in-progress rips on the same volume will still write, and keep the configured free floor.
        if (DiskSpaceError(outputRoot, indices) is { } spaceError)
        {
            Error = spaceError;
            Notify();
            return;
        }
        Error = null;

        // Track B "part of a set": share one sanitized, user-named folder across every disc of the set.
        // Sanitize as a single path segment (no separators, no '..') before it reaches Directory.CreateDirectory.
        // Never repoint the folder while a disc of this release is already ripping — the in-flight rip's
        // output paths were built from the current MediaFolder, so moving it would split the set.
        string? mediaFolderOverride = null;
        if (!CurrentRelease.Identified && PartOfSet && !CurrentReleaseHasActiveRip
            && !string.IsNullOrWhiteSpace(SetFolderName))
        {
            var folder = FileNameSanitizer.SanitizePathSegment(SetFolderName.Trim());
            if (!string.IsNullOrWhiteSpace(folder)) mediaFolderOverride = folder;
        }

        // Sync the review-state edits (+ any set-folder change) onto the freshest copy atomically.
        var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
        {
            if (mediaFolderOverride is not null) r.MediaFolder = mediaFolderOverride;
            if (r.FindDisc(discHash) is { } disc)
            {
                SyncReviewStateToDisc(disc);
                // Track B: the Review screen's format select is authoritative (detection can't tell BD
                // from UHD). The slug is left alone — it's user-owned, and blank derives a default.
                if (!r.Identified && !string.IsNullOrWhiteSpace(DiscFormat))
                {
                    disc.Format = DiscFormat;
                }
            }
        });
        if (updated is not null)
        {
            CurrentRelease = updated;
            CurrentDisc = updated.FindDisc(discHash) ?? CurrentDisc;
        }

        var ctx = new RipJobContext(
            ReleaseId: CurrentRelease.Id,
            ReleaseKey: CurrentRelease.MediaFolder,
            ReleaseTitle: CurrentRelease.DisplayName,
            DiscNumber: CurrentDisc.DiscNumber,
            DiscCount: CurrentRelease.DiscCount,
            Identified: CurrentRelease.Identified,
            MediaFolderOverride: mediaFolderOverride,
            IdentifyMode: identifyMode,
            SplitBoxset: Result.IsBoxset && TreatAsBoxset);

        // Compile each title's chosen languages into a MakeMKV selection string (+ a human-readable
        // summary for the job/rips views). Titles without parsed tracks get no rule (rip as-is).
        var selectionRules = new Dictionary<int, string?>();
        var trackSummaries = new Dictionary<int, string>();
        foreach (var lt in Result.DiscInfo.Titles.Where(lt => indices.Contains(lt.Index) && lt.Tracks.Count > 0))
        {
            var fallback = TrackSelector.SelectDefault(lt.Tracks, _options.CurrentValue.Tracks);
            var audioLangs = AudioLangKeep.GetValueOrDefault(lt.Index) ?? fallback.AudioLanguages;
            var subLangs = SubLangKeep.GetValueOrDefault(lt.Index) ?? fallback.SubtitleLanguages;
            selectionRules[lt.Index] = SelectionStringBuilder.Build(lt.Tracks, audioLangs, subLangs);
            trackSummaries[lt.Index] = SelectionStringBuilder.Summarize(audioLangs, subLangs);
        }

        var job = RipJobFactory.Create(
            Result, DriveIndex, indices, outputRoot, NameOverride, ctx, selectionRules, trackSummaries);
        _store.Add(job);
        await _queue.EnqueueAsync(job);

        // Straight back to the scan form: the rip runs in the background and is tracked on /jobs.
        // The release context is kept so the next disc of the set can be scanned right away
        // (possibly in another drive, in parallel with this rip).
        RipStartedMessage = $"Rip of “{job.DiscName}” started";
        RipStartedIdentify = identifyMode;
        Result = null;
        Current = Phase.Idle;
        Notify();
    }

    // Push the user's keep/name edits onto the given disc (the contribution scope + rip destinations).
    // Note: the edited name feeds OutputFileName only — DiscDbName stays null until the user names titles
    // on the Contributions tab (so a freshly ripped release reads "Needs naming", not "Ready to submit").
    private void SyncReviewStateToDisc(ReleaseDisc disc)
    {
        foreach (var rt in disc.Titles)
        {
            rt.Included = Keep.GetValueOrDefault(rt.Index);
            var name = NameOverride.GetValueOrDefault(rt.Index);
            if (!string.IsNullOrWhiteSpace(name)) rt.OutputFileName = name;
        }
    }

    /// <summary>Re-apply the settings defaults to one title's language checkboxes (the "reset" link).</summary>
    public void ResetTracksToDefault(int titleIndex)
    {
        var lt = Result?.DiscInfo.Titles.FirstOrDefault(t => t.Index == titleIndex);
        if (lt is null || lt.Tracks.Count == 0) return;
        var selection = TrackSelector.SelectDefault(lt.Tracks, _options.CurrentValue.Tracks);
        AudioLangKeep[titleIndex] = selection.AudioLanguages;
        SubLangKeep[titleIndex] = selection.SubtitleLanguages;
        Notify();
    }

    /// <summary>Keep every audio + subtitle language of one title (the per-title "select all").</summary>
    public void SelectAllTracks(int titleIndex)
    {
        var lt = Result?.DiscInfo.Titles.FirstOrDefault(t => t.Index == titleIndex);
        if (lt is null || lt.Tracks.Count == 0) return;
        AudioLangKeep[titleIndex] = TrackSelector.DistinctLanguages(lt.Tracks, Core.Models.TrackType.Audio).ToHashSet();
        SubLangKeep[titleIndex] = TrackSelector.DistinctLanguages(lt.Tracks, Core.Models.TrackType.Subtitles).ToHashSet();
        Notify();
    }

    /// <summary>Keep every language of every title on the disc (the whole-disc "select all").</summary>
    public void SelectAllTracksAllTitles()
    {
        if (Result is null) return;
        foreach (var lt in Result.DiscInfo.Titles.Where(lt => lt.Tracks.Count > 0))
        {
            AudioLangKeep[lt.Index] = TrackSelector.DistinctLanguages(lt.Tracks, Core.Models.TrackType.Audio).ToHashSet();
            SubLangKeep[lt.Index] = TrackSelector.DistinctLanguages(lt.Tracks, Core.Models.TrackType.Subtitles).ToHashSet();
        }
        Notify();
    }

    /// <summary>Re-apply the settings defaults to every title's language selection (whole-disc "reset").</summary>
    public void ResetAllTracksToDefault()
    {
        if (Result is null) return;
        foreach (var lt in Result.DiscInfo.Titles.Where(lt => lt.Tracks.Count > 0))
        {
            var selection = TrackSelector.SelectDefault(lt.Tracks, _options.CurrentValue.Tracks);
            AudioLangKeep[lt.Index] = selection.AudioLanguages;
            SubLangKeep[lt.Index] = selection.SubtitleLanguages;
        }
        Notify();
    }

    /// <summary>Toggle one audio language for a title.</summary>
    public void ToggleAudioLanguage(int titleIndex, string lang, bool keep) =>
        ToggleLanguage(AudioLangKeep, titleIndex, lang, keep);

    /// <summary>Toggle one subtitle language for a title.</summary>
    public void ToggleSubtitleLanguage(int titleIndex, string lang, bool keep) =>
        ToggleLanguage(SubLangKeep, titleIndex, lang, keep);

    private void ToggleLanguage(Dictionary<int, HashSet<string>> map, int titleIndex, string lang, bool keep)
    {
        if (!map.TryGetValue(titleIndex, out var set)) { set = []; map[titleIndex] = set; }
        if (keep) set.Add(lang); else set.Remove(lang);
        Notify();
    }

    // ---- Contribute to TheDiscDB --------------------------------------------------------------------

    /// <summary>Open a persisted release's disc for the hand-off panel (from the Contributions page).</summary>
    public async Task OpenContributionAsync(Guid releaseId, string discContentHash)
    {
        var release = await _releases.GetAsync(releaseId);
        var disc = release?.FindDisc(discContentHash);
        if (release is null || disc is null) return;
        EnterContribution(release, disc);
    }

    // Build the hand-off plan for a release disc and switch into the Contributing phase.
    private void EnterContribution(Release release, ReleaseDisc disc)
    {
        CurrentRelease = release;
        CurrentDisc = disc;
        _submittingDisc = disc;
        Contribution = ContributionPlanBuilder.BuildFromRelease(release, disc, _options.CurrentValue.Contribution.BaseUrl);
        LogsUrlInput = "";
        ContributionUploaded = disc.ContributeSubmitted;
        ContributionError = null;
        Current = Phase.Contributing;
        Notify();
    }

    /// <summary>Open the contribution for a release's first un-submitted disc (from the Rips page).</summary>
    public async Task ContributeFromReleaseAsync(Guid releaseId)
    {
        var release = await _releases.GetAsync(releaseId);
        if (release is null || release.Discs.Count == 0) return;
        var disc = release.Discs.FirstOrDefault(d => !d.ContributeSubmitted) ?? release.Discs[0];
        await OpenContributionAsync(releaseId, disc.ContentHash);
    }

    /// <summary>Upload the cached raw MakeMKV log to the disc the user created on TheDiscDB (no disc needed).</summary>
    public async Task UploadContributionLogsAsync()
    {
        if (Contribution is null || ContributionBusy || _submittingDisc is null) return;
        if (!ContributionLogTarget.TryParse(LogsUrlInput, out var target))
        {
            ContributionError = "Couldn't read that. Paste the logs URL from the disc's upload page on TheDiscDB " +
                "(it ends in /logs), or the contribution and disc ids separated by a space.";
            Notify();
            return;
        }

        ContributionBusy = true;
        ContributionError = null;
        Notify();

        var uploadResult = await _contrib.UploadLogsAsync(target, _submittingDisc.RawLog);

        ContributionBusy = false;
        ContributionUploaded = uploadResult.Success;
        ContributionError = uploadResult.Success ? null : uploadResult.Error ?? "Upload failed.";

        if (uploadResult.Success && CurrentRelease is not null)
        {
            var hash = _submittingDisc.ContentHash;
            var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
            {
                if (r.FindDisc(hash) is { } d) d.ContributeSubmitted = true;
            });
            if (updated is not null)
            {
                CurrentRelease = updated;
                CurrentDisc = updated.FindDisc(hash) ?? CurrentDisc;
                _submittingDisc = updated.FindDisc(hash) ?? _submittingDisc;
            }
            else
            {
                _submittingDisc.ContributeSubmitted = true;
            }
        }
        Notify();
    }

    /// <summary>Whether an automated submit is possible: the user has pasted a TheDiscDB session cookie.</summary>
    public bool CanSubmitAutomatically => !string.IsNullOrWhiteSpace(_options.CurrentValue.Contribution.AuthCookie);

    /// <summary>Bound to the "enter a TMDB id" field shown when a release carries no auto-resolved id.</summary>
    public string TmdbIdInput { get; set; } = "";

    /// <summary>
    /// Set the release's TMDB id from a user-entered id or themoviedb.org URL (the contribution's
    /// <c>externalId</c>), persist it, and rebuild the plan so automated submit unlocks. A themoviedb URL
    /// also sets movie-vs-series. No-op with a clear error when the input can't be parsed.
    /// </summary>
    public async Task SetContributionTmdbIdAsync()
    {
        if (Contribution is null || _submittingDisc is null || CurrentRelease is null) return;
        if (!TmdbReference.TryParse(TmdbIdInput, out var id, out var kind))
        {
            ContributionError = "Enter a TMDB id (e.g. 68734) or a themoviedb.org link.";
            Notify();
            return;
        }

        var hash = _submittingDisc.ContentHash;
        var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
        {
            r.TmdbId = id;
            if (kind is not null) r.MediaType = kind; // the URL form is explicit about movie vs series
        });
        if (updated is not null)
        {
            CurrentRelease = updated;
            CurrentDisc = updated.FindDisc(hash) ?? CurrentDisc;
            _submittingDisc = updated.FindDisc(hash) ?? _submittingDisc;
            Contribution = ContributionPlanBuilder.BuildFromRelease(
                updated, _submittingDisc, _options.CurrentValue.Contribution.BaseUrl);
        }

        ContributionError = null;
        TmdbIdInput = "";
        Notify();
    }

    /// <summary>
    /// Fully submit this disc to TheDiscDB via the authenticated GraphQL API (create contribution + disc
    /// + titles) and upload its log — no browser steps. Resumes against any ids already created for this
    /// disc so a retry after a failure doesn't duplicate the contribution.
    /// </summary>
    public async Task SubmitContributionAutomaticallyAsync()
    {
        if (Contribution is null || ContributionBusy || _submittingDisc is null) return;

        ContributionBusy = true;
        ContributionError = null;
        Notify();

        var result = await _contrib.SubmitContributionAsync(
            Contribution, _submittingDisc.RawLog,
            _submittingDisc.ContributionId, _submittingDisc.ContributionDiscId);

        // Persist whatever ids were created (even on a partial failure) so a retry resumes instead of
        // creating a duplicate contribution.
        var hash = _submittingDisc.ContentHash;
        if (CurrentRelease is not null && (result.ContributionId is not null || result.DiscId is not null))
        {
            var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
            {
                if (r.FindDisc(hash) is { } d)
                {
                    d.ContributionId = result.ContributionId ?? d.ContributionId;
                    d.ContributionDiscId = result.DiscId ?? d.ContributionDiscId;
                    if (result.Success) d.ContributeSubmitted = true;
                }
            });
            if (updated is not null)
            {
                CurrentRelease = updated;
                CurrentDisc = updated.FindDisc(hash) ?? CurrentDisc;
                _submittingDisc = updated.FindDisc(hash) ?? _submittingDisc;
            }
        }

        ContributionBusy = false;
        ContributionUploaded = result.Success;
        ContributionError = result.Success ? null : result.Error ?? "Submit failed.";
        Notify();
    }

    /// <summary>Discs of the current release that carry titles to contribute (skip empty discs).</summary>
    private List<ReleaseDisc> ReleaseDiscsToSubmit =>
        CurrentRelease?.Discs.Where(d => d.Titles.Any(t => t.Included)).OrderBy(d => d.DiscNumber).ToList() ?? [];

    /// <summary>Number of discs a "submit the whole release" run would send.</summary>
    public int ContributionReleaseDiscCount => ReleaseDiscsToSubmit.Count;

    /// <summary>Build a contribution plan for every disc in the release (for auto-submit's all-disc view).</summary>
    public IReadOnlyList<ContributionPlan> ContributionAllDiscPlans =>
        CurrentRelease is { } rel
            ? ReleaseDiscsToSubmit.Select(d => ContributionPlanBuilder.BuildFromRelease(rel, d, _options.CurrentValue.Contribution.BaseUrl)).ToList()
            : [];

    /// <summary>
    /// Submit the entire release in one go: create a <em>single</em> contribution and add every disc (each
    /// with its titles + log) to it — TheDiscDB models a release as one contribution with many discs.
    /// The contribution id is threaded across discs (reusing an existing one, or the one the first disc
    /// creates); each disc's ids + submitted flag are persisted as it completes, so a failure part-way
    /// leaves the finished discs done and the rest resumable.
    /// </summary>
    public async Task SubmitReleaseAutomaticallyAsync()
    {
        if (CurrentRelease is null || ContributionBusy) return;
        if (CurrentRelease.IsBoxset)
        {
            await SubmitBoxsetReleaseAutomaticallyAsync();
            return;
        }
        var discs = ReleaseDiscsToSubmit;
        if (discs.Count == 0) return;

        ContributionBusy = true;
        ContributionError = null;
        Notify();

        var baseUrl = _options.CurrentValue.Contribution.BaseUrl;
        // One contribution for the release: start from any disc that already has one.
        string? cid = discs.Select(d => d.ContributionId).FirstOrDefault(id => !string.IsNullOrEmpty(id));
        var allOk = true;

        foreach (var disc in discs)
        {
            var plan = ContributionPlanBuilder.BuildFromRelease(CurrentRelease, disc, baseUrl);

            // Only resume this disc's own disc-id when it belongs to the contribution we're building;
            // a disc from a different/old contribution is re-created fresh in the shared one.
            var resumeDiscId = !string.IsNullOrEmpty(cid) && cid == disc.ContributionId ? disc.ContributionDiscId : null;
            var result = await _contrib.SubmitContributionAsync(plan, disc.RawLog, cid ?? disc.ContributionId, resumeDiscId);

            // Thread the (possibly newly-created or stale-recovered) contribution id to the next disc.
            cid = result.ContributionId ?? cid;

            var hash = disc.ContentHash;
            var (rc, rd, ok) = (result.ContributionId, result.DiscId, result.Success);
            if (rc is not null || rd is not null)
            {
                var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
                {
                    if (r.FindDisc(hash) is { } d)
                    {
                        d.ContributionId = rc ?? d.ContributionId;
                        d.ContributionDiscId = rd ?? d.ContributionDiscId;
                        if (ok) d.ContributeSubmitted = true;
                    }
                });
                if (updated is not null) CurrentRelease = updated;
            }

            if (!result.Success)
            {
                allOk = false;
                ContributionError = $"Disc {disc.DiscNumber}: {result.Error ?? "submit failed."}";
                break;
            }
        }

        ContributionBusy = false;
        ContributionUploaded = allOk;
        if (allOk) ContributionError = null;
        Notify();
    }

    /// <summary>
    /// Submit a box-set release: TheDiscDB models it as one boxset draft (<c>createBoxset</c>, no
    /// TMDB id of its own) plus <em>one contribution per movie</em> — each with that movie's own TMDB
    /// externalId, linked via <c>boxsetId</c>. Every disc is submitted under the contribution of the
    /// movie it belongs to (<see cref="BoxsetMovies.OwnerOf"/>; a shared/unowned disc goes under the
    /// first movie). All ids are persisted as they're created, so a failed run resumes.
    /// </summary>
    private async Task SubmitBoxsetReleaseAutomaticallyAsync()
    {
        if (CurrentRelease is null) return;
        var discs = ReleaseDiscsToSubmit;
        if (discs.Count == 0) return;

        var movies = BoxsetMovies.Movies(CurrentRelease);
        if (movies.Count == 0)
        {
            ContributionError = "No named Main Movie titles — name the set's movies on /contributions first.";
            Notify();
            return;
        }
        // Each movie's contribution needs its own TMDB id — fail up front with the full list.
        var missing = movies.Where(m => string.IsNullOrWhiteSpace(m.TmdbId)).Select(m => m.Name).ToList();
        if (missing.Count > 0)
        {
            ContributionError = $"Box set: missing TMDB id for {string.Join(", ", missing)} — " +
                "set each movie's TMDB id on its Main Movie row on /contributions.";
            Notify();
            return;
        }

        ContributionBusy = true;
        ContributionError = null;
        Notify();

        var baseUrl = _options.CurrentValue.Contribution.BaseUrl;
        var allOk = true;

        // 1. The boxset draft (resume from the persisted id).
        var boxsetId = CurrentRelease.BoxsetContributionId;
        if (string.IsNullOrEmpty(boxsetId))
        {
            var created = await _contrib.CreateBoxsetAsync(ContributionPlanBuilder.BuildBoxsetPlan(CurrentRelease));
            if (!created.Success)
            {
                ContributionBusy = false;
                ContributionError = $"createBoxset: {created.Error ?? "failed."}";
                Notify();
                return;
            }
            boxsetId = created.BoxsetId;
            var persisted = await _releases.UpdateAsync(CurrentRelease.Id, r => r.BoxsetContributionId = boxsetId);
            if (persisted is not null) CurrentRelease = persisted;
        }

        // 2. Per-movie contribution ids, threaded across this run (seeded from persisted resume state).
        var cidByMovie = movies
            .Where(m => !string.IsNullOrEmpty(m.ContributionId))
            .ToDictionary(m => m.Name, m => m.ContributionId!, StringComparer.OrdinalIgnoreCase);

        foreach (var disc in discs)
        {
            var owner = BoxsetMovies.OwnerOf(CurrentRelease, disc) ?? movies[0];
            cidByMovie.TryGetValue(owner.Name, out var cid);

            var plan = ContributionPlanBuilder.BuildFromReleaseForMovie(CurrentRelease, disc, owner, boxsetId, baseUrl);
            var resumeDiscId = !string.IsNullOrEmpty(cid) && cid == disc.ContributionId ? disc.ContributionDiscId : null;
            var result = await _contrib.SubmitContributionAsync(plan, disc.RawLog, cid ?? disc.ContributionId, resumeDiscId);

            if (result.ContributionId is not null) cidByMovie[owner.Name] = result.ContributionId;

            var hash = disc.ContentHash;
            var (rc, rd, ok) = (result.ContributionId, result.DiscId, result.Success);
            if (rc is not null || rd is not null)
            {
                var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
                {
                    if (r.FindDisc(hash) is { } d)
                    {
                        d.ContributionId = rc ?? d.ContributionId;
                        d.ContributionDiscId = rd ?? d.ContributionDiscId;
                        if (ok) d.ContributeSubmitted = true;
                    }
                    // Stamp the movie's contribution id on its MainMovie rows for resume.
                    if (rc is not null)
                    {
                        foreach (var t in r.Discs.SelectMany(x => x.Titles).Where(t =>
                            t.Type == "MainMovie" && !string.IsNullOrWhiteSpace(t.DiscDbName)
                            && BoxsetMovies.BaseName(t.DiscDbName!).Equals(owner.Name, StringComparison.OrdinalIgnoreCase)))
                        {
                            t.MovieContributionId = rc;
                        }
                    }
                });
                if (updated is not null) CurrentRelease = updated;
            }

            if (!result.Success)
            {
                allOk = false;
                ContributionError = $"Disc {disc.DiscNumber} ({owner.Name}): {result.Error ?? "submit failed."}";
                break;
            }
        }

        ContributionBusy = false;
        ContributionUploaded = allOk;
        if (allOk) ContributionError = null;
        Notify();
    }

    /// <summary>Whether this disc has any submission state worth resetting (submitted flag or stored ids).</summary>
    public bool HasContributionStatus =>
        _submittingDisc is { } d && (d.ContributeSubmitted || !string.IsNullOrEmpty(d.ContributionId) || !string.IsNullOrEmpty(d.ContributionDiscId));

    /// <summary>
    /// Clear this disc's submission state — the submitted flag and the stored TheDiscDB contribution/disc
    /// ids — so the next submit starts a fresh contribution (rather than resuming). Handy for re-testing.
    /// </summary>
    public async Task ResetContributionStatusAsync()
    {
        if (_submittingDisc is null || CurrentRelease is null) return;

        var hash = _submittingDisc.ContentHash;
        var updated = await _releases.UpdateAsync(CurrentRelease.Id, r =>
        {
            if (r.FindDisc(hash) is { } d)
            {
                d.ContributeSubmitted = false;
                d.ContributionId = null;
                d.ContributionDiscId = null;
            }
        });
        if (updated is not null)
        {
            CurrentRelease = updated;
            CurrentDisc = updated.FindDisc(hash) ?? CurrentDisc;
            _submittingDisc = updated.FindDisc(hash) ?? _submittingDisc;
        }

        ContributionUploaded = false;
        ContributionError = null;
        LogsUrlInput = "";
        Notify();
    }

    /// <summary>Return from the contribution hand-off to the title review.</summary>
    public void BackToReview()
    {
        if (Result is null) { Reset(); return; }
        Contribution = null;
        Current = Phase.Review;
        Notify();
    }

    /// <summary>Continue the same contribution with another disc: re-scan into the same release.</summary>
    public void AddAnotherDiscToContribution()
    {
        Contribution = null;
        ContributionUploaded = false;
        ContributionError = null;
        LogsUrlInput = "";
        ScanNextDisc();
    }

    /// <summary>Prepare to add a disc to an existing release from the Contributions page: carry the release
    /// context and drop to the scan form. The next scan appends the new disc.</summary>
    public void PrepareAddDiscToSet(Release release)
    {
        Reset();
        CurrentRelease = release;
        Upc = release.Upc ?? "";
        PartOfSet = !release.Identified;
        SetFolderName = release.MediaFolder;
        Notify();
    }

    // ---- Navigation ---------------------------------------------------------------------------------

    /// <summary>Continue a multi-disc set: keep the release context (so the next scan appends to it and, for
    /// matched sets, reuses the cached resolved release) and return to the scan form.</summary>
    public void ScanNextDisc()
    {
        Contribution = null;
        Result = null;
        // CurrentRelease intentionally preserved — the next scan appends the next disc.
        Current = Phase.Idle;
        Notify();
    }

    /// <summary>Start fresh for an unrelated disc: clear the UPC and the active release/set.</summary>
    public void ScanAnother()
    {
        Upc = "";
        Reset();
    }

    /// <summary>Discard the just-scanned disc without ripping and return to the scan form. Mid-set (the
    /// release already has another disc or a ripped one), the release context is kept so the next disc can
    /// be scanned right away; for a one-off scan it's a full reset back to an empty form.</summary>
    public void CancelScan()
    {
        var midSet = CurrentRelease is { } r && (r.Discs.Count > 1 || r.RippedDiscCount > 0);
        if (midSet) ScanNextDisc();
        else ScanAnother();
    }

    /// <summary>Finish scanning/ripping this release. The release is already persisted, so this just clears
    /// the session — naming + contributing happen later from the Contributions tab.</summary>
    public void FinishScanning() => Reset();

    public void Reset()
    {
        Result = null;
        Error = null;
        RipStartedMessage = null;
        CurrentRelease = null;
        CurrentDisc = null;
        _submittingDisc = null;
        Contribution = null;
        ContributionUploaded = false;
        ContributionError = null;
        LogsUrlInput = "";
        PartOfSet = false;
        SetFolderName = "";
        DiscFormat = "";
        ScanTmdbId = "";
        ScanAsin = "";
        Keep.Clear();
        NameOverride.Clear();
        AudioLangKeep.Clear();
        SubLangKeep.Clear();
        Current = Phase.Idle;
        Notify();
    }

}
