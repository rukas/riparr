namespace Riparr.Core.Models;

/// <summary>
/// The result of a MakeMKV disc scan: the parsed <see cref="DiscInfo"/> plus the raw robot output
/// (kept for the disc summary / log tail).
/// </summary>
public sealed record MakeMkvScanResult(DiscInfo DiscInfo, string RawOutput);
