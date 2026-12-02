using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// PromotionPlanner: staged identify rips -> library-layout move plan (pure; fake file probe).
public class PromotionPlannerTests
{
    private static readonly string LibraryRoot = Path.Combine(Path.GetTempPath(), "riparr-planner-lib");
    private static readonly string IdentifyRoot = Path.Combine(Path.GetTempPath(), "riparr-planner-staging");

    private static string Staged(params string[] parts) => Path.Combine([IdentifyRoot, .. parts]);

    private static ReleaseTitle StagedTitle(
        int index, string? name, string type = "MainMovie", bool included = true,
        int? season = null, int? episode = null, string? outputPath = null, bool promote = true) => new()
    {
        Index = index,
        DiscDbName = name,
        Type = type,
        Included = included,
        PromoteToLibrary = promote,
        Season = season,
        Episode = episode,
        RipStatus = RipJobStatus.Completed,
        OutputPath = outputPath ?? Staged("My Disc", $"title{index:00}.mkv"),
    };

    private static Release MovieRelease(params ReleaseTitle[] titles) => new()
    {
        MediaTitle = "This Is 40",
        Year = 2012,
        MediaType = "Movie",
        MediaFolder = "THIS_IS_40_DISC", // stale volume-label guess from scan time
        Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "HASH1", OutputDirectory = Staged("My Disc"), Titles = [.. titles] }],
    };

    private static PromotionPlan Build(Release release, Func<string, bool>? fileExists = null) =>
        PromotionPlanner.Build(release, new NamingOptions(), LibraryRoot, IdentifyRoot, fileExists ?? (_ => true));

    [Fact]
    public void MovieWithExtraGetsLibraryLayout_FolderRecomputedFromCorrectedTitle()
    {
        var release = MovieRelease(
            StagedTitle(0, "This Is 40"),
            StagedTitle(1, "Making Of", type: "Extra"));

        var plan = Build(release);

        Assert.True(plan.CanPromote);
        // Folder comes from the user-corrected Title/Year - not the stale volume-label MediaFolder.
        Assert.Equal("This Is 40 (2012)", plan.MediaFolderName);
        Assert.Equal(Path.Combine(LibraryRoot, "This Is 40 (2012)"), plan.DestinationDirectory);
        Assert.Equal("This Is 40 (2012).mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Making Of-other.mkv", plan.Moves[1].RelativePath);
        Assert.Equal(Path.Combine(plan.DestinationDirectory, "This Is 40 (2012).mkv"), plan.Moves[0].DestinationPath);
    }

    [Fact]
    public void MainMovieCutParentheticalLiftsIntoEditionTag()
    {
        var release = MovieRelease(StagedTitle(0, "This Is 40 (Unrated)"));

        var plan = Build(release);

        // The contribution "(Cut)" convention becomes the Plex {edition-…} tag; the title stays clean.
        Assert.Equal("This Is 40 (2012) {edition-Unrated}.mkv", plan.Moves[0].RelativePath);
        Assert.Equal("This Is 40 (2012)", plan.MediaFolderName);
    }

    [Fact]
    public void SeriesEpisodeRoutesIntoSeasonFolder_ExtraStaysAtFolderRoot()
    {
        var release = new Release
        {
            MediaTitle = "Firefly",
            Year = 2002,
            MediaType = "Series",
            Discs =
            [
                new ReleaseDisc
                {
                    DiscNumber = 1,
                    ContentHash = "HASH1",
                    OutputDirectory = Staged("Firefly"),
                    Titles =
                    [
                        StagedTitle(0, "Serenity", type: "Episode", season: 1, episode: 1),
                        StagedTitle(1, "Gag Reel", type: "Featurette"),
                    ],
                },
            ],
        };

        var plan = Build(release);

        Assert.True(plan.CanPromote);
        Assert.Equal("Firefly (2002)", plan.MediaFolderName);
        Assert.Equal("Season 01/Firefly - S01E01 - Serenity.mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Gag Reel-featurette.mkv", plan.Moves[1].RelativePath);
    }

    [Fact]
    public void SeriesEpisodeWithoutSeasonOrEpisodeBlocks()
    {
        var release = new Release
        {
            MediaTitle = "Firefly",
            MediaType = "Series",
            Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "H", OutputDirectory = Staged("Firefly"),
                Titles = [StagedTitle(0, "Serenity", type: "Episode", season: 1, episode: null)] }],
        };

        var plan = Build(release);

        Assert.False(plan.CanPromote);
        Assert.Contains(plan.Problems, p => p.Contains("Season and Episode"));
    }

    [Fact]
    public void MultiDiscSameNamedExtraGetsNumericSuffix()
    {
        var release = new Release
        {
            MediaTitle = "Big Set",
            Year = 2020,
            MediaType = "Movie",
            Discs =
            [
                new ReleaseDisc { DiscNumber = 1, ContentHash = "H1", OutputDirectory = Staged("Big Set", "Disc 01"),
                    Titles = [StagedTitle(0, "Trailer", type: "Trailer", outputPath: Staged("Big Set", "Disc 01", "title00.mkv"))] },
                new ReleaseDisc { DiscNumber = 2, ContentHash = "H2", OutputDirectory = Staged("Big Set", "Disc 02"),
                    Titles = [StagedTitle(0, "Trailer", type: "Trailer", outputPath: Staged("Big Set", "Disc 02", "title00.mkv"))] },
            ],
        };

        var plan = Build(release);

        // "Disc NN" staging folders collapse into one flat library folder - the second same-named extra
        // must not plan the same destination.
        Assert.Equal("Trailer-trailer.mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Trailer-trailer (2).mkv", plan.Moves[1].RelativePath);
    }

    [Fact]
    public void MissingSourceFileIsFlaggedButDoesNotBlock()
    {
        var release = MovieRelease(
            StagedTitle(0, "This Is 40"),
            StagedTitle(1, "Making Of", type: "Extra", outputPath: Staged("My Disc", "gone.mkv")));

        var plan = Build(release, fileExists: p => !p.EndsWith("gone.mkv"));

        Assert.True(plan.CanPromote);
        Assert.False(plan.Moves[0].SourceMissing);
        Assert.True(plan.Moves[1].SourceMissing);
    }

    [Fact]
    public void UnnamedIncludedTitleBlocks_UnnamedExcludedTitleBecomesCleanup()
    {
        var blocked = Build(MovieRelease(StagedTitle(0, name: null)));
        Assert.False(blocked.CanPromote);
        Assert.Contains(blocked.Problems, p => p.Contains("isn't named"));

        var excludedPath = Staged("My Disc", "title01.mkv");
        var plan = Build(MovieRelease(
            StagedTitle(0, "This Is 40"),
            StagedTitle(1, name: null, included: false, outputPath: excludedPath)));
        Assert.True(plan.CanPromote);
        Assert.Single(plan.Moves);
        Assert.Contains(excludedPath, plan.CleanupFiles);
    }

    [Fact]
    public void IncludedButNotPromotedTitleBecomesCleanup_AndNeedsNoName()
    {
        // Identify/contribute everything, but only copy the feature to the library. The trailer is
        // included (so it's contributed) yet not promoted: its staged file is cleaned up, not moved,
        // and its missing name must not block the promote (naming gates the move it doesn't get).
        var trailerPath = Staged("My Disc", "title01.mkv");
        var plan = Build(MovieRelease(
            StagedTitle(0, "This Is 40"),
            StagedTitle(1, name: null, type: "Trailer", promote: false, outputPath: trailerPath)));

        Assert.True(plan.CanPromote);
        Assert.Single(plan.Moves);
        Assert.Equal(0, plan.Moves[0].TitleIndex);
        Assert.Contains(trailerPath, plan.CleanupFiles);
    }

    [Fact]
    public void TitleAlreadyInLibraryIsNotPlannedAgain()
    {
        // Re-run after a partial failure: the already-moved title's OutputPath is no longer in staging.
        var alreadyMoved = StagedTitle(0, "This Is 40",
            outputPath: Path.Combine(LibraryRoot, "This Is 40 (2012)", "This Is 40 (2012).mkv"));
        var stillStaged = StagedTitle(1, "Making Of", type: "Extra");

        var plan = Build(MovieRelease(alreadyMoved, stillStaged));

        Assert.Single(plan.Moves);
        Assert.Equal(1, plan.Moves[0].TitleIndex);
    }

    [Fact]
    public void NothingLeftInStagingReportsNoMoves()
    {
        var release = MovieRelease(StagedTitle(0, "This Is 40",
            outputPath: Path.Combine(LibraryRoot, "This Is 40 (2012)", "This Is 40 (2012).mkv")));

        var plan = Build(release);

        Assert.False(plan.CanPromote);
        Assert.Empty(plan.Moves);
        Assert.Contains(plan.Problems, p => p.Contains("No ripped titles"));
    }

    [Fact]
    public void StagingDirectoriesAreAllInsideStagingAndIncludeDiscParents()
    {
        var release = new Release
        {
            MediaTitle = "Big Set",
            MediaType = "Movie",
            Discs =
            [
                new ReleaseDisc { DiscNumber = 1, ContentHash = "H1", OutputDirectory = Staged("Big Set", "Disc 01"),
                    Titles = [StagedTitle(0, "Feature", outputPath: Staged("Big Set", "Disc 01", "title00.mkv"))] },
            ],
        };

        var plan = Build(release);

        var dirs = plan.StagingDirectories.ToList();
        Assert.All(dirs, d => Assert.True(PromotionPlanner.IsStaged(d, IdentifyRoot)));
        Assert.Contains(Path.GetFullPath(Staged("Big Set", "Disc 01")), dirs);
        Assert.Contains(Path.GetFullPath(Staged("Big Set")), dirs);
        // Deepest-first so the disc folder empties before its parent is tried.
        Assert.True(dirs.IndexOf(Path.GetFullPath(Staged("Big Set", "Disc 01")))
                    < dirs.IndexOf(Path.GetFullPath(Staged("Big Set"))));
    }

    [Fact]
    public void LegacyIdentifySegmentPathStillCountsAsStaged()
    {
        // Rips staged by builds where staging was {Base}/_identify rather than a dedicated root.
        var legacy = Path.Combine(Path.GetTempPath(), "old-output", "_identify", "My Disc", "title00.mkv");
        var release = MovieRelease(StagedTitle(0, "This Is 40", outputPath: legacy));
        release.Discs[0].OutputDirectory = Path.GetDirectoryName(legacy);

        var plan = Build(release);

        Assert.True(plan.CanPromote);
        Assert.Equal(legacy, plan.Moves[0].SourcePath);
    }
}
