namespace Riparr.Core.Models;

/// <summary>
/// The parsed result of a MakeMKV disc scan: disc name/type, optional content hash, the local
/// titles, and any surfaced MakeMKV messages.
/// </summary>
public sealed class DiscInfo
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public List<LocalTitle> Titles { get; set; } = [];

    /// <summary>How long MakeMKV's scan of this disc took - the cost every per-title rip pays again
    /// (see <see cref="RipBatchPlanner"/>). Null for scans that weren't timed.</summary>
    public double? ScanSeconds { get; set; }

    /// <summary>Notable MakeMKV messages (codes 2000-4999), formatted "code - message".</summary>
    public List<string> Errors { get; set; } = [];
}
