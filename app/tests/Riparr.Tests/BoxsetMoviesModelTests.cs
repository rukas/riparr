using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// The explicit box-set movie model (Release.Movies + ReleaseTitle.MovieId): legacy migration, and
// promote routing by MovieId rather than by matching typed title names.
public class BoxsetMoviesModelTests
{
    private static readonly string LibraryRoot = Path.Combine(Path.GetTempPath(), "riparr-boxset-model-lib");
    private static readonly string IdentifyRoot = Path.Combine(Path.GetTempPath(), "riparr-boxset-model-staging");

    private static string Staged(params string[] parts) => Path.Combine([IdentifyRoot, .. parts]);

    private static ReleaseTitle Ripped(int index, string name, string type, Guid? movieId) => new()
    {
        Index = index,
        DiscDbName = name,
        Type = type,
        MovieId = movieId,
        RipStatus = RipJobStatus.Completed,
        OutputPath = Staged("Set", $"title{index:00}.mkv"),
    };

    private static Release Boxset(List<BoxsetMovie> movies, params ReleaseTitle[] titles) => new()
    {
        MediaTitle = "Two-Movie Collection",
        Year = 2020,
        MediaType = "Movie",
        IsBoxset = true,
        MediaFolder = "SET",
        Movies = movies,
        Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "H1", OutputDirectory = Staged("Set"), Titles = [.. titles] }],
    };

    private static PromotionPlan Build(Release release) =>
        PromotionPlanner.Build(release, new NamingOptions(), LibraryRoot, IdentifyRoot, _ => true);

    [Fact]
    public void MigrateLegacy_FoldsPerTitleFieldsIntoMoviesAndAssignsIds()
    {
        var release = new Release
        {
            IsBoxset = true,
            MediaType = "Movie",
            Discs =
            [
                new ReleaseDisc
                {
                    Titles =
                    [
                        new ReleaseTitle { Index = 0, DiscDbName = "Alpha", Type = "MainMovie", MovieYear = 2001, MovieTmdbId = "11", MovieContributionId = "C1" },
                        new ReleaseTitle { Index = 1, DiscDbName = "Beta (Extended)", Type = "MainMovie", MovieYear = 2002 },
                        new ReleaseTitle { Index = 2, DiscDbName = "Reel", Type = "Extra", MovieName = "Beta" },
                    ],
                },
            ],
        };

        Assert.True(BoxsetMovies.MigrateLegacy(release));

        Assert.Equal(2, release.Movies.Count);
        var alpha = release.Movies.Single(m => m.Name == "Alpha");
        Assert.Equal(2001, alpha.Year);
        Assert.Equal("11", alpha.TmdbId);
        Assert.Equal("C1", alpha.ContributionId);
        // The cut parenthetical collapses into the base movie name.
        var beta = release.Movies.Single(m => m.Name == "Beta");
        Assert.Equal(2002, beta.Year);

        var titles = release.Discs[0].Titles;
        Assert.Equal(alpha.Id, titles[0].MovieId);
        Assert.Equal(beta.Id, titles[1].MovieId);   // MainMovie by base name
        Assert.Equal(beta.Id, titles[2].MovieId);   // extra by its old MovieName

        // Idempotent: with a stored list present, a second call does nothing.
        Assert.False(BoxsetMovies.MigrateLegacy(release));
    }

    [Fact]
    public void MigrateLegacy_NoOpForNonBoxset()
    {
        var release = new Release
        {
            IsBoxset = false,
            Discs = [new ReleaseDisc { Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Alpha", Type = "MainMovie", MovieYear = 2001 }] }],
        };
        Assert.False(BoxsetMovies.MigrateLegacy(release));
        Assert.Empty(release.Movies);
    }

    [Fact]
    public void Promote_RoutesByMovieId_OverridingTheTypedName()
    {
        var alpha = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var beta = new BoxsetMovie { Name = "Beta", Year = 2002 };
        // The title is named "Alpha" but explicitly assigned to Beta — the id wins over the name.
        var release = Boxset([alpha, beta], Ripped(0, "Alpha", "MainMovie", beta.Id));

        var plan = Build(release);

        Assert.True(plan.CanPromote);
        Assert.StartsWith("Beta (2002)/", plan.Moves[0].RelativePath);
    }

    [Fact]
    public void Promote_ExtraFollowsItsMovieIdAssignment()
    {
        var alpha = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var beta = new BoxsetMovie { Name = "Beta", Year = 2002 };
        var release = Boxset([alpha, beta],
            Ripped(0, "Alpha", "MainMovie", alpha.Id),
            Ripped(1, "Beta", "MainMovie", beta.Id),
            Ripped(2, "Gag Reel", "Extra", beta.Id));

        var plan = Build(release);

        Assert.Equal("Alpha (2001)/Alpha (2001).mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Beta (2002)/Beta (2002).mkv", plan.Moves[1].RelativePath);
        Assert.Equal("Beta (2002)/Gag Reel-other.mkv", plan.Moves[2].RelativePath);
    }

    [Fact]
    public void Promote_UnassignedTitleFallsBackToSetFolder()
    {
        var alpha = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var beta = new BoxsetMovie { Name = "Beta", Year = 2002 };
        var release = Boxset([alpha, beta],
            Ripped(0, "Alpha", "MainMovie", alpha.Id),
            Ripped(1, "Beta", "MainMovie", beta.Id),
            Ripped(2, "Mystery Teaser", "Trailer", movieId: null));

        var plan = Build(release);

        Assert.Equal("Two-Movie Collection (2020)/Mystery Teaser-trailer.mkv", plan.Moves[2].RelativePath);
    }

    [Fact]
    public void Promote_UnusedAddedMovieDoesNotBlock()
    {
        var used = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var ghost = new BoxsetMovie { Name = "Ghost" }; // added but never assigned, and has no year
        var release = Boxset([used, ghost], Ripped(0, "Alpha", "MainMovie", used.Id));

        var plan = Build(release);

        // The unreferenced movie's missing year must not block the promote.
        Assert.True(plan.CanPromote);
        Assert.Equal("Alpha (2001)/Alpha (2001).mkv", plan.Moves[0].RelativePath);
    }

    [Fact]
    public void Promote_AssignedMovieMissingYearStillBlocks()
    {
        var alpha = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var beta = new BoxsetMovie { Name = "Beta" }; // referenced but yearless
        var release = Boxset([alpha, beta],
            Ripped(0, "Alpha", "MainMovie", alpha.Id),
            Ripped(1, "Beta", "MainMovie", beta.Id));

        var plan = Build(release);

        Assert.False(plan.CanPromote);
        Assert.Contains(plan.Problems, p => p.Contains("Beta") && p.Contains("year"));
    }

    [Fact]
    public void OwnerOf_ResolvesByMovieId()
    {
        var alpha = new BoxsetMovie { Name = "Alpha", Year = 2001 };
        var beta = new BoxsetMovie { Name = "Beta", Year = 2002 };
        var release = Boxset([alpha, beta], Ripped(0, "whatever", "MainMovie", beta.Id));

        Assert.Equal(beta.Id, BoxsetMovies.OwnerOf(release, release.Discs[0])!.Id);
    }
}
