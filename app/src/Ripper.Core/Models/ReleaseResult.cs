namespace Ripper.Core.Models;

/// <summary>
/// A resolved release, normalized regardless of where it came from (DiscDB, Amazon, or disc label).
/// Consumers branch on <see cref="Source"/>. Ports the wrapper from <c>New-ReleaseResult</c>
/// (Rip-Disc.ps1). <see cref="ImageUrl"/> is mutable because the Amazon-bridge tier backfills it
/// from the Amazon cover when DiscDB has none.
/// </summary>
public sealed class ReleaseResult
{
    public required ReleaseSource Source { get; init; }
    public DiscDbMediaItem? MediaItem { get; init; }
    public DiscDbRelease? Release { get; init; }
    public string? ImageUrl { get; set; }
}
