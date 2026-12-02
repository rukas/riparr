using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// Strips characters that are illegal in filenames: names replace illegal chars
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
    public static string SanitizePathSegment(string? segment)
    {
        var cleaned = IllegalChars().Replace(segment ?? "", "_");
        // An all-dots segment ("." / "..") would resolve to the current or parent directory once combined
        // into a path, letting a user-typed name escape the output root - never a real file or folder name.
        var trimmed = cleaned.Trim();
        return trimmed.Length > 0 && trimmed.Trim('.').Length == 0 ? cleaned.Replace('.', '_') : cleaned;
    }

    [GeneratedRegex(@"[\\/:*?""<>|]")]
    private static partial Regex IllegalChars();

    [GeneratedRegex(@"[\\/:*?""<>|{}]")]
    private static partial Regex EditionIllegalChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex CollapseWhitespace();
}
