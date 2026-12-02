using Riparr.Core.Models;
using Riparr.Core.Tracks;

namespace Riparr.Tests;

// SelectionStringBuilder: chosen languages → MakeMKV selection string (type + language granularity).
public class SelectionStringBuilderTests
{
    private static LocalTrack Video() => new() { Index = 0, Type = TrackType.Video };
    private static LocalTrack Audio(int i, string lang) => new() { Index = i, Type = TrackType.Audio, LangCode = lang };

    private static readonly List<LocalTrack> Tracks = [Video(), Audio(1, "eng"), Audio(2, "fra")];

    [Fact]
    public void No_tracks_returns_null()
    {
        Assert.Null(SelectionStringBuilder.Build([], ["eng"], ["eng"]));
    }

    [Fact]
    public void Always_keeps_video_and_attachments()
    {
        var rule = SelectionStringBuilder.Build(Tracks, ["eng"], []);
        Assert.StartsWith("-sel:all,+sel:video,+sel:attachment", rule);
    }

    [Fact]
    public void Selects_audio_by_language()
    {
        var rule = SelectionStringBuilder.Build(Tracks, ["eng"], []);
        Assert.Contains("+sel:(audio&(eng))", rule);
        Assert.DoesNotContain("subtitle", rule);
    }

    [Fact]
    public void Multiple_languages_joined_with_or()
    {
        var rule = SelectionStringBuilder.Build(Tracks, ["eng", "jpn"], []);
        // Order within the OR isn't guaranteed (HashSet) - assert both codes appear in an audio clause.
        Assert.Matches(@"\+sel:\(audio&\((eng\|jpn|jpn\|eng)\)\)", rule);
    }

    [Fact]
    public void Unknown_language_maps_to_nolang_token()
    {
        var rule = SelectionStringBuilder.Build(Tracks, [TrackSelector.UnknownLanguage], []);
        Assert.Contains("+sel:(audio&(nolang))", rule);
        Assert.DoesNotContain("und", rule);
    }

    [Fact]
    public void Selects_subtitles_by_language()
    {
        var rule = SelectionStringBuilder.Build(Tracks, ["eng"], ["eng"]);
        Assert.Contains("+sel:(subtitle&(eng))", rule);
    }

    [Fact]
    public void No_languages_yields_video_only()
    {
        var rule = SelectionStringBuilder.Build(Tracks, [], []);
        Assert.Equal("-sel:all,+sel:video,+sel:attachment", rule);
    }

    [Fact]
    public void Summarize_lists_languages()
    {
        var summary = SelectionStringBuilder.Summarize(["eng", "jpn"], ["eng"]);
        Assert.Equal("Audio: eng, jpn · Subtitles: eng", summary);
    }

    [Fact]
    public void Summarize_reports_none_when_empty()
    {
        var summary = SelectionStringBuilder.Summarize([], []);
        Assert.Equal("Audio: none · Subtitles: none", summary);
    }
}
