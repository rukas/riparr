namespace Riparr.Core.Contribution;

/// <summary>A country a disc was sold in, and what TheDiscDB's catalogue writes for it: the locale (null where
/// the country has more than one main language, e.g. Belgium, Switzerland, so no single one can be assumed) and
/// the region code (the country's DVD region number, which the catalogue uses for Blu-ray releases too).</summary>
public sealed record ReleaseMarket(string Country, string Name, string? Locale, string RegionCode);

/// <summary>
/// Works out a release's market from evidence that names a country: a DVD's parental-rating countries, or the
/// GS1 prefix of its UPC (the country the barcode was registered in; studios register per country, so on a disc
/// box it almost always matches where it was sold). Only countries this table lists are recognised; anything
/// else gives nothing rather than a guess.
/// </summary>
public static class ReleaseMarkets
{
    private static readonly Dictionary<string, ReleaseMarket> ByCountry = new ReleaseMarket[]
    {
        new("US", "the US", "en-us", "1"),
        new("CA", "Canada", "en-ca", "1"),
        new("GB", "the UK", "en-gb", "2"),
        new("IE", "Ireland", "en-ie", "2"),
        new("DE", "Germany", "de-de", "2"),
        new("AT", "Austria", "de-at", "2"),
        new("FR", "France", "fr-fr", "2"),
        new("ES", "Spain", "es-es", "2"),
        new("IT", "Italy", "it-it", "2"),
        new("NL", "the Netherlands", "nl-nl", "2"),
        new("BE", "Belgium", null, "2"),
        new("CH", "Switzerland", null, "2"),
        new("SE", "Sweden", "sv-se", "2"),
        new("DK", "Denmark", "da-dk", "2"),
        new("NO", "Norway", "nb-no", "2"),
        new("FI", "Finland", "fi-fi", "2"),
        new("PL", "Poland", "pl-pl", "2"),
        new("JP", "Japan", "ja-jp", "2"),
        new("KR", "South Korea", "ko-kr", "3"),
        new("HK", "Hong Kong", "zh-hk", "3"),
        new("AU", "Australia", "en-au", "4"),
        new("NZ", "New Zealand", "en-nz", "4"),
        new("MX", "Mexico", "es-mx", "4"),
        new("BR", "Brazil", "pt-br", "4"),
    }.ToDictionary(m => m.Country, StringComparer.OrdinalIgnoreCase);

    // GS1 company-prefix ranges (first three digits of the 13-digit form) → country. US and Canada share
    // 000-139; on a disc box that's overwhelmingly a US release, and Canada's region is the same.
    private static readonly (int From, int To, string Country)[] Gs1 =
    [
        (0, 19, "US"), (30, 39, "US"), (60, 139, "US"),
        (300, 379, "FR"), (400, 440, "DE"), (450, 459, "JP"), (490, 499, "JP"), (489, 489, "HK"),
        (500, 509, "GB"), (539, 539, "IE"), (540, 549, "BE"), (570, 579, "DK"), (590, 590, "PL"),
        (640, 649, "FI"), (700, 709, "NO"), (730, 739, "SE"), (750, 750, "MX"), (760, 769, "CH"),
        (789, 790, "BR"), (800, 839, "IT"), (840, 849, "ES"), (870, 879, "NL"), (880, 880, "KR"),
        (900, 919, "AT"), (930, 939, "AU"), (940, 949, "NZ"),
    ];

    /// <summary>The market for an ISO 3166 country code (<c>US</c>, <c>GB</c>; <c>UK</c> is accepted for GB).</summary>
    public static ReleaseMarket? ForCountry(string? country) =>
        country is null ? null
        : ByCountry.GetValueOrDefault(country.Trim().Equals("UK", StringComparison.OrdinalIgnoreCase) ? "GB" : country.Trim());

    /// <summary>The market a UPC/EAN's GS1 prefix names, or null when the code is malformed, fails its check
    /// digit (a typo would name the wrong country), or uses a prefix this table doesn't know.</summary>
    public static ReleaseMarket? ForUpc(string? upc)
    {
        if (string.IsNullOrWhiteSpace(upc)) return null;
        var digits = upc.Trim();
        if (Identify.Upc.IsValid(digits) is not true) return null;
        var prefix = int.Parse(digits.PadLeft(13, '0')[..3]);
        foreach (var (from, to, country) in Gs1)
            if (prefix >= from && prefix <= to) return ForCountry(country);
        return null;
    }
}
