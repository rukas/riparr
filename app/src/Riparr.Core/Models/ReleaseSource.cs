namespace Riparr.Core.Models;

/// <summary>
/// Where a resolved <see cref="ReleaseResult"/> came from, so consumers can branch on the source
/// instead of duck-typing: DiscDB or disc label.
/// </summary>
public enum ReleaseSource
{
    DiscDb,
    /// <summary>Legacy: the retired Amazon lookup. Kept so releases saved with it still load.</summary>
    Amazon,
    Label,
}
