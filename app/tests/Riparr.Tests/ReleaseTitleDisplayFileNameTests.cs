using Riparr.Core.Releases;

namespace Riparr.Tests;

// The read-only release views show a title's file: the one on disk once there is one.
public class ReleaseTitleDisplayFileNameTests
{
    [Fact]
    public void A_ripped_title_shows_the_file_on_disk_not_the_name_it_was_ripped_under()
    {
        var title = new ReleaseTitle
        {
            Index = 0,
            OutputFileName = "Title_00",
            OutputPath = @"D:\Movies\Friends with Benefits (2011)\Friends with Benefits (2011).mkv",
        };

        Assert.Equal("Friends with Benefits (2011).mkv", title.DisplayFileName);
    }

    [Fact]
    public void A_path_written_on_another_platform_still_gives_its_file_name()
    {
        Assert.Equal("Show - S01E01 - Pilot.mkv",
            new ReleaseTitle { OutputPath = "/media/TV/Show/Season 01/Show - S01E01 - Pilot.mkv" }.DisplayFileName);
    }

    [Theory]
    [InlineData("Movie (1999)", null, "Movie (1999).mkv")]
    [InlineData(null, "Deleted Scenes", "Deleted Scenes.mkv")]
    [InlineData(null, null, "Title 03.mkv")]
    public void A_title_not_ripped_yet_shows_its_planned_name(string? outputFileName, string? discDbName, string expected)
    {
        var title = new ReleaseTitle { Index = 3, OutputFileName = outputFileName, DiscDbName = discDbName };

        Assert.Equal(expected, title.DisplayFileName);
    }
}
