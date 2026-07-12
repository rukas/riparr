using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Promotion;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// User-asserted box sets on unmatched (Track B) releases: BoxsetMovies derivation + the promote
// plan fanning each movie out into its own library folder under the root.
public class PromotionBoxsetTests
{
    private static readonly string LibraryRoot = Path.Combine(Path.GetTempPath(), "riparr-boxset-lib");
    private static readonly string IdentifyRoot = Path.Combine(Path.GetTempPath(), "riparr-boxset-staging");

    private static string Staged(params string[] parts) => Path.Combine([IdentifyRoot, .. parts]);

    private static ReleaseTitle StagedTitle(
        int index, string? name, string type = "MainMovie", int? movieYear = null, string? movieName = null) => new()
    {
        Index = index,
        DiscDbName = name,
        Type = type,
        MovieYear = movieYear,
        MovieName = movieName,
        RipStatus = RipJobStatus.Completed,
        OutputPath = Staged("My Set", $"title{index:00}.mkv"),
    };

    private static Release BoxsetRelease(params ReleaseTitle[] titles) => new()
    {
        MediaTitle = "Daddy's Home 2-Movie Collection",
        Year = 2018,
        MediaType = "Movie",
        IsBoxset = true,
        MediaFolder = "DADDYS_HOME_SET",
        Discs = [new ReleaseDisc { DiscNumber = 1, ContentHash = "H1", OutputDirectory = Staged("My Set"), Titles = [.. titles] }],
    };

    private static PromotionPlan Build(Release release) =>
        PromotionPlanner.Build(release, new NamingOptions(), LibraryRoot, IdentifyRoot, _ => true);

    [Fact]
    public void BoxsetMovies_DerivedFromMainMovies_CutsCollapse()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2 (Extended)", movieYear: 2017),
            StagedTitle(2, "Daddy's Home 2 (Theatrical)"));

        var movies = BoxsetMovies.Movies(release);

        Assert.Equal(2, movies.Count);
        Assert.Contains(movies, m => m is { Name: "Daddy's Home", Year: 2015 });
        // Two cuts of the same movie collapse into one; the year comes from whichever row has it.
        Assert.Contains(movies, m => m is { Name: "Daddy's Home 2", Year: 2017 });
    }

    [Fact]
    public void Promote_EachMovieGetsItsOwnFolderUnderTheRoot()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2", movieYear: 2017),
            StagedTitle(2, "Gag Reel", type: "Extra", movieName: "Daddy's Home 2"));

        var plan = Build(release);

        Assert.True(plan.CanPromote);
        Assert.True(plan.IsBoxset);
        // Destination is the library root; the per-movie folders ride in the relative paths.
        Assert.Equal(LibraryRoot, plan.DestinationDirectory);
        Assert.Equal("Daddy's Home (2015)/Daddy's Home (2015).mkv", plan.Moves[0].RelativePath);
        Assert.Equal("Daddy's Home 2 (2017)/Daddy's Home 2 (2017).mkv", plan.Moves[1].RelativePath);
        Assert.Equal("Daddy's Home 2 (2017)/Gag Reel-other.mkv", plan.Moves[2].RelativePath);
    }

    [Fact]
    public void Promote_CutParentheticalBecomesEditionInsideTheMovieFolder()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2 (Extended)", movieYear: 2017));

        var plan = Build(release);

        Assert.Equal("Daddy's Home 2 (2017)/Daddy's Home 2 (2017) {edition-Extended}.mkv", plan.Moves[1].RelativePath);
    }

    [Fact]
    public void Promote_UnassignedExtraFallsBackToSetFolder()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2", movieYear: 2017),
            StagedTitle(2, "Mystery Teaser", type: "Trailer"));

        var plan = Build(release);

        // Two movies, no assignment → the set-level folder, never a silent guess.
        Assert.Equal("Daddy's Home 2-Movie Collection (2018)/Mystery Teaser-trailer.mkv", plan.Moves[2].RelativePath);
    }

    [Fact]
    public void Promote_SoleMovieAdoptsUnassignedExtras()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Gag Reel", type: "Extra"));

        var plan = Build(release);

        Assert.Equal("Daddy's Home (2015)/Gag Reel-other.mkv", plan.Moves[1].RelativePath);
    }

    [Fact]
    public void Promote_MovieWithoutYearBlocksWithProblem()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2"));

        var plan = Build(release);

        Assert.False(plan.CanPromote);
        Assert.Contains(plan.Problems, p => p.Contains("Daddy's Home 2") && p.Contains("year"));
    }

    [Fact]
    public void Promote_BoxsetUncheckedKeepsSingleFolder()
    {
        var release = BoxsetRelease(
            StagedTitle(0, "Daddy's Home", movieYear: 2015),
            StagedTitle(1, "Daddy's Home 2", movieYear: 2017));
        release.IsBoxset = false;

        var plan = Build(release);

        Assert.False(plan.IsBoxset);
        Assert.Equal(Path.Combine(LibraryRoot, "Daddy's Home 2-Movie Collection (2018)"), plan.DestinationDirectory);
        Assert.All(plan.Moves, m => Assert.DoesNotContain("/", m.RelativePath));
    }
}
