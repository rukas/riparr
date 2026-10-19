using System.Globalization;

namespace Riparr.Core.Library;

/// <summary>
/// Puts disc formats and Plex resolutions on one scale, so "a 4K disc vs the 1080p copy in Plex" can be
/// compared. Plex knows a file's resolution, not the disc it came from, so the scale is resolution:
/// SD (DVD), HD (Blu-ray, 720p/1080p), 4K (UHD Blu-ray). 0 means unknown.
/// </summary>
public static class MediaFormats
{
    public const int Unknown = 0;
    public const int Sd = 1;
    public const int Hd = 2;
    public const int Uhd = 3;

    /// <summary>The rank of a disc format as Riparr and TheDiscDB write it ("4K UHD", "4K", "Blu-ray", "DVD").</summary>
    public static int RankOfDisc(string? format)
    {
        if (string.IsNullOrWhiteSpace(format)) return Unknown;
        var f = format.Trim().ToLowerInvariant();
        if (f.Contains("4k") || f.Contains("uhd") || f.Contains("2160")) return Uhd;
        if (f.Contains("blu") || f.Contains("bd")) return Hd;
        if (f.Contains("dvd")) return Sd;
        return Unknown;
    }

    /// <summary>The rank of a Plex <c>videoResolution</c> ("4k", "1080", "720", "576", "480", "sd").</summary>
    public static int RankOfResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return Unknown;
        var r = resolution.Trim().ToLowerInvariant();
        if (r is "4k" or "uhd") return Uhd;
        if (r == "sd") return Sd;
        if (r.EndsWith('p')) r = r[..^1];
        if (!int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var lines)) return Unknown;
        return lines >= 1500 ? Uhd : lines >= 700 ? Hd : lines > 0 ? Sd : Unknown;
    }

    /// <summary>How a Plex resolution reads on screen: "4K", "1080p", "720p", "SD".</summary>
    public static string ResolutionLabel(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return "Unknown";
        var r = resolution.Trim().ToLowerInvariant();
        return RankOfResolution(r) switch
        {
            Uhd => "4K",
            Hd => r.TrimEnd('p') + "p",
            Sd => "SD",
            _ => resolution.Trim(),
        };
    }

    /// <summary>A rank as a short label: "4K", "HD", "SD".</summary>
    public static string RankLabel(int rank) => rank switch
    {
        Uhd => "4K",
        Hd => "HD",
        Sd => "SD",
        _ => "Unknown",
    };

    /// <summary>Distinct Plex resolution labels, best first.</summary>
    public static IReadOnlyList<string> ResolutionLabels(IEnumerable<PlexVersion> versions) =>
        versions
            .Select(v => v.Resolution)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .OrderByDescending(RankOfResolution)
            .ThenByDescending(r => int.TryParse(r.TrimEnd('p'), out var n) ? n : 0)
            .Select(ResolutionLabel)
            .Distinct()
            .ToList();
}
