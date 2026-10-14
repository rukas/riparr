using System.Globalization;
using System.Text.RegularExpressions;

namespace Riparr.Core.Naming;

/// <summary>
/// Widescreen / Fullscreen labels for multi-aspect DVDs: a flipper with the movie in 16:9 on one side and
/// 4:3 on the other (TheDiscDB catalogues each side as its own disc, e.g. "Side A Widescreen"), or a
/// disc carrying both versions. The label becomes the main feature's Plex <c>{edition-…}</c> tag so the
/// two versions don't land on the same library filename.
/// </summary>
public static partial class AspectVariant
{
    public const string Widescreen = "Widescreen";
    public const string Fullscreen = "Fullscreen";

    /// <summary>The label for a video aspect ratio as MakeMKV and TheDiscDB report it ("16:9", "4:3",
    /// "2.35:1", "1.78"): Fullscreen up to 1.4, Widescreen from 1.6, else null.</summary>
    public static string? FromRatio(string? ratio)
    {
        if (string.IsNullOrWhiteSpace(ratio)) return null;
        var parts = ratio.Trim().Split(':', '/', 'x');
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)) return null;
        var h = 1.0;
        if (parts.Length == 2 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out h)) return null;
        if (parts.Length > 2 || w <= 0 || h <= 0) return null;
        var value = w / h;
        return value <= 1.4 ? Fullscreen : value >= 1.6 ? Widescreen : null;
    }

    /// <summary>The label a disc or title name spells out ("Side B Fullscreen", "DVD (16:9 Widescreen
    /// Side)", "Elf (Full Screen)"); null when it names neither, or both.</summary>
    public static string? FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var wide = WideWords().IsMatch(name);
        var full = FullWords().IsMatch(name);
        return wide == full ? null : wide ? Widescreen : Fullscreen;
    }

    /// <summary>The edition tag for an aspect variant, keeping a real cut the title also carries
    /// ("Unrated" + Widescreen → "Unrated Widescreen"). A cut that is itself just the aspect
    /// ("Full Screen") gives way to the canonical label.</summary>
    public static string WithCut(string? cut, string aspect) =>
        string.IsNullOrWhiteSpace(cut) || FromName(cut) is not null ? aspect : $"{cut.Trim()} {aspect}";

    [GeneratedRegex(@"\bwide\s*screen\b|\bletterbox(ed)?\b|\banamorphic\b|\b16\s*[:x×]\s*9\b", RegexOptions.IgnoreCase)]
    private static partial Regex WideWords();

    [GeneratedRegex(@"\bfull\s*-?\s*(screen|frame)\b|\bpan\s*(&|and)\s*scan\b|\b4\s*[:x×]\s*3\b", RegexOptions.IgnoreCase)]
    private static partial Regex FullWords();
}
