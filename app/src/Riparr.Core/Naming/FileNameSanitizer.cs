using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// Strips characters that are illegal in filenames. Ports the sanitization idioms used across
/// <c>Get-OutputFileName</c> / <c>New-MappedTitle</c> (Rip-Disc.ps1): names replace illegal chars
/// with a space and collapse whitespace runs.
/// </summary>
public static partial class FileNameSanitizer
{
    /// <summary><c>[\\/:*?"&lt;&gt;|]</c> → space, then collapse runs of whitespace to one space.</summary>
    public static string SanitizeName(string? name) =>
        CollapseWhitespace().Replace(IllegalChars().Replace(name ?? "", " "), " ");

    /// <summary>Illegal chars <em>and braces</em> → underscore, whitespace runs collapsed to one
    /// space. The text sits inside a Plex <c>{edition-X}</c> tag, which keeps spaces
    /// ("Director's Cut") and must not contain nested braces. (The old all-underscore form belonged
    /// to the pre-template underscore naming scheme.)</summary>
    public static string SanitizeEdition(string? edition) =>
        CollapseWhitespace().Replace(EditionIllegalChars().Replace(edition ?? "", "_"), " ").Trim();

    /// <summary>
    /// <c>[\\/:*?"&lt;&gt;|]</c> → underscore, keeping spaces. Used for output path segments
    /// (media folder / release folder), mirroring the script's <c>-replace '[\\/:*?"&lt;&gt;|]', '_'</c>.
    /// </summary>
    public static string SanitizePathSegment(string? segment) =>
        IllegalChars().Replace(segment ?? "", "_");

    [GeneratedRegex(@"[\\/:*?""<>|]")]
    private static partial Regex IllegalChars();

    [GeneratedRegex(@"[\\/:*?""<>|{}]")]
    private static partial Regex EditionIllegalChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseWhitespace();
}
