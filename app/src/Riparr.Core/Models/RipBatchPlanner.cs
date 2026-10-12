namespace Riparr.Core.Models;

public enum RipMode
{
    /// <summary>One makemkvcon run per selected title (MakeMKV rescans the disc for each).</summary>
    PerTitle,

    /// <summary>One <c>makemkvcon mkv … all</c> run; titles that weren't selected are deleted afterwards.</summary>
    OnePass,
}

/// <param name="PerTitleSeconds">Estimated time ripping title by title.</param>
/// <param name="OnePassSeconds">Estimated time ripping every title in one run.</param>
/// <param name="SelectionRule">For one pass: the single track rule that keeps what every title's own rule did.</param>
public sealed record RipPlan(RipMode Mode, double PerTitleSeconds, double OnePassSeconds, string Reason, string? SelectionRule = null);

/// <summary>
/// Chooses how to rip a disc's selected titles. <c>makemkvcon mkv</c> takes one title number or
/// <c>all</c>, never a list, and every run rescans the whole disc first — measured at ~50 s on a Blu-ray
/// and ~90 s on a DVD, paid again for every title even a 30-second trailer. Ripping <c>all</c> pays that
/// once but also reads the titles nobody wanted, so it only wins when the unselected titles are small
/// next to the scans saved (typically DVDs, where most titles are wanted).
/// </summary>
public static class RipBatchPlanner
{
    /// <summary>Read speeds measured on USB drives (MB/s): conservative, so one-pass is chosen only when it clearly wins.</summary>
    public const double DvdMegabytesPerSecond = 4.5;
    public const double BluRayMegabytesPerSecond = 12;

    /// <summary>Disc scan time when the scan wasn't timed.</summary>
    public const double DvdScanSeconds = 90;
    public const double BluRayScanSeconds = 60;

    /// <summary>One-pass must beat per-title by this factor (the estimates are rough).</summary>
    private const double Margin = 0.85;

    public static RipPlan Plan(
        IReadOnlyList<LocalTitle> discTitles,
        IReadOnlyCollection<int> selected,
        IReadOnlyDictionary<int, string?> selectionRules,
        double? scanSeconds,
        long? freeBytes)
    {
        var bluRay = discTitles.Any(t => t.SourceFile.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase)
                                         || t.SourceFile.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase));
        var scan = scanSeconds is > 0 ? scanSeconds.Value : bluRay ? BluRayScanSeconds : DvdScanSeconds;
        var bytesPerSecond = (bluRay ? BluRayMegabytesPerSecond : DvdMegabytesPerSecond) * 1024 * 1024;

        var selectedBytes = discTitles.Where(t => selected.Contains(t.Index)).Sum(t => t.Size);
        var allBytes = discTitles.Sum(t => t.Size);
        var perTitle = selected.Count * scan + selectedBytes / bytesPerSecond;
        var onePass = scan + allBytes / bytesPerSecond;

        RipPlan PerTitle(string reason) => new(RipMode.PerTitle, perTitle, onePass, reason);

        if (selected.Count < 2) return PerTitle("Only one title to rip.");
        var rule = Tracks.SelectionStringBuilder.Merge(
            discTitles.Where(t => selected.Contains(t.Index))
                .Select(t => (selectionRules.GetValueOrDefault(t.Index), (IReadOnlyList<LocalTrack>)t.Tracks)),
            out var merged);
        if (!merged)
            return PerTitle("Titles keep different track languages, which MakeMKV can only set once per run.");
        if (freeBytes is long free && allBytes > free)
            return PerTitle("Not enough free space to rip every title at once.");
        if (onePass >= perTitle * Margin)
            return PerTitle($"Ripping the unselected titles too would take longer than {selected.Count - 1} extra disc scans save.");

        return new RipPlan(RipMode.OnePass, perTitle, onePass,
            $"One pass saves {selected.Count - 1} disc scans (~{(perTitle - onePass) / 60:0} min).", rule);
    }
}
