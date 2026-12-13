namespace Riparr.Core.Agents;

/// <summary>
/// A Riparr Agent's version against its server's. The two ship together under one version (each v* release on
/// GitHub carries RiparrAgent.exe), so an agent older than its server can be pointed straight at the matching
/// download. Builds that aren't releases (an agent reporting "test", say) never compare as older.
/// </summary>
public static class AgentVersions
{
    /// <summary>The GitHub repository the releases are published in.</summary>
    public const string Repository = "rukas/riparr";

    /// <summary>The direct download of RiparrAgent.exe for a release version ("0.1.4" or "v0.1.4").</summary>
    public static string DownloadUrl(string version) =>
        $"https://github.com/{Repository}/releases/download/v{Clean(version)}/RiparrAgent.exe";

    /// <summary>The direct download of RiparrAgent.exe from the latest release.</summary>
    public const string LatestDownloadUrl = $"https://github.com/{Repository}/releases/latest/download/RiparrAgent.exe";

    /// <summary>A version as releases are tagged, without a leading "v" or a "+commit" suffix.</summary>
    public static string Clean(string version) => version.Trim().TrimStart('v', 'V').Split('+')[0];

    /// <summary>The agent is an older release than the server. False when either version isn't a release
    /// version, or when they can't be compared.</summary>
    public static bool IsOutdated(string? agentVersion, string? serverVersion) =>
        Compare(agentVersion, serverVersion) < 0;

    /// <summary>Like <see cref="IComparer{T}.Compare"/>; null when either isn't a version. A pre-release
    /// ("1.2.0-beta") is older than its release.</summary>
    public static int? Compare(string? a, string? b)
    {
        if (!TryParse(a, out var na, out var pa) || !TryParse(b, out var nb, out var pb)) return null;
        var byNumber = na.CompareTo(nb);
        if (byNumber != 0) return Math.Sign(byNumber);
        return (pa, pb) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => Math.Sign(string.CompareOrdinal(pa, pb)),
        };
    }

    private static bool TryParse(string? text, out Version number, out string? preRelease)
    {
        number = new Version();
        preRelease = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = Clean(text);
        var dash = clean.IndexOf('-');
        if (!Version.TryParse(dash < 0 ? clean : clean[..dash], out var parsed)) return false;
        number = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        preRelease = dash < 0 ? null : clean[(dash + 1)..];
        return true;
    }
}
