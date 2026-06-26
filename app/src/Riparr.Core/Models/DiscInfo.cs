namespace Riparr.Core.Models;

/// <summary>
/// The parsed result of a MakeMKV disc scan: disc name/type, optional content hash, the local
/// titles, and any surfaced MakeMKV messages. Ports the <c>$discInfo</c> hashtable from
/// <c>Parse-MakeMKVOutput</c> (Rip-Disc.ps1).
/// </summary>
public sealed class DiscInfo
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public List<LocalTitle> Titles { get; set; } = [];

    /// <summary>Notable MakeMKV messages (codes 2000-4999), formatted "code - message".</summary>
    public List<string> Errors { get; set; } = [];
}
