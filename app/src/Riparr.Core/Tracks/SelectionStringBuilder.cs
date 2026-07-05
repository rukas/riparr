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
