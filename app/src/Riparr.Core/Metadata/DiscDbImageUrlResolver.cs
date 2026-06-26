using System.Text.RegularExpressions;

namespace Riparr.Core.Metadata;

/// <summary>
/// Resolves a DiscDB image reference to an absolute URL. Direct port of
/// <c>ConvertTo-DiscDbImageUrl</c> (Rip-Disc.ps1): DiscDB image fields are relative paths resolved
/// against the images host; already-absolute URLs (e.g. Amazon) pass through unchanged. Returns
/// <c>null</c> for empty/whitespace input.
/// </summary>
public static partial class DiscDbImageUrlResolver
{
    public const string ImageBaseUrl = "https://thediscdb.com/images/";

    public static string? Resolve(string? imageRef)
    {
        if (string.IsNullOrWhiteSpace(imageRef)) return null;
        if (AbsoluteUrl().IsMatch(imageRef)) return imageRef;
        return ImageBaseUrl + imageRef.TrimStart('/');
    }

    [GeneratedRegex("^https?://")]
    private static partial Regex AbsoluteUrl();
}
