using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Tracks;

namespace Riparr.Tests;

// TrackSelector: applying the settings defaults to a title's tracks → kept audio/subtitle languages.
public class TrackSelectorTests
{
    private static LocalTrack Video() => new() { Index = 0, Type = TrackType.Video };
    private static LocalTrack Audio(int index, string lang) =>
        new() { Index = index, Type = TrackType.Audio, LangCode = lang };
    private static LocalTrack Sub(int index, string lang) =>
        new() { Index = index, Type = TrackType.Subtitles, LangCode = lang };

    [Fact]
    public void Keeps_only_preferred_audio_languages()
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "fra"), Audio(3, "deu") };
        var sel = TrackSelector.SelectDefault(tracks, new TrackSelectionOptions { PreferredAudioLanguages = "eng" });

        Assert.Contains("eng", sel.AudioLanguages);
        Assert.DoesNotContain("fra", sel.AudioLanguages);
        Assert.DoesNotContain("deu", sel.AudioLanguages);
    }

    [Fact]
    public void Multiple_preferred_languages_all_kept()
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "jpn"), Audio(3, "fra") };
        var sel = TrackSelector.SelectDefault(tracks, new TrackSelectionOptions { PreferredAudioLanguages = "eng, jpn" });

        Assert.Equal(["eng", "jpn"], sel.AudioLanguages.OrderBy(x => x));
    }

    [Fact]
    public void Empty_preferred_languages_keeps_all()
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "fra") };
        var sel = TrackSelector.SelectDefault(tracks, new TrackSelectionOptions { PreferredAudioLanguages = "" });

        Assert.Contains("eng", sel.AudioLanguages);
        Assert.Contains("fra", sel.AudioLanguages);
    }

    [Fact]
    public void Select_all_languages_overrides_preferences()
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "fra"), Audio(3, ""), Sub(4, "eng"), Sub(5, "deu") };
        var options = new TrackSelectionOptions
        {
            SelectAllLanguages = true,
            PreferredAudioLanguages = "eng",
            KeepUnknownLanguageAudio = false,
            SubtitleMode = SubtitleMode.None,
        };
        var sel = TrackSelector.SelectDefault(tracks, options);

        Assert.Equal(["eng", "fra", TrackSelector.UnknownLanguage], sel.AudioLanguages.OrderBy(x => x));
        Assert.Equal(["deu", "eng"], sel.SubtitleLanguages.OrderBy(x => x));
    }

    [Fact]
    public void Unknown_language_audio_respects_toggle()
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "") };

        Assert.Contains(TrackSelector.UnknownLanguage,
            TrackSelector.SelectDefault(tracks, new TrackSelectionOptions { KeepUnknownLanguageAudio = true }).AudioLanguages);
        Assert.DoesNotContain(TrackSelector.UnknownLanguage,
            TrackSelector.SelectDefault(tracks, new TrackSelectionOptions { KeepUnknownLanguageAudio = false }).AudioLanguages);
    }

    [Fact]
    public void Falls_back_to_first_language_when_none_preferred_present()
    {
        // Only French, preferred is English, and untagged-keep is irrelevant → keep the first present.
        var tracks = new List<LocalTrack> { Video(), Audio(1, "fra") };
        var options = new TrackSelectionOptions { PreferredAudioLanguages = "eng", KeepUnknownLanguageAudio = false };

        Assert.Contains("fra", TrackSelector.SelectDefault(tracks, options).AudioLanguages);
    }

    [Theory]
    [InlineData(SubtitleMode.None, false, false)]
    [InlineData(SubtitleMode.All, true, true)]
    [InlineData(SubtitleMode.Preferred, true, false)]
    public void Subtitle_mode(SubtitleMode mode, bool engKept, bool fraKept)
    {
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Sub(2, "eng"), Sub(3, "fra") };
        var sel = TrackSelector.SelectDefault(tracks,
            new TrackSelectionOptions { SubtitleMode = mode, PreferredSubtitleLanguages = "eng" });

        Assert.Equal(engKept, sel.SubtitleLanguages.Contains("eng"));
        Assert.Equal(fraKept, sel.SubtitleLanguages.Contains("fra"));
    }

    [Fact]
    public void Distinct_languages_dedupes_within_type()
    {
        // Two English audio tracks (e.g. lossless + its core) collapse to one language.
        var tracks = new List<LocalTrack> { Video(), Audio(1, "eng"), Audio(2, "eng"), Audio(3, "fra") };
        Assert.Equal(["eng", "fra"], TrackSelector.DistinctLanguages(tracks, TrackType.Audio));
    }
}
