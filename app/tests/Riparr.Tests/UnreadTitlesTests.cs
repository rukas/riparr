using Riparr.Core.Evidence;
using Riparr.Core.Models;

namespace Riparr.Tests;

public class UnreadTitlesTests
{
    // Smallville Season 3 Disc 1 (2026-10-13): the title table lists a play-all and four episodes, but
    // after uncorrectable read errors MakeMKV returned only titles 2 and 3.
    private static readonly DvdHints Smallville = new(
    [
        new DvdTitleEntry(1, 1, 1, 24, 1, 10353),
        new DvdTitleEntry(2, 1, 2, 7, 1, 2581),
        new DvdTitleEntry(3, 1, 3, 7, 1, 2638),
        new DvdTitleEntry(4, 1, 4, 7, 1, 2497),
        new DvdTitleEntry(5, 1, 5, 6, 1, 2638),
        new DvdTitleEntry(6, 1, 6, 1, 1, 0),
        new DvdTitleEntry(7, 2, 1, 5, 1, null),
    ], []);

    private static DiscInfo Read(params string[] titleIds) => new()
    {
        Titles = [.. titleIds.Select((id, i) => new LocalTitle { Index = i, OriginalTitleId = id })],
        Errors =
        [
            "2003 - Error 'Scsi error - MEDIUM ERROR:L-EC UNCORRECTABLE ERROR' occurred while reading '/VIDEO_TS/VTS_02_1.VOB' at offset '0'",
            "2003 - Error 'Scsi error - MEDIUM ERROR:L-EC UNCORRECTABLE ERROR' occurred while reading '/VIDEO_TS/VTS_03_1.VOB' at offset '0'",
            "3026 - Title #1 declared length is 2:52:25 while its real length is 1:31:25 - assuming fake title",
        ],
    };

    [Fact]
    public void Smallville_reports_the_two_episodes_MakeMKV_dropped_but_not_the_play_all()
    {
        var report = UnreadTitles.Check(Read("02", "03"), Smallville);

        Assert.NotNull(report);
        Assert.Equal([4, 5], report!.Missing.Select(t => t.Title));
        Assert.Equal(2, report.ReadErrors);
        Assert.StartsWith("The disc lists 2 titles that MakeMKV couldn't read (title 4, 41:37; title 5, 43:58). It also reported 2 read errors.",
            report.Message);
    }

    [Fact]
    public void A_fully_read_disc_has_nothing_to_report()
    {
        Assert.Null(UnreadTitles.Check(Read("01", "02", "03", "04", "05"), Smallville));
        // The play-all may be left out on purpose (MakeMKV skips it as a duplicate): still nothing missing.
        Assert.Null(UnreadTitles.Check(Read("02", "03", "04", "05"), Smallville));
    }

    [Fact]
    public void Without_the_title_table_or_title_numbers_there_is_nothing_to_compare()
    {
        Assert.Null(UnreadTitles.Check(Read("02"), null));
        Assert.Null(UnreadTitles.Check(Read(""), Smallville));
    }
}
