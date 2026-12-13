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
/// <item><b>Track A (identified):</b> we know the disc list + names - a confident, rip-only flow with an
/// authoritative disc count and a multi-disc checklist.</item>
/// <item><b>Track B (unidentified):</b> exploratory - the largest title is default-kept, names are editable,
/// contributing is offered after ripping, and multi-disc grouping is an explicit "part of a set" opt-in
/// that shares one folder.</item>
/// </list>
/// Every scan persists a <see cref="Release"/> (the single system of record), so the "rip set" is durable
/// across restart/reconnect and the disc metadata never needs to be written to disk.
/// </summary>
public sealed class SessionState
{
    public enum Phase { Idle, Scanning, Review, Error, Contributing }

    private readonly IRipJobQueue _queue;
    private readonly IRipJobStore _store;
    private readonly IReleaseStore _releases;
    private readonly IDiscDbContributionClient _contrib;
    private readonly IOptionsMonitor<RiparrOptions> _options;
    private readonly Riparr.Infrastructure.Services.DiscMatchFinder _finder;
    private readonly Riparr.Infrastructure.Drives.DriveRouter? _router;
    private ReleaseDisc? _submittingDisc;

    public SessionState(
        IRipJobQueue queue, IRipJobStore store, IReleaseStore releases,
        IDiscDbContributionClient contrib, IOptionsMonitor<RiparrOptions> options,
        Riparr.Infrastructure.Services.DiscMatchFinder finder, Riparr.Infrastructure.Drives.DriveRouter? router = null)
    {
        _router = router;
        _queue = queue;
        _store = store;
        _releases = releases;
        _contrib = contrib;
        _options = options;
        _finder = finder;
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
    /// that's what makemkvcon can execute. Titles without parsed track info have no entry - their rips
    /// use MakeMKV's own defaults, exactly as before track selection existed. "und" = untagged tracks.</summary>
    public Dictionary<int, HashSet<string>> AudioLangKeep { get; } = [];
    public Dictionary<int, HashSet<string>> SubLangKeep { get; } = [];

    /// <summary>Track B: the user asserts this disc is part of a multi-disc set (shared, named folder).</summary>
    public bool PartOfSet { get; set; }
    public string SetFolderName { get; set; } = "";

    /// <summary>Track B: user-confirmable disc format ("Blu-ray" / "4K UHD" / "DVD"), seeded from the
    /// structure-detected value - the physical probe can't tell BD from UHD, so let the user correct it.</summary>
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

    /// <summary>
    /// Adopt a monitor-produced scan for review - the drive board's "Review &amp; rip". Scanning itself
    /// is owned by <see cref="DriveMonitor"/> (discs are scanned on insertion, server-wide); this pulls
    /// a finished scan into the session: resolve/merge the release exactly as an interactive scan did,
    /// seed the Review state, and enter Review.
    /// </summary>
    public async Task AdoptScanAsync(int driveIndex, ScanResult result)
    {
        DriveIndex = driveIndex;
        Error = null;
        Result = result;
        // A new disc: its own same-UPC lookup, and no earlier choice to keep it separate.
        SameUpcRelease = null;
        _keepSeparate = false;
        _pickedReleaseId = null;
        try
        {
            await AdoptAsync(result, carryHint: CurrentRelease, carriedBefore: CurrentRelease);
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

    /// <summary>What opening the Review screen wrote to the release store, so it can be undone if the disc is
    /// never ripped: either a brand-new release was created for the disc, or the disc was appended to an
    /// existing release it wasn't part of. <see cref="CarriedBefore"/> is the set context to restore.</summary>
    private sealed record PendingAdoption(Guid ReleaseId, string ContentHash, bool CreatedRelease, bool AppendedDisc, Release? CarriedBefore);

    private PendingAdoption? _adoption;

    /// <summary>An existing release with the same UPC as the disc under review (see
    /// <see cref="ReleaseScanMerger.JoinsBySameUpc"/>): the disc joins it by default, and the Review screen
    /// offers to keep it separate. Null when there's none.</summary>
    public Release? SameUpcRelease { get; private set; }

    /// <summary>The disc under review was added to <see cref="SameUpcRelease"/> (not kept separate).</summary>
    public bool JoinedSameUpcRelease => SameUpcRelease is { } r && CurrentRelease?.Id == r.Id;

    /// <summary>How the disc under review came to be in <see cref="CurrentRelease"/>.</summary>
    public enum ReleaseLinkKind
    {
        /// <summary>It starts a release of its own.</summary>
        New,
        /// <summary>It was already one of the release's discs (a re-scan or re-rip).</summary>
        KnownDisc,
        /// <summary>Added because it has the release's UPC.</summary>
        SameUpc,
        /// <summary>The next disc of the set this session was ripping.</summary>
        ContinuingSet,
        /// <summary>The user picked the release.</summary>
        Picked,
    }

    public ReleaseLinkKind ReleaseLink =>
        CurrentRelease is not { } current || _adoption is null || _adoption.CreatedRelease ? ReleaseLinkKind.New
        : JoinedSameUpcRelease ? ReleaseLinkKind.SameUpc
        : _pickedReleaseId == current.Id ? ReleaseLinkKind.Picked
        : _adoption is { AppendedDisc: true, CarriedBefore: { } carried } && carried.Id == current.Id ? ReleaseLinkKind.ContinuingSet
        : _adoption.AppendedDisc ? ReleaseLinkKind.Picked
        : ReleaseLinkKind.KnownDisc;

    /// <summary>The unidentified set this session was ripping, when the disc under review isn't in it:
    /// offered as "add it to that set".</summary>
    public Release? CarriedSet =>
        _adoption?.CarriedBefore is { Identified: false } carried && CurrentRelease?.Id != carried.Id ? carried : null;

    // The release the user added the disc under review to.
    private Guid? _pickedReleaseId;

    // The user chose to keep the disc under review out of the same-UPC release.
    private bool _keepSeparate;

    // Resolve the release for a scan, recording what it persisted so Cancel (or un-ticking "part of a set")
    // can roll it back. carryHint is the release offered as the set to join; carriedBefore is the session's
    // set context to restore on undo.
    private async Task AdoptAsync(ScanResult scan, Release? carryHint, Release? carriedBefore)
    {
        CurrentRelease = carryHint;
        var (created, appended) = await ResolveReleaseForScanAsync(scan);
        _adoption = new PendingAdoption(CurrentRelease!.Id, scan.DiscInfo.ContentHash, created, appended, carriedBefore);
    }

    /// <summary>Roll back what the pending adoption persisted (only while its disc is still un-ripped), and
    /// restore the set context the session had before it.</summary>
    private async Task UndoAdoptionAsync()
    {
        if (_adoption is not { } a) return;
        _adoption = null;

        if (a.CreatedRelease)
        {
            // Only ever this one disc, and nothing ripped from it - the release holds nothing worth keeping.
            var release = await _releases.GetAsync(a.ReleaseId);
            if (release is not null && release.Discs.All(d => d.RipState == RipDiscState.NotRipped)
                && !_store.GetAll().Any(j => j.ReleaseId == a.ReleaseId))
            {
                await _releases.DeleteAsync(a.ReleaseId);
            }
        }
        else if (a.AppendedDisc)
        {
            await _releases.UpdateAsync(a.ReleaseId, r =>
            {
                if (r.FindDisc(a.ContentHash) is { RipState: RipDiscState.NotRipped } disc)
                    r.Discs.Remove(disc);
            });
        }

        // Re-read the carried release: a rip of another of its discs may have landed meanwhile.
        CurrentRelease = a.CarriedBefore is { } carried ? await _releases.GetAsync(carried.Id) ?? carried : null;
        CurrentDisc = null;
    }

    /// <summary>Find (or create) the <see cref="Release"/> this disc belongs to, add/update the disc keyed by
    /// content hash, assign its disc number, and persist. Replaces the old in-memory-only session counters.
    /// Returns whether it created a new release, or appended the disc to an existing one it wasn't in.</summary>
    private async Task<(bool Created, bool Appended)> ResolveReleaseForScanAsync(ScanResult scan)
    {
        var hash = scan.DiscInfo.ContentHash;

        // The carried release is only a hint - accept it only when the scan is consistent (re-scan of a
        // known disc, both unidentified, or matching identity); otherwise fork to a lookup. Then a
        // persisted release by UPC/ASIN (matched sets, reconnect); then by this disc's content hash.
        var release = CurrentRelease is { } carried && ReleaseScanMerger.CanAccept(carried, scan) ? carried : null;
        if (release is null && scan.Identified)
            release = await _releases.FindByReleaseAsync(scan.Upc, scan.Asin);
        release ??= await _releases.FindByContentHashAsync(hash);

        // A disc TheDiscDB doesn't know, with the same UPC as a release still being built: another disc of
        // that boxed set, so it joins it (unless the user chose to keep it separate).
        if (release is null && !scan.Identified && !string.IsNullOrWhiteSpace(scan.Upc)
            && await _releases.FindByReleaseAsync(scan.Upc, null) is { } sameUpc
            && ReleaseScanMerger.JoinsBySameUpc(sameUpc, scan))
        {
            SameUpcRelease = sameUpc;
            if (!_keepSeparate) release = sameUpc;
        }

        if (release is null)
        {
            // Brand-new release: create + persist.
            var fresh = new Release();
            CurrentDisc = ReleaseScanMerger.Merge(fresh, scan);
            fresh.RecomputeStatus();
            await _releases.UpsertAsync(fresh);
            CurrentRelease = fresh;
            return (true, false);
        }

        // Existing release: apply the merge atomically onto the freshest copy so a concurrent worker
        // write (rip results) is never clobbered by this scan's whole-row overwrite.
        ReleaseDisc? affected = null;
        var appended = false;
        var updated = await _releases.UpdateAsync(release.Id, r =>
        {
            appended = r.FindDisc(hash) is null;
            affected = ReleaseScanMerger.Merge(r, scan);
        });
        if (updated is null)
        {
            // Not persisted yet (shouldn't normally happen) - create it.
            affected = ReleaseScanMerger.Merge(release, scan);
            release.RecomputeStatus();
            await _releases.UpsertAsync(release);
            updated = release;
            appended = false;
        }

        CurrentRelease = updated;
        CurrentDisc = affected ?? updated.FindDisc(hash);
        return (false, appended);
    }

    /// <summary>A disc starting a release of its own: whether more discs of the set will follow, so they all
    /// rip into one set folder.</summary>
    public void SetStartsSet(bool startsSet)
    {
        if (ReleaseLink != ReleaseLinkKind.New) return;
        PartOfSet = startsSet;
        Notify();
    }

    /// <summary>
    /// The Review screen's "part of a multi-disc set" checkbox. When this disc was appended to the carried
    /// set, un-ticking it really detaches the disc into a release of its own (and re-ticking joins it back) -
    /// the merge happens when Review opens, so a bare flag flip would still rip it into the carried set.
    /// </summary>
    public async Task SetPartOfSetAsync(bool partOfSet)
    {
        if (partOfSet == PartOfSet) return;

        // Joined (or offered) by its UPC: the tick is the same choice as Keep separate / Add it back.
        if (SameUpcRelease is not null && _adoption?.CarriedBefore is null)
        {
            if (!partOfSet && JoinedSameUpcRelease) await KeepSeparateAsync();
            else if (partOfSet && !JoinedSameUpcRelease) await JoinSameUpcReleaseAsync();
            else PartOfSet = partOfSet;
            Notify();
            return;
        }

        PartOfSet = partOfSet;

        if (Result is { } result && _adoption is { CarriedBefore: { Identified: false } carried } a)
        {
            var joinedCarried = a.ReleaseId == carried.Id;
            if (!partOfSet && joinedCarried)
            {
                await UndoAdoptionAsync();
                await AdoptAsync(result, carryHint: null, carriedBefore: carried);
            }
            else if (partOfSet && !joinedCarried && a.CreatedRelease)
            {
                await UndoAdoptionAsync();
                await AdoptAsync(result, carryHint: CurrentRelease, carriedBefore: carried);
            }
            SetFolderName = CurrentRelease?.MediaFolder ?? result.MediaFolder;
        }
        Notify();
    }

    // Seed the per-title Review UI state. Track A defaults to the DiscDB-mapped titles; Track B keeps
    // every title except those the playlist graph found redundant (play-alls, duplicates, region variants).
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
            // Track A keeps the DiscDB-mapped titles; Track B keeps every title whose content isn't already
            // in another title (the identify rip only needs each piece once - the user can still tick more).
            Keep[t.LocalIndex] = result.Identified
                ? t.SuggestedKeep
                : !_options.CurrentValue.Features.PlaylistGraph || t.Role is not { Redundant: true };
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

    /// <summary>Drives with an active (queued/running) rip - can't be scanned or re-ripped from.</summary>
    public HashSet<int> BusyDrives() =>
        [.. _store.GetAll()
            .Where(j => j.HoldsDrive)
            .Select(j => j.DriveIndex)];

    public bool IsDriveBusy(int driveIndex) => BusyDrives().Contains(driveIndex);

    /// <summary>True when the carried release already has a queued/running rip - i.e. we're scanning the
    /// next disc of a set while one of its discs is still ripping. The shared set folder is then locked:
    /// a folder change would repoint <see cref="Release.MediaFolder"/> out from under the in-flight rip.</summary>
    public bool CurrentReleaseHasActiveRip =>
        CurrentRelease is { } rel && _store.GetAll()
            .Any(j => j.ReleaseId == rel.Id && j.Status is RipJobStatus.Queued or RipJobStatus.Running);

    /// <summary>Re-read the carried set release so the continuing-set prompt's ripped-disc count follows rips
    /// that finish in the background (the worker writes results to the store, not to this snapshot).</summary>
    public async Task RefreshCarriedReleaseAsync()
    {
        if (!ContinuingSet || CurrentRelease is not { } carried) return;
        var fresh = await _releases.GetAsync(carried.Id);
        // Only swap in the re-read if nothing replaced the snapshot during the await (e.g. a Review starting).
        if (fresh is not null && ContinuingSet && ReferenceEquals(CurrentRelease, carried))
            CurrentRelease = fresh;
    }

    /// <summary>Break out of a continuing set to rip an unrelated release while the current rip runs: drop
    /// the carried release + set context (and its UPC) so the next scan resolves a fresh release instead of
    /// being merged into the one being ripped. Stays on the scan form; the running rip is untouched.</summary>
    public void StartDifferentRelease()
    {
        CurrentRelease = null;
        CurrentDisc = null;
        PartOfSet = false;
        SetFolderName = "";
        DiscFormat = "";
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
    /// free space can't be determined. Deliberately conservative - it counts each in-flight rip's full
    /// size rather than only its unwritten remainder, since exact progress bytes aren't tracked.
    /// </summary>
    private async Task<string?> DiskSpaceErrorAsync(string outputRoot, IReadOnlyCollection<int> selectedIndices)
    {
        if (Result is null) return null;
        var newBytes = Result.Titles.Where(t => selectedIndices.Contains(t.LocalIndex)).Sum(t => t.Size);
        var active = _store.GetAll().Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running).ToList();

        // The library (or identify staging) on this server: every rip ends up there.
        var volume = DiskSpace.VolumeFor(outputRoot)?.Name ?? DiskSpace.UncShareRoot(outputRoot) ?? outputRoot;
        var serverError = FreeSpaceCheck.Error(
            DiskSpace.FreeBytes(outputRoot), newBytes,
            active.Where(j => DiskSpace.SameVolume(j.OutputDirectory, outputRoot)).Sum(j => j.Titles.Sum(t => t.Size)),
            (long)(_options.CurrentValue.Output.MinFreeSpaceGb * BytesPerGb), volume);
        if (serverError is not null) return serverError;

        // A drive on a Riparr Agent rips into that PC's staging first: the same rule against its disk, its other
        // rips and its own floor.
        if (_router?.SourceFor(DriveIndex) is { Drives: Riparr.Infrastructure.Agents.AgentDriveSource agent } source
            && await agent.GetSpaceAsync() is { } space)
        {
            var onAgent = active.Where(j => _router.SourceFor(j.DriveIndex)?.Id == source.Id).Sum(j => j.Titles.Sum(t => t.Size));
            return FreeSpaceCheck.Error(space.FreeBytes, newBytes, onAgent, space.MinFreeBytes,
                $"{agent.Name} ({space.Volume})", $"the minimum free space in {agent.Name}'s Riparr Agent settings");
        }
        return null;
    }

    /// <summary>True while a rip is being enqueued - the Rip button is disabled so a double-click can't
    /// interleave a second enqueue at the store await (duplicate job, or a null <see cref="Result"/>).</summary>
    public bool Enqueueing { get; private set; }

    private async Task EnqueueAsync(IEnumerable<int> titleIndices)
    {
        if (Enqueueing) return;
        Enqueueing = true;
        try
        {
            await EnqueueCoreAsync(titleIndices);
        }
        finally
        {
            Enqueueing = false;
        }
    }

    private async Task EnqueueCoreAsync(IEnumerable<int> titleIndices)
    {
        // Snapshot the scan: Result is circuit state that can change across the awaits below.
        if (Result is not { } result || CurrentRelease is null || CurrentDisc is null) return;
        var indices = titleIndices.ToList();
        var discHash = CurrentDisc.ContentHash;

        // Unmatched (Track B) always rips in identify mode: title-number filenames in staging, named
        // later on /contributions and moved into the library via Promote. A retry naturally re-derives
        // the same mode, so an identify rip can never retry into the real library.
        var identifyMode = !CurrentRelease.Identified;

        // Library roots must already exist - never auto-create them (a typo'd Settings path would
        // silently build a library Plex never sees). The identify staging root is temp and auto-creates.
        var outputRoot = ResolveOutputRoot(identifyMode);
        if (!identifyMode && !Directory.Exists(outputRoot))
        {
            Error = $"{(CurrentRelease.IsSeries ? "TV" : "Movie")} library folder not found: {outputRoot}. " +
                    "Create it or fix the path in Settings.";
            Notify();
            return;
        }

        // Pre-rip disk-space guard: the target volume must have room for this disc's selected titles plus
        // whatever in-progress rips on the same volume will still write, and keep the configured free floor.
        if (await DiskSpaceErrorAsync(outputRoot, indices) is { } spaceError)
        {
            Error = spaceError;
            Notify();
            return;
        }
        Error = null;

        // Track B "part of a set": share one sanitized, user-named folder across every disc of the set.
        // Sanitize as a single path segment (no separators, no '..') before it reaches Directory.CreateDirectory.
        // Never repoint the folder while a disc of this release is already ripping - the in-flight rip's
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
                // from UHD). The slug is left alone - it's user-owned, and blank derives a default.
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
            SplitBoxset: result.IsBoxset && TreatAsBoxset);

        // Compile each title's chosen languages into a MakeMKV selection string (+ a human-readable
        // summary for the job/rips views). Titles without parsed tracks get no rule (rip as-is).
        var selectionRules = new Dictionary<int, string?>();
        var trackSummaries = new Dictionary<int, string>();
        foreach (var lt in result.DiscInfo.Titles.Where(lt => indices.Contains(lt.Index) && lt.Tracks.Count > 0))
        {
            var fallback = TrackSelector.SelectDefault(lt.Tracks, _options.CurrentValue.Tracks);
            var audioLangs = AudioLangKeep.GetValueOrDefault(lt.Index) ?? fallback.AudioLanguages;
            var subLangs = SubLangKeep.GetValueOrDefault(lt.Index) ?? fallback.SubtitleLanguages;
            selectionRules[lt.Index] = SelectionStringBuilder.Build(lt.Tracks, audioLangs, subLangs);
            trackSummaries[lt.Index] = SelectionStringBuilder.Summarize(audioLangs, subLangs);
        }

        var job = RipJobFactory.Create(
            result, DriveIndex, indices, outputRoot, NameOverride, ctx, selectionRules, trackSummaries);
        _store.Add(job);
        await _queue.EnqueueAsync(job);

        // Straight back to the scan form: the rip runs in the background and is tracked on /jobs.
        // The release context is kept only for a set - a catalogued multi-disc release, or a disc the user
        // marked "part of a multi-disc set" - so its next disc can be scanned right away (possibly in another
        // drive, in parallel with this rip). Carrying a one-off would make the next, unrelated disc default to
        // joining it.
        _adoption = null;
        var isSet = CurrentRelease.Identified ? CurrentRelease.DiscCount > 1 : PartOfSet;
        if (!isSet)
        {
            CurrentRelease = null;
            CurrentDisc = null;
            PartOfSet = false;
            SetFolderName = "";
            DiscFormat = "";
        }
        Result = null;
        Current = Phase.Idle;
        Notify();
    }

    // Push the user's keep/name edits onto the given disc (the contribution scope + rip destinations).
    // Note: the edited name feeds OutputFileName only - DiscDbName stays null until the user names titles
    // on the Contributions tab (so a freshly ripped release reads "Needs naming", not "Ready to submit").
    private void SyncReviewStateToDisc(ReleaseDisc disc)
    {
        foreach (var rt in disc.Titles)
        {
            // A title already ripped and left unticked here just isn't ripped again: it stays in the release
            // (re-ripping the two titles a disc missed mustn't drop the rest from the contribution).
            if (rt.RipStatus == RipJobStatus.Completed && !Keep.GetValueOrDefault(rt.Index)) continue;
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

        var disc = _submittingDisc;
        await RunContributionAsync(async () =>
        {
            var uploadResult = await _contrib.UploadLogsAsync(target, disc.RawLog);

            ContributionUploaded = uploadResult.Success;
            ContributionError = uploadResult.Success ? null : uploadResult.Error ?? "Upload failed.";

            if (uploadResult.Success && CurrentRelease is not null)
            {
                var hash = disc.ContentHash;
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
                    disc.ContributeSubmitted = true;
                }
            }
        });
    }

    // Run one contribution action with the busy flag held. Whatever happens, including an exception the
    // client doesn't map to a result (e.g. a malformed TheDiscDB base URL), the flag is cleared and the
    // error surfaced, so the contribute buttons can't stay disabled for the rest of the circuit.
    private async Task RunContributionAsync(Func<Task> action)
    {
        ContributionBusy = true;
        ContributionError = null;
        Notify();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ContributionError = ErrorHintProvider.GetHint(ex) ?? ex.Message;
        }
        finally
        {
            ContributionBusy = false;
            Notify();
        }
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
    /// + titles) and upload its log - no browser steps. Resumes against any ids already created for this
    /// disc so a retry after a failure doesn't duplicate the contribution.
    /// </summary>
    public async Task SubmitContributionAutomaticallyAsync()
    {
        if (Contribution is null || ContributionBusy || _submittingDisc is null) return;
        if (CurrentRelease is not null && RefuseIncomplete(CurrentRelease)) return;
        var plan = Contribution;
        var disc = _submittingDisc;
        await RunContributionAsync(() => SubmitDiscCoreAsync(plan, disc));
    }

    private async Task SubmitDiscCoreAsync(ContributionPlan plan, ReleaseDisc disc)
    {
        var result = await _contrib.SubmitContributionAsync(
            plan, disc.RawLog, disc.ContributionId, disc.ContributionDiscId);

        // Persist whatever ids were created (even on a partial failure) so a retry resumes instead of
        // creating a duplicate contribution.
        var hash = disc.ContentHash;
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

        ContributionUploaded = result.Success;
        ContributionError = result.Success ? null : result.Error ?? "Submit failed.";
    }

    // The last word before anything is sent: the UI disables Submit while details are missing, but TheDiscDB
    // stores whatever it gets (a malformed locale or region code included), so refuse here too.
    private bool RefuseIncomplete(Release release)
    {
        var missing = ContributionRequirements.Missing(release);
        if (missing.Count == 0) return false;
        ContributionError = $"TheDiscDB needs {ContributionRequirements.Describe(missing)} before this can be submitted.";
        Notify();
        return true;
    }

    /// <summary>Discs of the current release that carry titles to contribute (skip empty discs). A disc still
    /// being ripped waits: a set ripped a few discs at a time submits its finished discs now and the rest
    /// later, into the same contribution.</summary>
    private List<ReleaseDisc> ReleaseDiscsToSubmit
    {
        get
        {
            if (CurrentRelease is not { } release) return [];
            var ripping = ReleaseRipActivity.For(release, _store.GetAll());
            return release.Discs
                .Where(d => d.Titles.Any(t => t.Included) && ripping?.IsRipping(d) != true)
                .OrderBy(d => d.DiscNumber)
                .ToList();
        }
    }

    /// <summary>Number of discs a "submit the whole release" run would send.</summary>
    public int ContributionReleaseDiscCount => ReleaseDiscsToSubmit.Count;

    /// <summary>Build a contribution plan for every disc in the release (for auto-submit's all-disc view).</summary>
    public IReadOnlyList<ContributionPlan> ContributionAllDiscPlans =>
        CurrentRelease is { } rel
            ? ReleaseDiscsToSubmit.Select(d => ContributionPlanBuilder.BuildFromRelease(rel, d, _options.CurrentValue.Contribution.BaseUrl)).ToList()
            : [];

    /// <summary>
    /// Submit the entire release in one go: create a <em>single</em> contribution and add every disc (each
    /// with its titles + log) to it - TheDiscDB models a release as one contribution with many discs.
    /// The contribution id is threaded across discs (reusing an existing one, or the one the first disc
    /// creates); each disc's ids + submitted flag are persisted as it completes, so a failure part-way
    /// leaves the finished discs done and the rest resumable.
    /// </summary>
    public async Task SubmitReleaseAutomaticallyAsync()
    {
        if (CurrentRelease is null || ContributionBusy) return;
        if (RefuseIncomplete(CurrentRelease)) return;
        if (CurrentRelease.IsBoxset)
        {
            await SubmitBoxsetReleaseAutomaticallyAsync();
            return;
        }
        var discs = ReleaseDiscsToSubmit;
        if (discs.Count == 0) return;

        await RunContributionAsync(() => SubmitReleaseCoreAsync(CurrentRelease, discs));
    }

    private async Task SubmitReleaseCoreAsync(Release release, List<ReleaseDisc> discs)
    {
        var baseUrl = _options.CurrentValue.Contribution.BaseUrl;
        // One contribution for the release: start from any disc that already has one.
        string? cid = discs.Select(d => d.ContributionId).FirstOrDefault(id => !string.IsNullOrEmpty(id));
        var allOk = true;

        foreach (var disc in discs)
        {
            var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, baseUrl);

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
                var updated = await _releases.UpdateAsync(release.Id, r =>
                {
                    if (r.FindDisc(hash) is { } d)
                    {
                        d.ContributionId = rc ?? d.ContributionId;
                        d.ContributionDiscId = rd ?? d.ContributionDiscId;
                        if (ok) d.ContributeSubmitted = true;
                    }
                });
                if (updated is not null) CurrentRelease = release = updated;
            }

            if (!result.Success)
            {
                allOk = false;
                ContributionError = $"Disc {disc.DiscNumber}: {result.Error ?? "submit failed."}";
                break;
            }
        }

        ContributionUploaded = allOk;
        if (allOk) ContributionError = null;
    }

    /// <summary>
    /// Submit a box-set release: TheDiscDB models it as one boxset draft (<c>createBoxset</c>, no
    /// TMDB id of its own) plus <em>one contribution per movie</em> - each with that movie's own TMDB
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
            ContributionError = "No movies in this set. Add the set's movies in the Movies panel under Contributions first.";
            Notify();
            return;
        }
        // Each movie's contribution needs its own TMDB id - fail up front with the full list.
        var missing = movies.Where(m => string.IsNullOrWhiteSpace(m.TmdbId)).Select(m => m.Name).ToList();
        if (missing.Count > 0)
        {
            ContributionError = $"Box set: missing TMDB id for {string.Join(", ", missing)}. " +
                "Set each movie's TMDB id in the Movies panel under Contributions.";
            Notify();
            return;
        }

        var release = CurrentRelease;
        await RunContributionAsync(() => SubmitBoxsetCoreAsync(release, discs, movies));
    }

    private async Task SubmitBoxsetCoreAsync(Release release, List<ReleaseDisc> discs, IReadOnlyList<BoxsetMovie> movies)
    {
        var baseUrl = _options.CurrentValue.Contribution.BaseUrl;
        var allOk = true;

        // 1. The boxset draft (resume from the persisted id).
        var boxsetId = release.BoxsetContributionId;
        if (string.IsNullOrEmpty(boxsetId))
        {
            var created = await _contrib.CreateBoxsetAsync(ContributionPlanBuilder.BuildBoxsetPlan(release));
            if (!created.Success)
            {
                ContributionError = $"createBoxset: {created.Error ?? "failed."}";
                return;
            }
            boxsetId = created.BoxsetId;
            var persisted = await _releases.UpdateAsync(release.Id, r => r.BoxsetContributionId = boxsetId);
            if (persisted is not null) CurrentRelease = release = persisted;
        }

        // 2. Per-movie contribution ids, threaded across this run (seeded from persisted resume state).
        // Keyed by the movie's stable id so a shared/renamed movie still resolves.
        var cidByMovie = movies
            .Where(m => !string.IsNullOrEmpty(m.ContributionId))
            .ToDictionary(m => m.Id, m => m.ContributionId!);

        foreach (var disc in discs)
        {
            var owner = BoxsetMovies.OwnerOf(release, disc) ?? movies[0];
            cidByMovie.TryGetValue(owner.Id, out var cid);

            var plan = ContributionPlanBuilder.BuildFromReleaseForMovie(release, disc, owner, boxsetId, baseUrl);
            var resumeDiscId = !string.IsNullOrEmpty(cid) && cid == disc.ContributionId ? disc.ContributionDiscId : null;
            var result = await _contrib.SubmitContributionAsync(plan, disc.RawLog, cid ?? disc.ContributionId, resumeDiscId);

            if (result.ContributionId is not null) cidByMovie[owner.Id] = result.ContributionId;

            var hash = disc.ContentHash;
            var ownerId = owner.Id;
            var (rc, rd, ok) = (result.ContributionId, result.DiscId, result.Success);
            if (rc is not null || rd is not null)
            {
                var updated = await _releases.UpdateAsync(release.Id, r =>
                {
                    if (r.FindDisc(hash) is { } d)
                    {
                        // disc.ContributionId is the owning movie's contribution - kept in sync so the
                        // import-status poller (which keys off it) tracks this disc's movie.
                        d.ContributionId = rc ?? d.ContributionId;
                        d.ContributionDiscId = rd ?? d.ContributionDiscId;
                        if (ok) d.ContributeSubmitted = true;
                    }
                    // Stamp the movie's contribution id on its movie entry for resume.
                    if (rc is not null && r.Movies.FirstOrDefault(m => m.Id == ownerId) is { } rm)
                        rm.ContributionId = rc;
                });
                if (updated is not null) CurrentRelease = release = updated;
            }

            if (!result.Success)
            {
                allOk = false;
                ContributionError = $"Disc {disc.DiscNumber} ({owner.Name}): {result.Error ?? "submit failed."}";
                break;
            }
        }

        ContributionUploaded = allOk;
        if (allOk) ContributionError = null;
    }

    /// <summary>Whether this disc has any submission state worth resetting (submitted flag or stored ids).</summary>
    public bool HasContributionStatus =>
        _submittingDisc is { } d && (d.ContributeSubmitted || !string.IsNullOrEmpty(d.ContributionId) || !string.IsNullOrEmpty(d.ContributionDiscId));

    /// <summary>
    /// Clear this disc's submission state - the submitted flag and the stored TheDiscDB contribution/disc
    /// ids - so the next submit starts a fresh contribution (rather than resuming). Handy for re-testing.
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
        // CurrentRelease intentionally preserved - the next scan appends the next disc.
        Current = Phase.Idle;
        Notify();
    }

    /// <summary>Start fresh for an unrelated disc: clear the active release/set.</summary>
    public void ScanAnother() => Reset();

    /// <summary>Discard the just-scanned disc without ripping and return to the scan form. Whatever opening
    /// Review persisted is rolled back (the disc is detached from the set it was appended to, or the release
    /// created for it is dropped). Mid-set, the set context is kept so the next disc can be scanned right
    /// away; for a one-off scan it's a full reset back to an empty form.</summary>
    /// <summary>Releases an unmatched disc under review could be added to after the fact (the "part of a
    /// set" tick was missed): ones not in TheDiscDB and not yet promoted, plus matched releases with
    /// catalogued discs still to rip. Newest first; never the release opening Review made for this disc.</summary>
    public async Task<IReadOnlyList<Release>> JoinCandidatesAsync()
    {
        var own = _adoption is { CreatedRelease: true } a ? a.ReleaseId : (Guid?)null;
        return (await _releases.GetAllAsync())
            .Where(r => r.Id != own && r.Id != CurrentRelease?.Id && r.PromotedAt is null && r.Discs.Count > 0
                        && (!r.Identified || r.CatalogDiscCount is int c && c > r.Discs.Count))
            .Take(20)
            .ToList();
    }

    /// <summary>
    /// Add the disc under review to an existing release as its next disc. A release not in TheDiscDB just
    /// takes it (like ticking "part of a set" for the previous disc). A matched one has its TheDiscDB entry
    /// fetched and the disc re-identified against it - the disc it fits by title layout, else the first one
    /// still missing - so it rips named, like any disc of that release.
    /// </summary>
    public async Task<string?> JoinReleaseAsync(Guid releaseId)
    {
        if (Result is not { } result) return "Nothing to add.";
        if (await _releases.GetAsync(releaseId) is not { } target) return "That release no longer exists.";

        if (target.Identified)
        {
            if (await _finder.CatalogForAsync(target) is not { Release: { } catalogued } entry)
                return "Couldn't fetch that release from TheDiscDB.";
            var slot = Riparr.Infrastructure.Services.DiscMatchFinder.MissingDiscs(target, catalogued).FirstOrDefault()
                       ?? catalogued.Discs.FirstOrDefault();
            var rescan = Riparr.Infrastructure.Services.ScanService.Recompose(
                result, entry, _options.CurrentValue, result.Upc, slot?.Index ?? 0);
            await ReplaceScanAsync(rescan);
            return null;
        }

        var carried = _adoption?.CarriedBefore;
        await UndoAdoptionAsync();
        await AdoptAsync(result, carryHint: target, carriedBefore: carried);
        _pickedReleaseId = CurrentRelease?.Id;
        PartOfSet = true;
        SetFolderName = CurrentRelease?.MediaFolder ?? result.MediaFolder;
        Notify();
        return null;
    }

    /// <summary>The user's override of a same-UPC join: the disc under review becomes a release of its own.</summary>
    public Task KeepSeparateAsync() => JoinedSameUpcRelease ? MakeSeparateAsync() : Task.CompletedTask;

    /// <summary>Take the disc under review out of the release it was added to (by UPC, as the next disc of
    /// the set, or by the user) into a release of its own. A disc that was already in the release stays.</summary>
    public async Task MakeSeparateAsync()
    {
        if (Result is not { } result || ReleaseLink is ReleaseLinkKind.New or ReleaseLinkKind.KnownDisc) return;
        _keepSeparate = true;
        _pickedReleaseId = null;
        var carried = _adoption?.CarriedBefore;
        await UndoAdoptionAsync();
        await AdoptAsync(result, carryHint: null, carriedBefore: carried);
        PartOfSet = false;
        SetFolderName = CurrentRelease?.MediaFolder ?? result.MediaFolder;
        Notify();
    }

    /// <summary>Undo <see cref="KeepSeparateAsync"/>: add the disc back to the same-UPC release.</summary>
    public async Task JoinSameUpcReleaseAsync()
    {
        if (SameUpcRelease is not { } target || JoinedSameUpcRelease) return;
        _keepSeparate = false;
        await JoinReleaseAsync(target.Id);
    }

    /// <summary>Swap the scan under review for a re-identified one of the same disc (an accepted match
    /// suggestion): roll back what opening Review persisted for the old scan, then adopt the new one.</summary>
    public async Task ReplaceScanAsync(ScanResult scan)
    {
        await UndoAdoptionAsync();
        await AdoptScanAsync(DriveIndex, scan);
    }

    public async Task CancelScanAsync()
    {
        await UndoAdoptionAsync();
        if (CurrentRelease is not null) ScanNextDisc();
        else ScanAnother();
    }

    /// <summary>Finish scanning/ripping this release. The release is already persisted, so this just clears
    /// the session - naming + contributing happen later from the Contributions tab.</summary>
    public void FinishScanning() => Reset();

    public void Reset()
    {
        Result = null;
        Error = null;
        CurrentRelease = null;
        CurrentDisc = null;
        _adoption = null;
        _submittingDisc = null;
        Contribution = null;
        ContributionUploaded = false;
        ContributionError = null;
        LogsUrlInput = "";
        PartOfSet = false;
        SetFolderName = "";
        DiscFormat = "";
        Keep.Clear();
        NameOverride.Clear();
        AudioLangKeep.Clear();
        SubLangKeep.Clear();
        Current = Phase.Idle;
        Notify();
    }

}
