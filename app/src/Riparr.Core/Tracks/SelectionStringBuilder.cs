using Riparr.Core.Models;

namespace Riparr.Core.Tracks;

/// <summary>
/// Compiles a per-title language choice into a MakeMKV <c>app_DefaultSelectionString</c>. Selection is
/// by track type + language because that's what <c>makemkvcon</c> honours: its selection grammar matches
/// tracks by attribute (<c>audio</c>, <c>subtitle</c>, ISO language code, <c>nolang</c>), not by index.
/// (Per-track selection — picking one specific track among several of the same type+language, or toggling
/// a derived core/forced stream — is a MakeMKV-GUI-only capability the CLI doesn't expose; verified
/// against real MakeMKV.) Video and attachments are always kept.
/// </summary>
public static class SelectionStringBuilder
{
    /// <summary>
    /// Build the selection string for the chosen audio + subtitle languages, or <c>null</c> when the
    /// title has no parsed tracks (rip then uses MakeMKV's own defaults, exactly as before this feature).
    /// </summary>
    public static string? Build(
        IReadOnlyList<LocalTrack> tracks,
        IReadOnlyCollection<string> audioLanguages,
        IReadOnlyCollection<string> subtitleLanguages)
    {
        if (tracks.Count == 0) return null;

        var parts = new List<string> { "-sel:all", "+sel:video", "+sel:attachment" };
        if (audioLanguages.Count > 0) parts.Add($"+sel:(audio&({LanguageExpr(audioLanguages)}))");
        if (subtitleLanguages.Count > 0) parts.Add($"+sel:(subtitle&({LanguageExpr(subtitleLanguages)}))");
        return string.Join(",", parts);
    }

    /// <summary>
    /// One rule for a one-pass rip of several titles, or null (with <paramref name="merged"/> false) when no
    /// single rule keeps the same tracks on every title. Each title's own rule lists only the languages it
    /// has, so the strings differ even under the same settings (a gallery has no subtitle clause); the union
    /// of their languages is equivalent exactly when, for every title, the union narrowed to the languages
    /// that title has equals what its own rule kept.
    /// </summary>
    public static string? Merge(IEnumerable<(string? Rule, IReadOnlyList<LocalTrack> Tracks)> titles, out bool merged)
    {
        var list = titles.ToList();
        merged = true;
        if (list.All(t => t.Rule is null)) return null; // every title on MakeMKV's defaults

        var parsed = list.Select(t => (t.Tracks, Rule: Parse(t.Rule))).ToList();
        if (parsed.Any(t => t.Rule is null && t.Tracks.Count > 0)) { merged = false; return null; }

        var audio = parsed.Where(t => t.Rule is not null).SelectMany(t => t.Rule!.Value.Audio).ToHashSet();
        var subs = parsed.Where(t => t.Rule is not null).SelectMany(t => t.Rule!.Value.Subtitles).ToHashSet();
        foreach (var (tracks, rule) in parsed.Where(t => t.Rule is not null))
        {
            var presentAudio = TrackSelector.DistinctLanguages(tracks, TrackType.Audio).ToHashSet();
            var presentSubs = TrackSelector.DistinctLanguages(tracks, TrackType.Subtitles).ToHashSet();
            if (!audio.Intersect(presentAudio).ToHashSet().SetEquals(rule!.Value.Audio)
                || !subs.Intersect(presentSubs).ToHashSet().SetEquals(rule.Value.Subtitles))
            {
                merged = false;
                return null;
            }
        }
        return Build([new LocalTrack()], audio.Order().ToList(), subs.Order().ToList());
    }

    // Languages a Build() rule keeps per type ("nolang" back to the untagged sentinel); null for no rule.
    private static (HashSet<string> Audio, HashSet<string> Subtitles)? Parse(string? rule)
    {
        if (string.IsNullOrEmpty(rule)) return null;
        HashSet<string> Languages(string type)
        {
            var m = System.Text.RegularExpressions.Regex.Match(rule, $@"\+sel:\({type}&\(([^)]*)\)\)");
            return m.Success
                ? m.Groups[1].Value.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l == "nolang" ? TrackSelector.UnknownLanguage : l).ToHashSet()
                : [];
        }
        return (Languages("audio"), Languages("subtitle"));
    }

    /// <summary>Human-readable "what's kept" line for job/rips views, e.g.
    /// <c>Audio: eng, jpn — Subtitles: eng</c>.</summary>
    public static string Summarize(
        IReadOnlyCollection<string> audioLanguages, IReadOnlyCollection<string> subtitleLanguages) =>
        $"Audio: {LanguageList(audioLanguages)} — Subtitles: {LanguageList(subtitleLanguages)}";

    // "eng|fra|nolang" — the untagged sentinel maps to MakeMKV's nolang token; other codes pass through.
    private static string LanguageExpr(IEnumerable<string> languages) =>
        string.Join("|", languages.Select(l => l == TrackSelector.UnknownLanguage ? "nolang" : l));

    private static string LanguageList(IReadOnlyCollection<string> languages) =>
        languages.Count == 0 ? "none" : string.Join(", ", languages.OrderBy(l => l));
}
