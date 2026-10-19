using System.Globalization;

namespace Riparr.Core.Releases;

/// <summary>Which side of the box a cover photo shows.</summary>
public enum CoverSide
{
    Front,
    Back,
}

/// <summary>
/// The address of a cover photo Riparr stores itself: <c>covers/{releaseId}/front.jpg?v={stamp}</c>, relative so
/// it works behind whatever host or proxy the page was opened on. The stamp changes on every new photo so
/// browsers don't keep showing the old one. Remote covers (TheDiscDB, Amazon) stay plain http(s) URLs.
/// </summary>
public static class CoverUrls
{
    public const string Prefix = "covers/";

    public static string FileName(CoverSide side) => side == CoverSide.Front ? "front.jpg" : "back.jpg";

    public static string Local(Guid releaseId, CoverSide side, DateTimeOffset stamp) =>
        $"{Prefix}{releaseId}/{FileName(side)}?v={stamp.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Whether the value points at a cover Riparr stores, and which.</summary>
    public static bool TryParseLocal(string? url, out Guid releaseId, out CoverSide side)
    {
        releaseId = Guid.Empty;
        side = CoverSide.Front;
        if (string.IsNullOrEmpty(url)) return false;
        var path = url.TrimStart('/');
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        var parts = path[Prefix.Length..].Split('/');
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out releaseId)) return false;
        if (parts[1].Equals("front.jpg", StringComparison.OrdinalIgnoreCase)) side = CoverSide.Front;
        else if (parts[1].Equals("back.jpg", StringComparison.OrdinalIgnoreCase)) side = CoverSide.Back;
        else return false;
        return true;
    }

    public static bool IsLocal(string? url) => TryParseLocal(url, out _, out _);

    /// <summary>A cover as the status API sends it: an inline <c>data:</c> image (megabytes of base64, from
    /// before covers were stored as files) is left out; everything else is passed as is.</summary>
    public static string? ForApi(string? url) =>
        url is not null && url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? null : url;
}
