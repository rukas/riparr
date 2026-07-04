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
