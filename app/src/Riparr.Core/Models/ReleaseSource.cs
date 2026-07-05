namespace Riparr.Core.Models;

/// <summary>
/// Where a resolved <see cref="ReleaseResult"/> came from, so consumers can branch on the source
/// instead of duck-typing: DiscDB, Amazon, or disc label.
/// </summary>
public enum ReleaseSource
{
    DiscDb,
    Amazon,
    Label,
}
