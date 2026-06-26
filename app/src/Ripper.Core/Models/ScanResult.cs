namespace Ripper.Core.Models;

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
    string RawMakeMkvOutput);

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
    string SourceFile);
