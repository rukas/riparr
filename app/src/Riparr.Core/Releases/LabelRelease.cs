namespace Riparr.Core.Releases;

/// <summary>
/// The synthetic identity a last-resort <em>label-tier</em> release carries when a disc matched nothing
/// on TheDiscDB or Amazon — built from the disc's volume label. These values (a <c>LABEL-&lt;name&gt;</c>
/// ASIN and a <c>&lt;name&gt; (Label)</c> title) exist only as internal identity/dedup keys, so the
/// contribution hand-off must never surface them as real Amazon/DiscDB metadata. Centralized here so the
/// producer (ReleaseResolver) and the consumers (contribution UI) can't drift apart.
/// </summary>
public static class LabelRelease
{
    private const string AsinPrefix = "LABEL-";
    private const string TitleSuffix = " (Label)";

    /// <summary>The synthetic ASIN sentinel for a disc label (<c>LABEL-&lt;name&gt;</c>).</summary>
    public static string SyntheticAsin(string discName) => AsinPrefix + discName;

    /// <summary>The synthetic full-title sentinel for a disc label (<c>&lt;name&gt; (Label)</c>).</summary>
    public static string SyntheticTitle(string discName) => discName + TitleSuffix;

    /// <summary>Whether an ASIN is the synthetic label sentinel rather than a real Amazon ASIN.</summary>
    public static bool IsSyntheticAsin(string? asin) =>
        asin is not null && asin.StartsWith(AsinPrefix, System.StringComparison.Ordinal);

    /// <summary>Whether a release title is the synthetic label sentinel rather than a real release name.</summary>
    public static bool IsSyntheticTitle(string? title) =>
        title is not null && title.EndsWith(TitleSuffix, System.StringComparison.Ordinal);
}
