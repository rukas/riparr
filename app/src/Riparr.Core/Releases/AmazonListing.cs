using System.Globalization;
using System.Text.RegularExpressions;

namespace Riparr.Core.Releases;

/// <summary>
/// Reading what an Amazon product listing says about a release: its ASIN (typed bare, or pasted as a product
/// link), its release date as the page writes it, and whether an image address is one of Amazon's own image
/// servers. Used by the Contributions page's ASIN box and by the browser extension's "send to Riparr" endpoint.
/// </summary>
public static partial class AmazonListing
{
    // Product links: /dp/ASIN, /gp/product/ASIN, /gp/aw/d/ASIN (mobile), /exec/obidos/ASIN/ASIN, /o/ASIN, /product/ASIN.
    [GeneratedRegex(@"/(?:dp|gp/product|gp/aw/d|exec/obidos/ASIN|o/ASIN|product)/([A-Za-z0-9]{10})(?:[/?#]|$)")]
    private static partial Regex ProductPath();

    [GeneratedRegex(@"^[A-Za-z0-9]{10}$")]
    private static partial Regex BareAsin();

    /// <summary>The ASIN in <paramref name="input"/>: a bare 10-character ASIN, or an Amazon product link.
    /// Upper-cased. False for anything else, including a link to a search or another site.</summary>
    public static bool TryParseAsin(string? input, out string asin)
    {
        asin = "";
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        if (BareAsin().IsMatch(text))
        {
            asin = text.ToUpperInvariant();
            return true;
        }

        // A link without a scheme ("amazon.com/dp/…") is still a link.
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            if (!Uri.TryCreate("https://" + text, UriKind.Absolute, out uri)) return false;
        if (!IsAmazonHost(uri.Host)) return false;

        var match = ProductPath().Match(uri.AbsolutePath);
        if (!match.Success) return false;
        asin = match.Groups[1].Value.ToUpperInvariant();
        return true;
    }

    /// <summary>What the ASIN box stores for what was typed or pasted: the ASIN from a product link, a bare
    /// ASIN upper-cased, other text trimmed as it is, and null for blank.</summary>
    public static string? NormalizeAsinInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return TryParseAsin(input, out var asin) ? asin : input.Trim();
    }

    /// <summary>Any Amazon store site: amazon.com, www.amazon.co.uk, smile.amazon.de and so on. (a.co short links
    /// don't carry the ASIN, so they don't count.)</summary>
    private static bool IsAmazonHost(string host)
    {
        var labels = host.ToLowerInvariant().Split('.');
        // amazon.<tld> or amazon.<sld>.<tld>, with any subdomain in front.
        for (var i = 0; i < labels.Length - 1; i++)
            if (labels[i] == "amazon" && labels.Length - i is 2 or 3) return true;
        return false;
    }

    // The languages Amazon's own sites write dates in. Parsing tries each in turn.
    private static readonly CultureInfo[] DateCultures =
        new[] { "en-US", "en-GB", "de-DE", "fr-FR", "es-ES", "it-IT", "nl-NL", "pt-BR", "ja-JP" }
            .Select(CultureInfo.GetCultureInfo).ToArray();

    [GeneratedRegex(@"[‎‏‪-‮ ]")]
    private static partial Regex InvisibleMarks();

    [GeneratedRegex(@"\b([A-Za-z]{3,4})\.")]
    private static partial Regex AbbreviationDot();

    /// <summary>A release date as an Amazon page writes it ("June 14, 2016", "14 Jun. 2016", "14. Juni 2016",
    /// "2016/6/14"), read into a date. False when it isn't one.</summary>
    public static bool TryParseReleaseDate(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var cleaned = InvisibleMarks().Replace(text, " ").Trim().TrimEnd('.');
        if (DateOnly.TryParseExact(cleaned, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;

        // "Jun." and "Sept." → "Jun" and "Sep": the British site abbreviates with a dot .NET doesn't expect.
        var undotted = AbbreviationDot().Replace(cleaned, m =>
            m.Groups[1].Value.Equals("Sept", StringComparison.OrdinalIgnoreCase) ? m.Groups[1].Value[..3] : m.Groups[1].Value);

        foreach (var candidate in new[] { cleaned, undotted }.Distinct())
            foreach (var culture in DateCultures)
                if (DateTime.TryParse(candidate, culture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
                {
                    date = DateOnly.FromDateTime(parsed);
                    return true;
                }
        return false;
    }

    /// <summary>Whether <paramref name="url"/> is an https image on Amazon's image servers - the only addresses
    /// Riparr downloads a cover from when the extension sends one, so the endpoint can't be pointed elsewhere.</summary>
    public static bool IsAmazonImageUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort)
            return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "m.media-amazon.com"
               || host.EndsWith(".media-amazon.com", StringComparison.Ordinal)
               || host == "images-na.ssl-images-amazon.com"
               || host.EndsWith(".ssl-images-amazon.com", StringComparison.Ordinal)
               || host.EndsWith(".images-amazon.com", StringComparison.Ordinal);
    }
}
