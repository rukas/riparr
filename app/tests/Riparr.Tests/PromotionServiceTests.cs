using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Jobs;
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

    private (PromotionService Service, SqliteReleaseStore Store) NewService(InMemoryRipJobStore? jobs = null)
    {
        var options = TestOptionsMonitor.Of(Options());
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        return (new PromotionService(store, jobs ?? new InMemoryRipJobStore(), options, NullLogger<PromotionService>.Instance), store);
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
        // MoviesRoot deliberately not created - library roots are never auto-created.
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

    // Resume an interrupted promote where a cross-volume copy finished but the source delete / store update
    // never ran: the identical file is already at the destination and the source still sits in staging. The
    // re-run must adopt it (drop the leftover source) rather than write a " (2)" duplicate.
    [Fact]
    public async Task ResumeAdoptsIdenticalDestinationAndDropsLeftoverSource()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        // Pre-place both title files at their destinations with identical bytes to the staged sources.
        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Directory.CreateDirectory(dest);
        File.Copy(Path.Combine(StagingDir, "title00.mkv"), Path.Combine(dest, "This Is 40 (2012).mkv"));
        File.Copy(Path.Combine(StagingDir, "title01.mkv"), Path.Combine(dest, "Making Of-other.mkv"));

        var result = await service.PromoteAsync(release.Id);

        Assert.True(result.Success);
        Assert.Equal(2, result.MovedCount);
        // No duplicate written, and the leftover staging sources are gone.
        Assert.False(File.Exists(Path.Combine(dest, "This Is 40 (2012) (2).mkv")));
        Assert.False(File.Exists(Path.Combine(dest, "Making Of-other (2).mkv")));
        Assert.False(Directory.Exists(StagingDir));
        var loaded = await store.GetAsync(release.Id);
        Assert.NotNull(loaded!.PromotedAt);
        Assert.Equal(Path.Combine(dest, "This Is 40 (2012).mkv"), loaded.Discs[0].Titles[0].OutputPath);
    }

    // Resume where a same-volume move already completed (source gone, destination present) but the store was
    // never updated: adopt the destination file instead of reporting the title as missing.
    [Fact]
    public async Task ResumeAdoptsDestinationWhenSourceAlreadyMoved()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Directory.CreateDirectory(dest);
        // title00 was already moved out of staging on the prior run; title01 is still staged.
        File.Move(Path.Combine(StagingDir, "title00.mkv"), Path.Combine(dest, "This Is 40 (2012).mkv"));

        var result = await service.PromoteAsync(release.Id);

        Assert.True(result.Success);
        Assert.Equal(2, result.MovedCount);       // the adopted one + the newly moved one
        Assert.Empty(result.SkippedMissing);      // the moved-away title is adopted, not "missing"
        Assert.True(File.Exists(Path.Combine(dest, "Making Of-other.mkv")));
        var loaded = await store.GetAsync(release.Id);
        Assert.Equal(Path.Combine(dest, "This Is 40 (2012).mkv"), loaded!.Discs[0].Titles[0].OutputPath);
        Assert.NotNull(loaded.PromotedAt);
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

    // Progress reporting is advisory: a sink that throws (e.g. one bound to a Blazor circuit that's since
    // been torn down because the user navigated away mid-promote) must not abort the move loop and leave
    // files split across staging and the library.
    [Fact]
    public async Task ThrowingProgressSinkDoesNotAbortTheMoves()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var throwingProgress = new DelegateProgress(_ => throw new InvalidOperationException("sink is gone"));
        var result = await service.PromoteAsync(release.Id, throwingProgress);

        Assert.True(result.Success);
        Assert.Equal(2, result.MovedCount);
        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Assert.True(File.Exists(Path.Combine(dest, "This Is 40 (2012).mkv")));
        Assert.True(File.Exists(Path.Combine(dest, "Making Of-other.mkv")));
        Assert.NotNull((await store.GetAsync(release.Id))!.PromotedAt);
    }

    // The service exposes live in-flight state (used by a UI row re-created after the user navigated away)
    // and raises Changed on start / tick / finish so subscribers can reflect it.
    [Fact]
    public async Task ExposesInFlightStateAndRaisesChanged()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var changes = 0;
        service.Changed += _ => Interlocked.Increment(ref changes);

        Assert.False(service.IsPromoting(release.Id));
        Assert.Null(service.ProgressFor(release.Id));

        var insideFirstMove = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        var progress = new DelegateProgress(_ =>
        {
            insideFirstMove.TrySetResult();
            releaseFirst.Task.Wait();
        });

        var run = service.PromoteAsync(release.Id, progress);
        await insideFirstMove.Task;

        // Mid-run: reported as promoting, with a live progress tick naming the destination.
        Assert.True(service.IsPromoting(release.Id));
        Assert.NotNull(service.ProgressFor(release.Id));
        Assert.Equal("This Is 40 (2012).mkv", service.ProgressFor(release.Id)!.FileName);

        releaseFirst.SetResult();
        await run;

        // Cleared once finished, and Changed fired along the way (start + ticks + finish).
        Assert.False(service.IsPromoting(release.Id));
        Assert.Null(service.ProgressFor(release.Id));
        Assert.True(changes >= 3);
    }

    // Progress ticks name the library-layout destination file (what the file becomes), not the staging
    // source (e.g. "title01 (1_35_15, 1 seg).mkv") that means nothing to the user.
    [Fact]
    public async Task ProgressReportsDestinationFileNames()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var reported = new List<string>();
        var progress = new DelegateProgress(p => { lock (reported) reported.Add(p.FileName); });

        var result = await service.PromoteAsync(release.Id, progress);

        Assert.True(result.Success);
        Assert.Contains("This Is 40 (2012).mkv", reported);
        Assert.Contains("Making Of-other.mkv", reported);
        // Never the staging source names.
        Assert.DoesNotContain("title00.mkv", reported);
        Assert.DoesNotContain("title01.mkv", reported);
    }

    // Two overlapping promotes of the same release must not race the same files (which is what produced the
    // " (2)" duplicates). While one run is in flight, a second is rejected outright rather than run alongside.
    [Fact]
    public async Task ConcurrentPromoteOfSameReleaseIsRejected()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var firstIsInside = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        // Block the first run inside its move loop (at the first progress tick) so it holds the single-flight
        // claim while we fire the second one.
        var blockingProgress = new DelegateProgress(_ =>
        {
            firstIsInside.TrySetResult();
            releaseFirst.Task.Wait();
        });

        var first = service.PromoteAsync(release.Id, blockingProgress);
        await firstIsInside.Task;

        var second = await service.PromoteAsync(release.Id);
        Assert.False(second.Success);
        Assert.Contains(second.Errors, e => e.Contains("already in progress"));

        releaseFirst.SetResult();
        var firstResult = await first;
        Assert.True(firstResult.Success);
        Assert.Equal(2, firstResult.MovedCount);

        // Only one set of files landed - no " (2)" duplicate from a racing second run.
        var dest = Path.Combine(MoviesRoot, "This Is 40 (2012)");
        Assert.True(File.Exists(Path.Combine(dest, "This Is 40 (2012).mkv")));
        Assert.False(File.Exists(Path.Combine(dest, "This Is 40 (2012) (2).mkv")));
    }

    // Once a run finishes it releases its claim, so a later, sequential promote of the same release still runs
    // (guarding against a leaked claim that would wedge the release permanently).
    [Fact]
    public async Task SequentialPromoteAfterOneCompletesStillRuns()
    {
        Directory.CreateDirectory(MoviesRoot);
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var first = await service.PromoteAsync(release.Id);
        Assert.True(first.Success);

        // Already promoted now - the second is refused for that reason, not by a stuck in-flight claim.
        var second = await service.PromoteAsync(release.Id);
        Assert.False(second.Success);
        Assert.Contains(second.Errors, e => e.Contains("already promoted"));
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

    private string StageFileIn(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "mkv-bytes");
        return path;
    }

    // A two-disc release with each disc's files in its own staging folder.
    private Release TwoDiscStagedRelease()
    {
        var disc1Dir = Path.Combine(IdentifyRoot, "DISC_ONE");
        var disc2Dir = Path.Combine(IdentifyRoot, "DISC_TWO");
        return new Release
        {
            MediaTitle = "Some Set", Year = 2001, MediaType = "Movie", Identified = false,
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1, ContentHash = "HASH1", OutputDirectory = disc1Dir,
                    Titles = [ new ReleaseTitle { Index = 0, Included = true, RipStatus = RipJobStatus.Completed, OutputPath = StageFileIn(disc1Dir, "d1t0.mkv") } ],
                },
                new ReleaseDisc
                {
                    DiscNumber = 2, ContentHash = "HASH2", OutputDirectory = disc2Dir,
                    Titles =
                    [
                        new ReleaseTitle { Index = 0, Included = true, RipStatus = RipJobStatus.Completed, OutputPath = StageFileIn(disc2Dir, "d2t0.mkv") },
                        new ReleaseTitle { Index = 1, Included = true, RipStatus = RipJobStatus.Completed, OutputPath = StageFileIn(disc2Dir, "d2t1.mkv") },
                    ],
                },
            ],
        };
    }

    [Fact]
    public async Task RemoveDiscDeletesItsFilesAndDropsItKeepingOtherDiscs()
    {
        var (service, store) = NewService();
        var release = TwoDiscStagedRelease();
        var disc2Dir = release.Discs[1].OutputDirectory!;
        var disc1File = release.Discs[0].Titles[0].OutputPath!;
        await store.UpsertAsync(release);

        var result = await service.RemoveDiscAsync(release.Id, "HASH2");

        Assert.True(result.Success);
        Assert.Equal(2, result.DeletedFiles);
        Assert.False(result.ReleaseDeleted);
        Assert.False(Directory.Exists(disc2Dir)); // emptied then removed
        Assert.True(File.Exists(disc1File));       // the other disc's files are untouched

        var loaded = await store.GetAsync(release.Id);
        Assert.NotNull(loaded);
        Assert.Single(loaded.Discs);
        Assert.Equal("HASH1", loaded.Discs[0].ContentHash);
    }

    [Fact]
    public async Task RemovingTheLastDiscDeletesTheReleaseAndItsFiles()
    {
        var (service, store) = NewService();
        var release = StagedRelease();
        var file0 = release.Discs[0].Titles[0].OutputPath!;
        await store.UpsertAsync(release);

        var result = await service.RemoveDiscAsync(release.Id, "HASH1");

        Assert.True(result.Success);
        Assert.True(result.ReleaseDeleted);
        Assert.Equal(2, result.DeletedFiles);
        Assert.False(File.Exists(file0));
        Assert.False(Directory.Exists(StagingDir));
        Assert.Null(await store.GetAsync(release.Id));
    }

    [Fact]
    public async Task RemoveDiscLeavesASharedDirectoryThatStillHasOtherFiles()
    {
        var (service, store) = NewService();
        var shared = Path.Combine(MoviesRoot, "Shared (2001)");
        var keep = StageFileIn(shared, "other-disc.mkv");
        var release = new Release
        {
            MediaTitle = "Shared", Year = 2001, MediaType = "Movie", Identified = false,
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1, ContentHash = "H1", OutputDirectory = shared,
                    Titles = [ new ReleaseTitle { Index = 0, Included = true, RipStatus = RipJobStatus.Completed, OutputPath = StageFileIn(shared, "remove-me.mkv") } ],
                },
                new ReleaseDisc { DiscNumber = 2, ContentHash = "H2", Titles = [] },
            ],
        };
        await store.UpsertAsync(release);

        var result = await service.RemoveDiscAsync(release.Id, "H1");

        Assert.True(result.Success);
        Assert.Equal(1, result.DeletedFiles);
        Assert.True(Directory.Exists(shared)); // still holds the other disc's file → kept
        Assert.True(File.Exists(keep));
        Assert.False(File.Exists(Path.Combine(shared, "remove-me.mkv")));
    }

    [Fact]
    public async Task RemoveDiscOnMissingReleaseOrDiscReportsFailure()
    {
        var (service, store) = NewService();
        var release = StagedRelease();
        await store.UpsertAsync(release);

        var missingRelease = await service.RemoveDiscAsync(Guid.NewGuid(), "HASH1");
        Assert.False(missingRelease.Success);
        Assert.Contains(missingRelease.Errors, e => e.Contains("Release not found"));

        var missingDisc = await service.RemoveDiscAsync(release.Id, "NOPE");
        Assert.False(missingDisc.Success);
        Assert.Contains(missingDisc.Errors, e => e.Contains("Disc not found"));
    }

    // Discarding an un-promoted release deletes its staged files (across all discs) and removes the now-empty
    // staging folders, leaving nothing orphaned under _identify - and drops the release record.
    [Fact]
    public async Task DeleteReleaseRemovesStagedFilesAndRecord()
    {
        var (service, store) = NewService();
        var release = TwoDiscStagedRelease();
        var disc1Dir = release.Discs[0].OutputDirectory!;
        var disc2Dir = release.Discs[1].OutputDirectory!;
        await store.UpsertAsync(release);

        var result = await service.DeleteReleaseAsync(release.Id);

        Assert.True(result.Success);
        Assert.Equal(3, result.DeletedFiles);       // d1t0 + d2t0 + d2t1
        Assert.True(result.ReleaseDeleted);
        Assert.False(Directory.Exists(disc1Dir));   // emptied staging folders removed
        Assert.False(Directory.Exists(disc2Dir));
        Assert.Null(await store.GetAsync(release.Id));
    }

    // The identify-root guard: files that already live in the library (a promoted release) are never deleted
    // by a discard - only the record goes.
    [Fact]
    public async Task DeleteReleaseLeavesLibraryFilesUntouched()
    {
        Directory.CreateDirectory(MoviesRoot);
        var libDir = Path.Combine(MoviesRoot, "Kept (2001)");
        var libFile = StageFileIn(libDir, "Kept (2001).mkv"); // lives under Movies, not _identify
        var (service, store) = NewService();
        var release = new Release
        {
            MediaTitle = "Kept", Year = 2001, MediaType = "Movie", Identified = false,
            PromotedAt = DateTimeOffset.UtcNow,
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1, ContentHash = "H1", OutputDirectory = libDir,
                    Titles = [ new ReleaseTitle { Index = 0, Included = true, RipStatus = RipJobStatus.Completed, OutputPath = libFile } ],
                },
            ],
        };
        await store.UpsertAsync(release);

        var result = await service.DeleteReleaseAsync(release.Id);

        Assert.True(result.Success);
        Assert.Equal(0, result.DeletedFiles);       // nothing under _identify
        Assert.True(File.Exists(libFile));          // library file kept
        Assert.Null(await store.GetAsync(release.Id));
    }

    // A synchronous IProgress sink whose Report body is supplied by the test - Report runs inline on the
    // caller (the move loop's worker thread), unlike Progress<T> which posts to a captured sync context.
    private sealed class DelegateProgress(Action<PromotionProgress> onReport) : IProgress<PromotionProgress>
    {
        public void Report(PromotionProgress value) => onReport(value);
    }

    // A rip still writing for this release blocks both destructive actions - otherwise its finished files
    // would land in staging with no release pointing at them.
    [Fact]
    public async Task DeleteAndRemoveDiscRefusedWhileReleaseIsRipping()
    {
        var jobs = new InMemoryRipJobStore();
        var (service, store) = NewService(jobs);
        var release = TwoDiscStagedRelease();
        await store.UpsertAsync(release);
        jobs.Add(new RipJob
        {
            DriveIndex = 0, DiscName = "D", OutputDirectory = StagingDir, Titles = [], ReleaseId = release.Id,
            Status = RipJobStatus.Running,
        });

        var delete = await service.DeleteReleaseAsync(release.Id);
        var remove = await service.RemoveDiscAsync(release.Id, release.Discs[0].ContentHash);

        Assert.False(delete.Success);
        Assert.False(remove.Success);
        Assert.Contains(delete.Errors, e => e.Contains("still ripping"));
        Assert.NotNull(await store.GetAsync(release.Id));
        Assert.All(release.Discs.SelectMany(d => d.Titles).Select(t => t.OutputPath!), path => Assert.True(File.Exists(path)));
    }

    // A set ripped a few discs at a time: disc 1 is done and named, disc 2 is still ripping into the release.
    // Promote waits (it would move the release's files while the rip writes into it), then goes once it ends.
    [Fact]
    public async Task PromoteRefusedWhileAnotherDiscOfTheReleaseIsRipping()
    {
        Directory.CreateDirectory(MoviesRoot);
        var jobs = new InMemoryRipJobStore();
        var (service, store) = NewService(jobs);
        var release = StagedRelease();
        await store.UpsertAsync(release);
        var rip = new RipJob
        {
            DriveIndex = 0, DiscName = "D2", OutputDirectory = StagingDir, Titles = [], ReleaseId = release.Id,
            DiscNumber = 2, Status = RipJobStatus.Running,
        };
        jobs.Add(rip);

        var refused = await service.PromoteAsync(release.Id);

        Assert.False(refused.Success);
        Assert.Contains(refused.Errors, e => e.Contains("finished ripping"));
        Assert.Null((await store.GetAsync(release.Id))!.PromotedAt);
        Assert.All(release.Discs[0].Titles.Select(t => t.OutputPath!), path => Assert.True(File.Exists(path)));

        rip.Status = RipJobStatus.Completed;
        var promoted = await service.PromoteAsync(release.Id);

        Assert.True(promoted.Success);
        Assert.NotNull((await store.GetAsync(release.Id))!.PromotedAt);
    }
}
