namespace Ripper.Core.Models;

/// <summary>
/// Where a resolved <see cref="ReleaseResult"/> came from, so consumers can branch on the source
/// instead of duck-typing. Ports the <c>'DiscDB' | 'Amazon' | 'Label'</c> ValidateSet from
/// <c>New-ReleaseResult</c> (Rip-Disc.ps1).
/// </summary>
public enum ReleaseSource
{
    DiscDb,
    Amazon,
    Label,
}
