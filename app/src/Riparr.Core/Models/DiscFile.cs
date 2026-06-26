namespace Riparr.Core.Models;

/// <summary>
/// A single media file on a disc (a Blu-ray <c>.m2ts</c> or DVD <c>.VOB</c>), reduced to just the
/// name and byte size — the only inputs the DiscDB content hash needs.
/// </summary>
public sealed record DiscFile(string Name, long Size);
