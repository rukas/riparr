namespace Ripper.Core.Models;

/// <summary>
/// The result of a MakeMKV disc scan: the parsed <see cref="DiscInfo"/> plus the raw robot output
/// (kept for the disc summary / log tail). Ports the <c>@{ DiscInfo; RawOutput }</c> shape returned
/// by <c>Get-DiscMediaInfo</c> (Rip-Disc.ps1).
/// </summary>
public sealed record MakeMkvScanResult(DiscInfo DiscInfo, string RawOutput);
