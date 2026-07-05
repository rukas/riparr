using Riparr.Core.Models;
using Riparr.Core.Parsing;

namespace Riparr.Tests;

// SINFO parsing: MakeMKV robot stream-attribute lines -> LocalTrack list on each title.
public class TrackParsingTests
{
    // A realistic robot-output excerpt: one title with a video, a lossless-with-core audio, a
    // commentary, a foreign dub, and a forced subtitle. Codes per apdefs.h AP_ItemAttributeId;
    // code-22 values are the AP_AVStreamFlag bitmask.
    private const string Sample = """
        CINFO:2,0,"THE_MOVIE"
        TINFO:0,2,0,"Main Feature"
        TINFO:0,9,0,"1:52:00"
        SINFO:0,0,1,6201,"Video"
        SINFO:0,0,6,0,"V_MPEG4/ISO/AVC"
        SINFO:0,0,19,0,"1920x1080"
        SINFO:0,1,1,6202,"Audio"
        SINFO:0,1,3,0,"eng"
        SINFO:0,1,4,0,"English"
        SINFO:0,1,6,0,"A_TRUEHD"
        SINFO:0,1,7,0,"TrueHD"
        SINFO:0,1,14,0,"8"
        SINFO:0,1,22,0,"1024"
        SINFO:0,1,40,0,"7.1"
        SINFO:0,2,1,6202,"Audio"
        SINFO:0,2,3,0,"eng"
        SINFO:0,2,6,0,"A_AC3"
        SINFO:0,2,14,0,"2"
        SINFO:0,2,22,0,"1"
        SINFO:0,3,1,6202,"Audio"
        SINFO:0,3,3,0,"fra"
        SINFO:0,3,14,0,"6"
        SINFO:0,4,1,6203,"Subtitles"
        SINFO:0,4,3,0,"eng"
        SINFO:0,4,22,0,"4096"
        """;

    [Fact]
    public void Parses_all_tracks_of_a_title()
    {
        var info = MakeMkvRobotParser.Parse(Sample);

        var title = Assert.Single(info.Titles);
        Assert.Equal(5, title.Tracks.Count);
    }

    [Fact]
    public void Maps_attribute_codes_to_fields()
    {
        var t = MakeMkvRobotParser.Parse(Sample).Titles[0].Tracks;

        Assert.Equal(TrackType.Video, t[0].Type);
        Assert.Equal("1920x1080", t[0].VideoSize);

        Assert.Equal(TrackType.Audio, t[1].Type);
        Assert.Equal("eng", t[1].LangCode);
        Assert.Equal("English", t[1].LangName);
        Assert.Equal("TrueHD", t[1].CodecLong);
        Assert.Equal(8, t[1].Channels);
        Assert.Equal("7.1", t[1].ChannelLayout);
    }

    [Fact]
    public void Derives_flag_helpers()
    {
        var t = MakeMkvRobotParser.Parse(Sample).Titles[0].Tracks;

        Assert.True(t[1].HasEmbeddedCore);       // flags 1024
        Assert.True(t[2].IsCommentary);          // flags 1
        Assert.False(t[3].IsCommentary);         // fra dub, no flags
        Assert.Equal(TrackType.Subtitles, t[4].Type);
        Assert.True(t[4].IsForcedSubtitle);      // flags 4096
    }

    [Fact]
    public void Title_without_sinfo_lines_has_empty_track_list()
    {
        var info = MakeMkvRobotParser.Parse("""
            TINFO:0,2,0,"Feature"
            TINFO:0,9,0,"1:00:00"
            """);
        Assert.Empty(info.Titles[0].Tracks);
    }
}
