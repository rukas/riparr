namespace Riparr.Core.Contribution;

/// <summary>A value offered in a dropdown, with how it reads to the user.</summary>
public sealed record Choice(string Value, string Label);

/// <summary>
/// The usual locale and region-code values for a TheDiscDB release. Both fields are free text upstream (the
/// site's own form is a plain text box that defaults to <c>en-us</c> / <c>1</c>), so these are the conventions
/// the catalogue follows, not a closed set: the dropdowns offer them and "Other…" takes anything else.
/// Locales are lowercase language-country, the way ~95% of the catalogue writes them.
/// </summary>
public static partial class ReleaseRegionChoices
{
    public static IReadOnlyList<Choice> Locales { get; } =
    [
        new("en-us", "United States (en-us)"),
        new("en-ca", "Canada, English (en-ca)"),
        new("fr-ca", "Canada, French (fr-ca)"),
        new("en-gb", "United Kingdom (en-gb)"),
        new("en-ie", "Ireland (en-ie)"),
        new("en-au", "Australia (en-au)"),
        new("en-nz", "New Zealand (en-nz)"),
        new("de-de", "Germany (de-de)"),
        new("de-at", "Austria (de-at)"),
        new("fr-fr", "France (fr-fr)"),
        new("es-es", "Spain (es-es)"),
        new("es-mx", "Mexico (es-mx)"),
        new("it-it", "Italy (it-it)"),
        new("nl-nl", "Netherlands (nl-nl)"),
        new("sv-se", "Sweden (sv-se)"),
        new("da-dk", "Denmark (da-dk)"),
        new("nb-no", "Norway (nb-no)"),
        new("fi-fi", "Finland (fi-fi)"),
        new("pl-pl", "Poland (pl-pl)"),
        new("pt-br", "Brazil (pt-br)"),
        new("ja-jp", "Japan (ja-jp)"),
        new("ko-kr", "South Korea (ko-kr)"),
        new("zh-hk", "Hong Kong (zh-hk)"),
    ];

    /// <summary>DVD regions 1-6 (which the catalogue uses for most releases, Blu-ray included), the Blu-ray
    /// regions A-C, and region free.</summary>
    public static IReadOnlyList<Choice> RegionCodes { get; } =
    [
        new("1", "1 — US, Canada"),
        new("2", "2 — Europe, Japan, Middle East"),
        new("3", "3 — Southeast Asia"),
        new("4", "4 — Latin America, Oceania"),
        new("5", "5 — Russia, Africa, India"),
        new("6", "6 — China"),
        new("A", "A — Blu-ray: Americas, East Asia"),
        new("B", "B — Blu-ray: Europe, Africa, Oceania"),
        new("C", "C — Blu-ray: rest of Asia"),
        new("Region free", "Region free"),
    ];

    public const string RegionFree = "Region free";

    /// <summary>A locale the way the catalogue writes it: trimmed, lowercase, hyphenated (<c>en_US</c> →
    /// <c>en-us</c>), with the common <c>en-uk</c> slip corrected to <c>en-gb</c>. Blank → null.</summary>
    public static string? NormalizeLocale(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var locale = value.Trim().Replace('_', '-').ToLowerInvariant();
        return locale == "en-uk" ? "en-gb" : locale;
    }

    /// <summary>Whether a (normalized) locale names a language and the country the edition was sold in:
    /// <c>en-us</c>, <c>pt-br</c>. A bare language (<c>de</c>) doesn't say which market, so it doesn't pass.</summary>
    public static bool IsValidLocale(string? locale) =>
        locale is not null && LocaleShape().IsMatch(locale);

    /// <summary>A region code in one spelling: any "region free" / <c>0</c> / <c>ALL</c> → <c>Region free</c>;
    /// Blu-ray letters and DVD numbers sorted and comma-separated (<c>ABC</c>, <c>A + B</c> → <c>A,B,C</c>,
    /// <c>A,B</c>); a Blu-ray + DVD set as <c>A,B,C; 1</c>. Anything else is returned trimmed (and fails
    /// <see cref="IsValidRegionCode"/>). Blank → null.</summary>
    public static string? NormalizeRegionCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var code = value.Trim();
        var squashed = code.Replace(" ", "").ToLowerInvariant();
        if (squashed is "regionfree" or "free" or "0" or "all" or "none") return RegionFree;

        var parts = code.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 2) return code;
        var normalized = parts.Select(NormalizeRegionSet).ToList();
        return normalized.All(p => p is not null) ? string.Join("; ", normalized) : code;
    }

    // "A + b" → "A,B"; "2,1" → "1,2"; mixed letters and numbers → null.
    private static string? NormalizeRegionSet(string set)
    {
        var tokens = set.ToUpperInvariant().Where(char.IsLetterOrDigit).Distinct().Order().ToList();
        if (tokens.Count == 0) return null;
        if (tokens.All(c => c is 'A' or 'B' or 'C') || tokens.All(c => c is >= '1' and <= '6'))
            return string.Join(",", tokens);
        return null;
    }

    /// <summary>Whether a (normalized) region code is one TheDiscDB would recognise: <c>Region free</c>, Blu-ray
    /// letters (<c>B</c>, <c>A,B,C</c>), DVD numbers (<c>2</c>, <c>2,4</c>), or a Blu-ray + DVD set
    /// (<c>A,B,C; 1</c>).</summary>
    public static bool IsValidRegionCode(string? code) =>
        code is not null && (code == RegionFree || RegionShape().IsMatch(code));

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z]{2,3}-[a-z]{2}$")]
    private static partial System.Text.RegularExpressions.Regex LocaleShape();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(([ABC](,[ABC])*)|([1-6](,[1-6])*)|([ABC](,[ABC])*; [1-6](,[1-6])*))$")]
    private static partial System.Text.RegularExpressions.Regex RegionShape();

    /// <summary>The listed choice a value means (case-insensitive: <c>en-US</c> is <c>en-us</c>), or null.</summary>
    public static Choice? Find(IReadOnlyList<Choice> choices, string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : choices.FirstOrDefault(c => c.Value.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
}
