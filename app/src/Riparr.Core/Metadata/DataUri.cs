namespace Riparr.Core.Metadata;

/// <summary>
/// Helpers for <c>data:</c> URIs. A user-uploaded cover image is inlined on the release's cover field as a
/// base64 data URI (no file to manage, previews natively, round-trips through the store); the rip worker
/// decodes it back to bytes to write <c>front.jpg</c>. http(s) covers (Amazon/DiscDB) are left to a normal
/// download and report <c>false</c> here.
/// </summary>
public static class DataUri
{
    /// <summary>
    /// Decode a base64 <c>data:</c> URI (e.g. <c>data:image/jpeg;base64,…</c>) to its bytes. Returns
    /// <c>false</c> for a normal URL, a non-base64 data URI, or malformed base64 — so callers fall back to
    /// treating the value as a downloadable URL.
    /// </summary>
    public static bool TryDecodeBase64(string? uri, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        var comma = uri.IndexOf(',');
        if (comma < 0) return false;
        // The metadata segment (between "data:" and the comma) must declare base64; a plain-text data URI
        // isn't image bytes we can write.
        if (!uri[..comma].Contains("base64", StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            bytes = Convert.FromBase64String(uri[(comma + 1)..]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
