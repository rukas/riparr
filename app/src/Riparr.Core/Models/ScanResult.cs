using Riparr.Core.Evidence;

namespace Riparr.Core.Models;

/// <summary>
/// Everything the Review UI needs after a scan: a release header (resolved name + cover + source)
/// and the per-title grid rows. Produced by the app's scan orchestration.
/// </summary>
public sealed record ScanResult(
    string DiscName,
    ReleaseSource? Source,
    string? MediaTitle,
    int? Year,
    string? ReleaseFullTitle,
    string? CoverUrl,
    int? MatchedDiscIndex,
    int DiscCount,
    string MediaFolder,
    IReadOnlyList<ScanTitle> Titles,
    IReadOnlyList<string> Messages,
    DiscInfo DiscInfo,
    string RawMakeMkvOutput,
    // Release identifiers carried through for the "contribute to TheDiscDB" hand-off. Nullable because
    // a label-only / unresolved scan won't have them; the user fills the gaps on the site.
    string? Upc = null,
    string? Asin = null,
    string? RegionCode = null,
    string? Locale = null,
    string? ReleaseTitle = null,
    string? ReleaseSlug = null,
    string? DiscSlug = null,
    string? ReleaseDate = null,
    string? MediaType = null,
    // TMDB id of the matched media item, carried for the contribute hand-off (the contribution's externalId).
    string? TmdbId = null,
    // Track fork: Identified == matched to a TheDiscDB release (Track A) vs unmatched (Track B). DiscFormat
    // + ReleaseDiscs drive the matched header and the multi-disc checklist.
    bool Identified = false,
    string? DiscFormat = null,
    IReadOnlyList<ReleaseDiscSummary>? ReleaseDiscs = null,
    // Box set: multiple different movies in one release. Title paths carry their own
    // "Movie (Year)/" folder, and the rip's base directory is the library root.
    bool IsBoxset = false,
    // Set when the release's destination library folder (Movies/&lt;Media (Year)&gt; or TV/…) already exists
    // on disk, so the Review screen can warn that this title may already be in the library before ripping.
    // Only meaningful for identified (Track A) scans; unmatched discs have no library folder yet.
    bool ExistsInLibrary = false,
    string? LibraryFolderPath = null,
    // Naming hints read from the mounted disc (Blu-ray disc-library title, BD-J strings, DVD menu
    // button map). Null when the disc's filesystem couldn't be read.
    DiscHints? Hints = null,
    // An unmatched disc that a TheDiscDB title search found by its layout: offered, never applied unasked.
    MatchSuggestion? Suggestion = null,
    // How an identified disc was matched, for the drive card: "Matched by its disc fingerprint", "by UPC
    // 883929563791" or "by its titles (8 of 8 match)". Null when unmatched.
    string? MatchedBy = null);

/// <summary>
/// A catalogued disc an unmatched disc looks like: found by searching TheDiscDB for the disc's own name,
/// then confirmed by its title layout (<see cref="Matching.DiscLayoutMatcher"/>).
/// </summary>
/// <param name="Label">E.g. "War Dogs (2016), disc 1 (4K UHD)".</param>
public sealed record MatchSuggestion(ReleaseResult Release, int DiscIndex, string Label, int Matched, int Total)
{
    public string Describe() => $"{Matched} of {Total} title{(Total == 1 ? "" : "s")} match";
}

/// <summary>A catalogued disc of a matched release, for the multi-disc checklist (which disc is which).</summary>
public sealed record ReleaseDiscSummary(int Index, string? Name, string? Format);

/// <summary>One row in the Review grid: a local (MakeMKV) title with its resolved name + match info.</summary>
public sealed record ScanTitle(
    int LocalIndex,
    string Duration,
    string DisplaySize,
    long Size,
    string? ResolvedName,
    string? DiscDbName,
    string? ItemType,
    string? MatchTier,
    bool IsMapped,
    bool SuggestedKeep,
    string SourceFile,
    int? Season = null,
    int? Episode = null,
    IReadOnlyList<ScanTrack>? Tracks = null,
    // Box set only: the movie's own library folder this title belongs to (or the boxset-level
    // fallback). Composed as "{MovieFolder}/{ResolvedName}" when the user keeps folder splitting on.
    string? MovieFolder = null,
    // The title's place in the disc's playlist graph (play-all, duplicate, region variant, …); null for
    // results built before the graph existed. Drives the Review badges and the default selection.
    TitleRole? Role = null,
    // MakeMKV's comment for the title — on Blu-ray the authoring label, e.g. "SF_Trailer_01".
    string? Comment = null);

/// <summary>
/// One stream of a title for the Review grid's track checkboxes: the parsed MakeMKV attributes
/// flattened to display fields, plus TheDiscDB's catalogued track name when the disc matched
/// (e.g. "Commentary by Denis Villeneuve" — the disc itself rarely labels commentaries).
/// </summary>
public sealed record ScanTrack(
    int Index,
    TrackType Type,
    string Display,
    string Lang,
    string LangDisplay,
    bool IsCommentary,
    bool IsDescriptive,
    bool IsCore,
    bool IsForced,
    string? DiscDbName = null);
