using System.Text.Json.Serialization;
using Riparr.Core.Evidence;
using Riparr.Core.Models;

namespace Riparr.Core.Releases;

/// <summary>Overall rip lifecycle of a release. Contribution readiness is orthogonal - see the
/// computed <see cref="Release.AllTitlesNamed"/> / <see cref="Release.AllSubmitted"/> properties.</summary>
public enum ReleaseStatus
{
    /// <summary>Scanned/known, but no disc has been ripped yet.</summary>
    Scanned,

    /// <summary>At least one disc ripped or ripping, but not all included discs are done.</summary>
    Ripping,

    /// <summary>Every disc has been ripped successfully.</summary>
    Ripped,

    /// <summary>All discs attempted but at least one failed (and none are still ripping).</summary>
    Partial,
}

/// <summary>Rip state of a single disc within a release.</summary>
public enum RipDiscState
{
    NotRipped,
    Ripping,
    Ripped,
    Failed,
    Partial,
}

/// <summary>
/// The persistent system of record for a disc release - the single "release object" that both the rip
/// flow and the contribute flow read and write. Replaces the old split between rip history (per-disc
/// rows) and contribution drafts (a separate release-shaped aggregate): rip history and contributions
/// are now views of this. Owns the disc metadata (the raw MakeMKV log + parsed <see cref="DiscInfo"/>)
/// so nothing needs to be written to disk. Mutable (like <see cref="DiscInfo"/>) so the UI binds to it
/// directly and the store round-trips the discs as JSON.
/// </summary>
public sealed class Release
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // Release-level identity, carried from the scan/resolve (and the contribution create step).
    public string? MediaTitle { get; set; }
    public int? Year { get; set; }
    public string? Upc { get; set; }
    public string? Asin { get; set; }
    public string? RegionCode { get; set; }
    public string? Locale { get; set; }
    public string? ReleaseTitle { get; set; }
    public string? ReleaseSlug { get; set; }
    public string? ReleaseDate { get; set; }
    public string? CoverUrl { get; set; }

    /// <summary>The back of the box: a photo stored by Riparr (<see cref="CoverUrls.Local"/>) or a remote URL.
    /// Sent to TheDiscDB with the contribution; not copied into the library.</summary>
    public string? BackCoverUrl { get; set; }

    public ReleaseSource? Source { get; set; }

    /// <summary>"Movie" or "Series" (DiscDB's media-item vocabulary); null when never determined.
    /// DiscDB-matched scans are authoritative; unmatched scans carry a title heuristic the user can
    /// correct on /contributions.</summary>
    public string? MediaType { get; set; }

    /// <summary>The TMDB id of the resolved media item, carried from a DiscDB match. Required as the
    /// contribution's <c>externalId</c> so the release links to the right movie/series; null for an
    /// unmatched/label release (the user must supply it before automated submit).</summary>
    public string? TmdbId { get; set; }

    /// <summary>Whether this is a TV release. Rows that predate <see cref="MediaType"/> fall back to
    /// "any title has a season" so their existing TV-style behavior (season-based disc slugs) is kept.</summary>
    public bool IsSeries =>
        MediaTypeDetector.IsSeriesType(MediaType)
        || (MediaType is null && Discs.Any(d => d.Titles.Any(t => t.Season is not null)));

    /// <summary>True when matched to a TheDiscDB release (Track A): we know the disc list + per-title names.</summary>
    public bool Identified { get; set; }

    /// <summary>User opted out of contributing this unmatched release to TheDiscDB. It's treated as a
    /// finished item (moves to the Library section, submit prompts hidden) even though it was never
    /// submitted - the "I just want it in my library" case. Reversible.</summary>
    public bool ContributionSkipped { get; set; }

    /// <summary>User-asserted on /contributions: this unmatched release is a box set (multiple
    /// different movies). Promote then gives each movie its own library folder. The set's movies are
    /// an explicit list (<see cref="Movies"/>); each title points at one via <see cref="ReleaseTitle.MovieId"/>.</summary>
    public bool IsBoxset { get; set; }

    /// <summary>The movies this box set contains (see <see cref="IsBoxset"/>) - the single source of
    /// truth for each movie's name/year/TMDB id/contribution id, edited once in the "Movies in this set"
    /// panel. Titles reference an entry by <see cref="ReleaseTitle.MovieId"/>. Empty for a non-box-set
    /// release, and for legacy box sets until <see cref="BoxsetMovies.MigrateLegacy"/> back-fills it from
    /// the old per-title fields. Rides in its own JSON column.</summary>
    public List<BoxsetMovie> Movies { get; set; } = [];

    /// <summary>The TheDiscDB boxset (encoded) id created by the automated boxset submit - resume
    /// state so a retry attaches the per-movie contributions to the same boxset draft.</summary>
    public string? BoxsetContributionId { get; set; }

    /// <summary>Library folder and stable grouping key (e.g. <c>Movie (Year)</c>), under which titles sit.</summary>
    public string MediaFolder { get; set; } = "";

    /// <summary>Catalogued disc count from TheDiscDB - authoritative when <see cref="Identified"/>;
    /// <c>null</c> for an unmatched set, where <see cref="DiscCount"/> grows as discs are added.</summary>
    public int? CatalogDiscCount { get; set; }

    public List<ReleaseDisc> Discs { get; set; } = [];

    /// <summary>User asserted on the Rips page that they're done ripping this release even though not every
    /// catalogued disc was inserted (e.g. they only wanted the 4K disc of a Blu-ray + 4K set). Once set,
    /// <see cref="RecomputeStatus"/> counts only the discs actually present instead of <see cref="DiscCount"/>,
    /// so the release reads as fully "Ripped" rather than sitting in progress forever.</summary>
    public bool RipComplete { get; set; }

    public ReleaseStatus Status { get; set; } = ReleaseStatus.Scanned;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this release's identify-mode rips were moved into the library layout ("Promote to
    /// library"); null if never promoted. Orthogonal to <see cref="Status"/>, like contribution readiness.</summary>
    public DateTimeOffset? PromotedAt { get; set; }

    /// <summary>When the background DiscDB re-check found this previously-unidentified release in the
    /// catalogue and applied its identity; null if it was never re-identified that way. Keeps the release
    /// visible on /contributions after <see cref="Identified"/> flips (that page filters on unidentified)
    /// and drives its "Identified - ready to promote" badge until the user promotes.</summary>
    public DateTimeOffset? ReidentifiedAt { get; set; }

    /// <summary>A short label for lists (media title + year, falling back to the release/disc name).</summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(MediaTitle)
            ? Year is int y ? $"{MediaTitle} ({y})" : MediaTitle!
            : !string.IsNullOrWhiteSpace(ReleaseTitle) ? ReleaseTitle!
            : Discs.FirstOrDefault()?.DiscName is { Length: > 0 } dn ? dn
            : "Untitled release";

    /// <summary>Total discs for display: the catalogued count when known, else the discs seen so far.</summary>
    public int DiscCount => CatalogDiscCount is int c && c > 0 ? c : Discs.Count;

    public int RippedDiscCount => Discs.Count(d => d.RipState == RipDiscState.Ripped);

    // --- Contribution readiness (orthogonal to rip status) ---
    public IEnumerable<ReleaseTitle> IncludedTitles => Discs.SelectMany(d => d.Titles.Where(t => t.Included));
    public int IncludedTitleCount => IncludedTitles.Count();
    public int UnnamedTitleCount => IncludedTitles.Count(t => string.IsNullOrWhiteSpace(t.DiscDbName));
    public bool AllTitlesNamed => IncludedTitleCount > 0 && UnnamedTitleCount == 0;
    public bool AllSubmitted => Discs.Count > 0 && Discs.All(d => d.ContributeSubmitted);
    public bool AllImported => Discs.Count > 0 && Discs.All(d => d.ContributionImported);

    /// <summary>The disc matching a re-scan's content hash, or <c>null</c>.</summary>
    public ReleaseDisc? FindDisc(string? contentHash) =>
        string.IsNullOrEmpty(contentHash)
            ? null
            : Discs.FirstOrDefault(d => string.Equals(d.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase));

    /// <summary>Write a finished rip's per-title outcomes back onto the matching disc, then refresh status.
    /// Locates the disc by content hash, falling back to <paramref name="discNumber"/> when the hash is
    /// empty/unknown (an unreadable disc structure yields no hash) so results aren't silently dropped.</summary>
    public void ApplyRipResults(string? contentHash, string outputDirectory, IEnumerable<RipJobTitle> titles, int? discNumber = null)
    {
        var disc = FindDisc(contentHash)
            ?? (discNumber is int dn ? Discs.FirstOrDefault(d => d.DiscNumber == dn) : null);
        if (disc is null) return;

        disc.OutputDirectory = outputDirectory;
        foreach (var jt in titles)
        {
            var rt = disc.Titles.FirstOrDefault(t => t.Index == jt.TitleIndex);
            if (rt is null) continue;
            rt.RipStatus = jt.Status;
            rt.Error = jt.Error;
            if (jt.Status == RipJobStatus.Completed)
            {
                // Prefer the worker-recorded path: a collision-renamed " (2)" file must not be recorded
                // under the original name (which points at the older rip still sitting there).
                rt.OutputPath = jt.OutputPath ?? Path.Combine(outputDirectory, jt.OutputFileName + ".mkv");
                if (!string.IsNullOrEmpty(jt.TrackSummary)) rt.TrackSummary = jt.TrackSummary;
            }
        }

        disc.RipState = DeriveDiscState(disc.Titles.Where(t => t.Included).ToList());
        // A canceled rip didn't finish anything, so it doesn't count as this disc's latest rip.
        if (titles.Any(t => t.Status is RipJobStatus.Completed or RipJobStatus.Failed))
            disc.RippedAt = DateTimeOffset.UtcNow;
        RecomputeStatus();
    }

    /// <summary>Recompute <see cref="Status"/> from the discs' rip states. Call after any rip update.
    /// "Ripped" normally requires every <em>catalogued</em> disc (see <see cref="DiscCount"/>), so a matched
    /// multi-disc release stays in progress until the discs the user hasn't inserted are also done - unless
    /// <see cref="RipComplete"/> is set, which counts only the discs actually present.</summary>
    public void RecomputeStatus()
    {
        if (Discs.Count == 0 || Discs.All(d => d.RipState == RipDiscState.NotRipped))
        {
            Status = ReleaseStatus.Scanned;
            return;
        }
        // A disc actively ripping is the only true "Ripping" - check it before deciding done vs. partial.
        if (Discs.Any(d => d.RipState == RipDiscState.Ripping))
        {
            Status = ReleaseStatus.Ripping;
            return;
        }
        // How many discs we expect ripped: the catalogued count normally, or just the ones present once the
        // user has marked the release complete (the discs they skipped aren't coming).
        var expected = RipComplete ? Discs.Count : DiscCount;
        if (RippedDiscCount >= expected && Discs.All(d => d.RipState == RipDiscState.Ripped))
            Status = ReleaseStatus.Ripped;
        else
            // Some discs ripped, the rest failed/partial or simply not inserted, and nothing is in flight -
            // that's a partial rip, not an active one. (This used to fall through to "Ripping", which left a
            // stuck "Ripping…" on a release the user had stopped ripping.)
            Status = ReleaseStatus.Partial;
    }

    private static RipDiscState DeriveDiscState(List<ReleaseTitle> titles)
    {
        if (titles.Count == 0) return RipDiscState.NotRipped;
        if (titles.Any(t => t.RipStatus == RipJobStatus.Running)) return RipDiscState.Ripping;

        var done = titles.Count(t => t.RipStatus == RipJobStatus.Completed);
        var failed = titles.Count(t => t.RipStatus == RipJobStatus.Failed);
        if (done == titles.Count) return RipDiscState.Ripped;
        if (failed > 0) return done > 0 ? RipDiscState.Partial : RipDiscState.Failed;
        return done > 0 ? RipDiscState.Partial : RipDiscState.NotRipped;
    }
}

/// <summary>One physical disc of a release: identity (content hash), the cached DiscDB payload
/// (<see cref="RawLog"/> + <see cref="DiscInfo"/>), its titles, and rip/contribute status.</summary>
public sealed class ReleaseDisc
{
    /// <summary>1-based disc number within the release.</summary>
    public int DiscNumber { get; set; } = 1;

    public string DiscName { get; set; } = "";

    /// <summary>"Blu-ray" / "4K UHD" / "DVD" - the user can refine when contributing.</summary>
    public string Format { get; set; } = "Blu-ray";

    public string Slug { get; set; } = "";

    /// <summary>Local content hash; a re-scan of the same disc resolves back to this disc.</summary>
    public string ContentHash { get; set; } = "";

    /// <summary>The raw <c>makemkvcon --robot info</c> log - the TheDiscDB contribution payload, cached so
    /// the disc never needs re-inserting to submit and nothing is written to disk.</summary>
    public string RawLog { get; set; } = "";

    /// <summary>Full parsed MakeMKV structure (titles, segment maps, content hash).</summary>
    public DiscInfo DiscInfo { get; set; } = new();

    /// <summary>Naming hints read from the disc's filesystem at scan time (Blu-ray disc-library
    /// metadata + BD-J strings, DVD menu button map). Rides in the discs JSON - no schema change.</summary>
    public DiscHints? Hints { get; set; }

    public List<ReleaseTitle> Titles { get; set; } = [];

    public RipDiscState RipState { get; set; } = RipDiscState.NotRipped;

    /// <summary>Where this disc's titles were ripped to, once ripped.</summary>
    public string? OutputDirectory { get; set; }

    /// <summary>When this disc's latest rip finished (completed or failed). <c>null</c> for discs ripped before
    /// this was recorded; the status API then falls back to the release's <c>UpdatedAt</c>.</summary>
    public DateTimeOffset? RippedAt { get; set; }

    /// <summary>True once this disc's TheDiscDB hand-off (log upload + identify) has been completed.</summary>
    public bool ContributeSubmitted { get; set; }

    /// <summary>TheDiscDB contribution (encoded) id created by the automated GraphQL submit, once known.
    /// Persisted so a submit interrupted mid-flow resumes against the same contribution instead of
    /// creating a duplicate. Rides in the discs JSON - no schema change.</summary>
    public string? ContributionId { get; set; }

    /// <summary>TheDiscDB contribution-disc (encoded) id created by the automated submit, once known.
    /// Paired with <see cref="ContributionId"/> to resume item-adds / log-upload after a failure.</summary>
    public string? ContributionDiscId { get; set; }

    /// <summary>Last-known TheDiscDB review status of the contribution (CONSTANT_CASE, e.g. "PENDING",
    /// "IMPORTED", "REJECTED"), refreshed by polling <c>myContributions</c>; null until first checked.
    /// Rides in the discs JSON - no schema change.</summary>
    public string? ContributionStatus { get; set; }

    /// <summary>True once TheDiscDB has imported the contribution into the public catalogue (terminal).</summary>
    public bool ContributionImported => string.Equals(ContributionStatus, "IMPORTED", StringComparison.Ordinal);
}

/// <summary>
/// One title on a release disc: the cached MakeMKV structure, the rip destination + outcome, and the
/// contribution fields (name/type/season/episode) the user fills in after watching.
/// </summary>
public sealed class ReleaseTitle
{
    public int Index { get; set; }

    // Cached structure (what the user matches against what they watched).
    public string Duration { get; set; } = "";
    public string DisplaySize { get; set; } = "";
    public long Size { get; set; }
    public int Chapters { get; set; }
    public string SourceFile { get; set; } = "";
    public string SegmentMap { get; set; } = "";

    /// <summary>Whether this title is kept for the rip / contribution.</summary>
    public bool Included { get; set; } = true;

    /// <summary>Whether this title's ripped file is copied into the media library when the release is
    /// promoted. Orthogonal to <see cref="Included"/>: a title can be identified/contributed to TheDiscDB
    /// yet left out of the library (e.g. trailers ripped only to name the disc). An included title that's
    /// not promoted has its staged file cleaned up alongside excluded titles after a successful promote.</summary>
    public bool PromoteToLibrary { get; set; } = true;

    /// <summary>Rip destination filename (relative to the media folder), e.g. <c>Season 01/Show - S01E01</c>.</summary>
    public string? OutputFileName { get; set; }

    /// <summary>The DiscDB title name submitted when contributing (filled in after watching).</summary>
    public string? DiscDbName { get; set; }

    public string Type { get; set; } = "Extra";
    public int? Season { get; set; }
    public int? Episode { get; set; }

    /// <summary>Box set (see <see cref="Release.IsBoxset"/>): which movie of the set this title belongs
    /// to - points at a <see cref="BoxsetMovie.Id"/> in <see cref="Release.Movies"/>. Null for an
    /// unassigned title (promotes to the set-level folder) or a non-box-set title. Rides in the discs JSON.</summary>
    public Guid? MovieId { get; set; }

    // --- Legacy per-title box-set fields (pre-Movies-list). Kept for back-compat deserialization and
    // one-time migration by BoxsetMovies.MigrateLegacy, which folds them into Release.Movies + MovieId.
    // New code reads/writes the movie entry, not these. ---

    /// <summary>Legacy: the release year of the movie this MainMovie title is. Superseded by
    /// <see cref="BoxsetMovie.Year"/>.</summary>
    public int? MovieYear { get; set; }

    /// <summary>Legacy: which movie of the set this extra belongs to (a MainMovie base name).
    /// Superseded by <see cref="MovieId"/>.</summary>
    public string? MovieName { get; set; }

    /// <summary>Legacy: the TMDB id of the movie this MainMovie title is. Superseded by
    /// <see cref="BoxsetMovie.TmdbId"/>.</summary>
    public string? MovieTmdbId { get; set; }

    /// <summary>Legacy: the TheDiscDB contribution id created for this MainMovie's movie. Superseded by
    /// <see cref="BoxsetMovie.ContributionId"/>.</summary>
    public string? MovieContributionId { get; set; }

    public RipJobStatus RipStatus { get; set; } = RipJobStatus.Queued;
    public string? Error { get; set; }

    /// <summary>A contact sheet (3×3 frames) was generated for this title's ripped file; served from
    /// the evidence store by release id + disc + title. Rides in the discs JSON.</summary>
    public bool HasContactSheet { get; set; }

    /// <summary>Subtitles were sampled for this title (episode-length titles of episodic releases): a
    /// rendered strip and/or dialogue text sits next to the contact sheet. Set once tried, so a title
    /// without subtitles isn't re-probed. Rides in the discs JSON.</summary>
    public bool SubtitlesSampled { get; set; }

    /// <summary>The latest AI naming proposal for this title, kept for display and tuning (compare with
    /// what the user finally chose). Rides in the discs JSON.</summary>
    public AiProposal? Proposal { get; set; }

    /// <summary>Path of the ripped file (the handle the user watches to identify the title), if any.</summary>
    public string? OutputPath { get; set; }

    /// <summary>Which audio/subtitle tracks the completed rip kept (human-readable), if known.</summary>
    public string? TrackSummary { get; set; }

    /// <summary>Start of each chapter of the ripped file in seconds (chapter 1 first), read after the rip
    /// for episode splitting; null until read. Rides in the discs JSON.</summary>
    public List<double>? ChapterStarts { get; set; }

    /// <summary>Riparr's proposal that this title holds several episodes, and where they start. Null when
    /// it was never checked or doesn't look like several episodes. Rides in the discs JSON.</summary>
    public SplitProposal? SplitProposal { get; set; }

    /// <summary>A release-wide episode split check has looked at this ripped title (checked it, or passed
    /// over it as too short, a play-all, or a missing file), so "check and name all discs" can skip it.
    /// Rides in the discs JSON.</summary>
    public bool SplitChecked { get; set; }

    /// <summary>The episodes this title was split into (one file each), in order; empty when not split.
    /// A split title is promoted part by part and contributed to TheDiscDB as one whole title.</summary>
    public List<TitlePart> Parts { get; set; } = [];

    /// <summary>True when the title has been split into episode files.</summary>
    [JsonIgnore]
    public bool IsSplit => Parts.Count > 0;

    /// <summary>The file name to show for this title: the file on disk once it's ripped (promoting to the
    /// library renames it, so it can differ from <see cref="OutputFileName"/>), else the planned name.</summary>
    [JsonIgnore]
    public string DisplayFileName => string.IsNullOrEmpty(OutputPath)
        ? (OutputFileName ?? DiscDbName ?? $"Title {Index:00}") + ".mkv"
        // Either separator: a data folder moved between Windows and Docker keeps the paths it was written with.
        : OutputPath[(OutputPath.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>Every file this title has on disk: its ripped file, then its episode files when split.</summary>
    [JsonIgnore]
    public IEnumerable<string> RippedFiles =>
        new[] { OutputPath }.Concat(Parts.Select(p => p.OutputPath)).OfType<string>().Where(p => p.Length > 0);
}

/// <summary>A proposed episode split of one title, as persisted on <see cref="ReleaseTitle.SplitProposal"/>.</summary>
public sealed class SplitProposal
{
    /// <summary>The chapters each episode starts at, 1 first.</summary>
    public List<int> StartChapters { get; set; } = [];

    /// <summary>Each proposed episode's length in seconds, in order (for display).</summary>
    public List<double> PartSeconds { get; set; } = [];

    /// <summary>"menu", "signals" or "ai".</summary>
    public string Source { get; set; } = "";

    public double Confidence { get; set; }
    public string Reason { get; set; } = "";

    /// <summary>The user said this title isn't several episodes; the proposal stays hidden.</summary>
    public bool Dismissed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One episode cut out of a split title: its chapter range, its own file and its own name.</summary>
public sealed class TitlePart
{
    /// <summary>1-based position within the title.</summary>
    public int Number { get; set; }

    public int FirstChapter { get; set; }
    public int LastChapter { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }

    public string? Name { get; set; }
    public string Type { get; set; } = "Episode";
    public int? Season { get; set; }
    public int? Episode { get; set; }

    /// <summary>Whether this episode is copied into the library on promote.</summary>
    public bool PromoteToLibrary { get; set; } = true;

    /// <summary>The part's own file, next to the title's ripped file.</summary>
    public string? OutputPath { get; set; }

    /// <summary>A contact sheet was made for this episode's file (see <see cref="ReleaseTitle.HasContactSheet"/>).</summary>
    public bool HasContactSheet { get; set; }

    /// <summary>Its dialogue was sampled (see <see cref="ReleaseTitle.SubtitlesSampled"/>).</summary>
    public bool SubtitlesSampled { get; set; }

    /// <summary>The latest AI naming proposal for this episode.</summary>
    public AiProposal? Proposal { get; set; }

    [JsonIgnore]
    public string Duration => Splitting.EpisodeSplitPlanner.Clock(EndSeconds - StartSeconds);
}

/// <summary>An AI naming proposal for one title, as persisted on <see cref="ReleaseTitle.Proposal"/>.</summary>
public sealed class AiProposal
{
    public string Type { get; set; } = "Extra";
    public string Name { get; set; } = "";
    public int? Season { get; set; }
    public int? Episode { get; set; }

    /// <summary>False when the model thinks the title doesn't deserve a library slot (menu, logo, ad, play-all).</summary>
    public bool Keep { get; set; } = true;

    /// <summary>False for titles TheDiscDB leaves unnamed (menus, logos, warnings, ads): the name stays a
    /// suggestion and the title is left out of the contribution.</summary>
    public bool Contribute { get; set; } = true;

    /// <summary>Already applied to the title once, so applying again doesn't undo what the user changed since.</summary>
    public bool Applied { get; set; }

    public double Confidence { get; set; }
    public string Reason { get; set; } = "";
    public string Model { get; set; } = "";
    public string PromptVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
