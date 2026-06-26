using Riparr.Core.Models;
using Riparr.Infrastructure.Io;

namespace Riparr.Tests;

// Output path construction / collision handling and the metadata writers.
public class OutputAndMetadataTests
{
    [Fact]
    public void BuildsLibraryMediaDirectory()
    {
        // Library layout: Base/<Media folder> (the media folder is pre-sanitized by MediaNamer).
        var dir = OutputPathBuilder.BuildMediaDirectory(basePath: "/out", mediaFolder: "Blade Runner (1982)");

        var parts = dir.Replace('\\', '/').Split('/');
        Assert.Equal("Blade Runner (1982)", parts[^1]);
        Assert.Equal("out", parts[^2]);
    }

    [Fact]
    public void NonCollidingReturnsPathWhenFree()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Riparr-{Guid.NewGuid():N}.mkv");
        Assert.Equal(path, OutputPathBuilder.NonColliding(path));
    }

    [Fact]
    public void NonCollidingAppendsCounterWhenTaken()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var taken = Path.Combine(dir, "Movie.mkv");
            File.WriteAllText(taken, "x");

            var result = OutputPathBuilder.NonColliding(taken);

            Assert.Equal(Path.Combine(dir, "Movie (2).mkv"), result);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TitleMappingCsvHasHeaderAndQuotedRows()
    {
        var titles = new List<RipJobTitle>
        {
            new() { TitleIndex = 3, OutputFileName = "Willy Wonka (1971)", SourceFile = "00020.mpls" },
        };

        var csv = DiscMetadataWriter.BuildTitleMappingCsv(titles);

        Assert.StartsWith("\"TitleIndex\",\"SourceFile\",\"OutputFileName\"", csv);
        Assert.Contains("\"3\",\"00020.mpls\",\"Willy Wonka (1971).mkv\"", csv);
    }

    [Fact]
    public void DiscSummaryIncludesNameAndTitleDetails()
    {
        var info = new DiscInfo
        {
            Name = "WONKA",
            Titles = [new LocalTitle { Index = 0, Name = "Feature", Duration = "1:39:45", Size = 20_000_000_000, Chapters = 12, SourceFile = "00020.mpls" }],
        };

        var summary = DiscMetadataWriter.BuildSummary(info);

        Assert.Contains("Name: WONKA", summary);
        Assert.Contains("Title 0:", summary);
        Assert.Contains("Duration: 1:39:45", summary);
        Assert.Contains("Source File: 00020.mpls", summary);
    }

    [Fact]
    public async Task FileUnlockerReturnsTrueForAnUnlockedFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Riparr-{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(path, "x");
        try
        {
            Assert.True(await FileUnlocker.WaitForUnlockAsync(path, attempts: 2, delayMs: 10));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
