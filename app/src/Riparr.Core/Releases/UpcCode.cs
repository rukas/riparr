namespace Riparr.Core.Releases;

/// <summary>
/// Barcode comparisons. A 12-digit UPC-A and the same number written as a 13-digit EAN (a leading 0)
/// are one product; catalogues and boxes use either. Nothing looser: a near-miss is usually a different
/// release, so a typo is only ever pointed out, never matched.
/// </summary>
public static class UpcCode
{
    /// <summary>Digits only, leading zeros dropped; null when there are none.</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var digits = new string(code.Where(char.IsDigit).ToArray()).TrimStart('0');
        return digits.Length == 0 ? null : digits;
    }

    public static bool Same(string? a, string? b) =>
        Normalize(a) is { } x && Normalize(b) is { } y && x == y;

    /// <summary>The forms a catalogue may store this code under: as typed, 12-digit UPC-A and 13-digit EAN.</summary>
    public static IReadOnlyList<string> Variants(string code)
    {
        var trimmed = code.Trim();
        if (Normalize(trimmed) is not { } core) return [trimmed];
        return new[] { trimmed, core.PadLeft(12, '0'), core.PadLeft(13, '0') }.Distinct().ToList();
    }
}
