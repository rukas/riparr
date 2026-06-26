using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// Strips characters that are illegal in filenames. Ports the two sanitization idioms used across
/// <c>Get-OutputFileName</c> / <c>New-MappedTitle</c> (Rip-Disc.ps1): names replace illegal chars
/// with a space and collapse whitespace runs; edition tags replace illegal chars and every
/// whitespace char with an underscore.
/// </summary>
public static partial class FileNameSanitizer
{
    /// <summary><c>[\\/:*?"&lt;&gt;|]</c> → space, then collapse runs of whitespace to one space.</summary>
    public static string SanitizeName(string? name) =>
        CollapseWhitespace().Replace(IllegalChars().Replace(name ?? "", " "), " ");

    /// <summary><c>[\\/:*?"&lt;&gt;|]</c> → underscore, then every single whitespace char → underscore.</summary>
    public static string SanitizeEdition(string? edition) =>
        SingleWhitespace().Replace(IllegalChars().Replace(edition ?? "", "_"), "_");

    /// <summary>
    /// <c>[\\/:*?"&lt;&gt;|]</c> → underscore, keeping spaces. Used for output path segments
    /// (media folder / release folder), mirroring the script's <c>-replace '[\\/:*?"&lt;&gt;|]', '_'</c>.
    /// </summary>
    public static string SanitizePathSegment(string? segment) =>
        IllegalChars().Replace(segment ?? "", "_");

    [GeneratedRegex(@"[\\/:*?""<>|]")]
    private static partial Regex IllegalChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseWhitespace();

    [GeneratedRegex(@"\s")]
    private static partial Regex SingleWhitespace();
}
