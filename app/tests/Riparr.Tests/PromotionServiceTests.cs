using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Promotion;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

// PromotionService end-to-end against a real temp file tree + SqliteReleaseStore: moves, persistence,
// staging cleanup, partial failure, idempotent re-run.
public class PromotionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private string MoviesRoot => Path.Combine(_root, "Movies");
    private string SeriesRoot => Path.Combine(_root, "TV");
    private string IdentifyRoot => Path.Combine(_root, "_identify");
    private string StagingDir => Path.Combine(IdentifyRoot, "MY_DISC");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private RiparrOptions Options() => new()
    {
        DataPath = Path.Combine(_root, "data"),
        Output = new OutputOptions { MoviesPath = MoviesRoot, SeriesPath = SeriesRoot, IdentifyPath = IdentifyRoot },
    };

    private (PromotionService Service, SqliteReleaseStore Store) NewService()
    {
        var options = TestOptionsMonitor.Of(Options());
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        return (new PromotionService(store, options, NullLogger<PromotionService>.Instance), store);
    }

    private string StageFile(string name)
    {
        Directory.CreateDirectory(StagingDir);
        var path = Path.Combine(StagingDir, name);
        File.WriteAllText(path, "mkv-bytes");
        return path;
    }

    private Release StagedRelease(bool withExcluded = false)
    {
        var release = new Release
        {
            MediaTitle = "This Is 40",
            Year = 2012,
            MediaType = "Movie",
            MediaFolder = "MY_DISC",
            Identified = false,
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1,
                    ContentHash = "HASH1",
                    OutputDirectory = StagingDir,
                    Titles =
                    [
                        new ReleaseTitle
                        {
                            Index = 0, DiscDbName = "This Is 40", Type = "MainMovie", Included = true,
                            RipStatus = RipJobStatus.Completed, OutputPath = StageFile("title00.mkv"),
                        },
                        new ReleaseTitle
                        {
                            Index = 1, DiscDbName = "Making Of", Type = "Extra", Included = true,
                            RipStatus = RipJobStatus.Completed, OutputPath = StageFile("title01.mkv"),
                        },
                    ],
                },
            ],
        };
        if (withExcluded)
        {
            release.Discs[0].Titles.Add(new ReleaseTitle
            {
                Index = 2, Type = "Extra", Included = false,
                RipStatus = RipJobStatus.Completed, OutputPath = StageFile("title02.mkv"),
            });
        }
        return release;
    }

    [Fact]
    public async Task FullSuccessMovesFilesUpdatesStoreAndCleansStaging()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease(withExcluded: true);
        File.WriteAllText(Path.Combine(StagingDir, "front.jpg"), "jpeg");
        await store.UpsertAsync(release);

        var result = await service.PromoteAsync(release.Id);

        Assert.True(result.Success);
        Assert.Equal(2, result.MovedCount);

        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Assert.True(File.Exists(Path.Combine(dest, "This Is 40 (2012).mkv")));
        Assert.True(File.Exists(Path.Combine(dest, "Making Of-other.mkv")));
        Assert.True(File.Exists(Path.Combine(dest, "front.jpg")));

        var loaded = await store.GetAsync(release.Id);
        Assert.NotNull(loaded);
        Assert.NotNull(loaded.PromotedAt);
        Assert.Equal("This Is 40 (2012)", loaded.MediaFolder);
        Assert.Equal(dest, loaded.Discs[0].OutputDirectory);
        Assert.Equal(Path.Combine(dest, "This Is 40 (2012).mkv"), loaded.Discs[0].Titles[0].OutputPath);
        Assert.Equal(Path.Combine(dest, "Making Of-other.mkv"), loaded.Discs[0].Titles[1].OutputPath);

        // Staging fully cleaned: excluded title's file deleted, release staging dir removed.
        Assert.False(Directory.Exists(StagingDir));
    }

    [Fact]
    public async Task MissingLibraryRootFailsWithoutMovingAnything()
    {
        // MoviesRoot deliberately not created — library roots are never auto-created.
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var result = await service.PromoteAsync(release.Id);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("library folder not found"));
        Assert.True(File.Exists(Path.Combine(StagingDir, "title00.mkv")));
        Assert.False(Directory.Exists(MoviesRoot));
        Assert.Null((await store.GetAsync(release.Id))!.PromotedAt);
    }

    [Fact]
    public async Task PartialFailureKeepsProgressAndStaging_ThenRerunCompletes()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        // Block the extra's destination with a directory of the same name: File.Move onto it throws,
        // while the main feature's move succeeds.
        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        var blocker = Path.Combine(dest, "Making Of-other.mkv");
        Directory.CreateDirectory(blocker);

        var partial = await service.PromoteAsync(release.Id);

        Assert.False(partial.Success);
        Assert.Equal(1, partial.MovedCount);
        Assert.Single(partial.Errors);

        var afterPartial = await store.GetAsync(release.Id);
        Assert.NotNull(afterPartial);
        Assert.Null(afterPartial.PromotedAt); // not fully promoted
        // The moved title's new path was persisted even though the run failed overall...
        Assert.Equal(Path.Combine(dest, "This Is 40 (2012).mkv"), afterPartial.Discs[0].Titles[0].OutputPath);
        // ...and staging (with the failed title's file) survives.
        Assert.True(File.Exists(Path.Combine(StagingDir, "title01.mkv")));

        // Unblock and re-run: only the remaining staged title is planned; ends fully promoted.
        Directory.Delete(blocker);
        var rerun = await service.PromoteAsync(release.Id);

        Assert.True(rerun.Success);
        Assert.Equal(1, rerun.MovedCount);
        Assert.True(File.Exists(Path.Combine(dest, "Making Of-other.mkv")));
        Assert.NotNull((await store.GetAsync(release.Id))!.PromotedAt);
        Assert.False(Directory.Exists(StagingDir));
    }

    [Fact]
    public async Task MergesIntoExistingLibraryFolderWithoutOverwriting()
    {
        Directory.CreateDirectory(MoviesRoot);
        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "This Is 40 (2012).mkv"), "an earlier rip");

        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var result = await service.PromoteAsync(release.Id);

        Assert.True(result.Success);
        // The pre-existing file is untouched; the promoted one lands beside it with a numeric suffix.
        Assert.Equal("an earlier rip", File.ReadAllText(Path.Combine(dest, "This Is 40 (2012).mkv")));
        Assert.True(File.Exists(Path.Combine(dest, "This Is 40 (2012) (2).mkv")));
    }

    [Fact]
    public async Task ManuallyDeletedSourceIsSkippedButPromoteStillCompletes()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);
        File.Delete(Path.Combine(StagingDir, "title01.mkv"));

        var result = await service.PromoteAsync(release.Id);

        // A file the user already deleted must not block promotion forever.
        Assert.True(result.Success);
        Assert.Equal(1, result.MovedCount);
        Assert.Single(result.SkippedMissing);
        Assert.NotNull((await store.GetAsync(release.Id))!.PromotedAt);
    }

    [Fact]
    public async Task AlreadyPromotedReleaseRefusesToRunAgain()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        release.PromotedAt = DateTimeOffset.UtcNow;
        await store.UpsertAsync(release);

        var result = await service.PromoteAsync(release.Id);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("already promoted"));
    }
}
