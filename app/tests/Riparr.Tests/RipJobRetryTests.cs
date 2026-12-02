using Riparr.Core.Models;
using Riparr.Infrastructure.Jobs;

namespace Riparr.Tests;

// RipJobFactory.CreateRetry: the Rips page's "Retry failed" rebuilds a fresh job from a finished
// one, keeping only the failed titles and all the routing/grouping metadata.
public class RipJobRetryTests
{
    private static RipJob FinishedJob()
    {
        var job = new RipJob
        {
            DriveIndex = 2,
            DiscName = "TEST_DISC",
            OutputDirectory = @"C:\media\Movie (2001)",
            ReleaseId = Guid.NewGuid(),
            ReleaseKey = "Movie (2001)",
            ReleaseTitle = "Movie - Special Edition",
            DiscNumber = 2,
            DiscCount = 3,
            Identified = true,
            IdentifyMode = false,
            CoverUrl = "https://example.test/front.jpg",
            Titles =
            [
                new RipJobTitle { TitleIndex = 0, OutputFileName = "Movie (2001)", SelectionRule = "rule-a", TrackSummary = "Audio: eng" },
                new RipJobTitle { TitleIndex = 3, OutputFileName = "Extras/Deleted Scenes", SelectionRule = "rule-b", Duration = "0:12:34", DisplaySize = "1.2 GB" },
            ],
        };
        job.Status = RipJobStatus.Failed;
        job.Titles[0].Status = RipJobStatus.Completed;
        job.Titles[1].Status = RipJobStatus.Failed;
        job.Titles[1].Error = "boom";
        job.Cancellation.Cancel();
        return job;
    }

    [Fact]
    public void KeepsOnlyFailedTitlesWithFreshState()
    {
        var source = FinishedJob();
        var retry = RipJobFactory.CreateRetry(source);

        Assert.NotNull(retry);
        Assert.NotEqual(source.Id, retry!.Id);
        Assert.NotEqual(source.StagingDirectory, retry.StagingDirectory);
        Assert.False(retry.Cancellation.IsCancellationRequested);
        Assert.Equal(RipJobStatus.Queued, retry.Status);

        var title = Assert.Single(retry.Titles);
        Assert.Equal(3, title.TitleIndex);
        Assert.Equal("Extras/Deleted Scenes", title.OutputFileName);
        Assert.Equal("rule-b", title.SelectionRule);
        Assert.Equal("0:12:34", title.Duration);
        Assert.Equal("1.2 GB", title.DisplaySize);
        Assert.Equal(RipJobStatus.Queued, title.Status);
        Assert.Null(title.Error);
    }

    [Fact]
    public void CarriesRoutingAndGroupingMetadata()
    {
        var source = FinishedJob();
        var retry = RipJobFactory.CreateRetry(source)!;

        Assert.Equal(source.DriveIndex, retry.DriveIndex);
        Assert.Equal(source.DiscName, retry.DiscName);
        Assert.Equal(source.OutputDirectory, retry.OutputDirectory);
        Assert.Equal(source.ReleaseId, retry.ReleaseId);
        Assert.Equal(source.ReleaseKey, retry.ReleaseKey);
        Assert.Equal(source.ReleaseTitle, retry.ReleaseTitle);
        Assert.Equal(source.DiscNumber, retry.DiscNumber);
        Assert.Equal(source.DiscCount, retry.DiscCount);
        Assert.Equal(source.Identified, retry.Identified);
        Assert.Equal(source.IdentifyMode, retry.IdentifyMode);
        Assert.Equal(source.CoverUrl, retry.CoverUrl);
    }

    [Fact]
    public void ReturnsNullWhenNothingFailed()
    {
        var source = FinishedJob();
        source.Titles[1].Status = RipJobStatus.Completed;

        Assert.Null(RipJobFactory.CreateRetry(source));
    }
}
