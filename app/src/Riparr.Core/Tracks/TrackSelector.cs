using Riparr.Core.Configuration;
using Riparr.Core.Models;

namespace Riparr.Core.Tracks;

/// <summary>The audio + subtitle languages a rip keeps. "und" stands for tracks with no language tag.</summary>
public sealed record TrackLanguageSelection(HashSet<string> AudioLanguages, HashSet<string> SubtitleLanguages);

/// <summary>
/// Applies the <see cref="TrackSelectionOptions"/> defaults to a title's tracks, choosing which audio
/// and subtitle <em>languages</em> to keep — the seed for the per-title language checkboxes on the
/// Review screen. Selection is language-level because that's the granularity <c>makemkvcon</c>'s
/// default-selection string can actually express (see <see cref="SelectionStringBuilder"/>).
/// </summary>
public static class TrackSelector
{
    /// <summary>Sentinel language key for tracks with no language tag (maps to MakeMKV's <c>nolang</c>).</summary>
    public const string UnknownLanguage = "und";

    public static TrackLanguageSelection SelectDefault(IReadOnlyList<LocalTrack> tracks, TrackSelectionOptions options)
    {
        var audioPresent = DistinctLanguages(tracks, TrackType.Audio);
        var subsPresent = DistinctLanguages(tracks, TrackType.Subtitles);
        if (options.SelectAllLanguages)
            return new TrackLanguageSelection(audioPresent.ToHashSet(), subsPresent.ToHashSet());

        var preferredAudio = ParseLanguages(options.PreferredAudioLanguages);
        var preferredSubs = ParseLanguages(options.PreferredSubtitleLanguages);

        var audio = new HashSet<string>();
        foreach (var lang in audioPresent)
        {
            var keep = lang == UnknownLanguage
                ? options.KeepUnknownLanguageAudio
                : preferredAudio.Count == 0 || preferredAudio.Contains(lang);
            if (keep) audio.Add(lang);
        }
        // Never default a title to silence: if no preferred audio language is present, keep the first.
        if (audio.Count == 0 && audioPresent.Count > 0) audio.Add(audioPresent[0]);

        var subs = new HashSet<string>();
        if (options.SubtitleMode == SubtitleMode.All)
        {
            subs.UnionWith(subsPresent);
        }
        else if (options.SubtitleMode == SubtitleMode.Preferred)
        {
            foreach (var lang in subsPresent)
                if (lang == UnknownLanguage || preferredSubs.Count == 0 || preferredSubs.Contains(lang))
                    subs.Add(lang);
        }

        return new TrackLanguageSelection(audio, subs);
    }

    /// <summary>Distinct languages present among a title's tracks of the given type, in first-seen order.</summary>
    public static List<string> DistinctLanguages(IReadOnlyList<LocalTrack> tracks, TrackType type) =>
        tracks.Where(t => t.Type == type).Select(LanguageKey).Distinct().ToList();

    /// <summary>The track's language key: its lowercase ISO code, or <see cref="UnknownLanguage"/> when untagged.</summary>
    public static string LanguageKey(LocalTrack track) =>
        string.IsNullOrEmpty(track.LangCode) ? UnknownLanguage : track.LangCode.ToLowerInvariant();

    /// <summary>Parse a "eng, jpn" style list into lowercase ISO codes. Empty input ⇒ empty set (= all).</summary>
    public static HashSet<string> ParseLanguages(string? csv) =>
        (csv ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToHashSet();
}
