using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// ContributionPlanBuilder.BuildFromRelease: a persisted Release + disc -> the TheDiscDB hand-off view model,
// plus the shared format-guess / slugify helpers.
public class ContributionPlanBuilderTests
{
    private const string BaseUrl = "https://thediscdb.com";

    private static Release SampleReleaseWith(ReleaseDisc disc,
        string mediaTitle = "Argo", int year = 2012, string upc = "883929548873") => new()
    {
        MediaTitle = mediaTitle,
        Year = year,
        Upc = upc,
        Asin = "B01LTHO3QO",
        RegionCode = "1",
        Locale = "en-us",
        ReleaseTitle = "4K UHD + Blu-ray (2016)",
        ReleaseSlug = "4k-uhd--blu-ray-2016",
        ReleaseDate = "2016-11-01",
        CoverUrl = "https://thediscdb.com/images/cover.jpg",
        Discs = [disc],
    };

    [Fact]
    public void BuildFromReleaseMapsReleaseAndDiscFields()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1,
            DiscName = "ARGO_4K",
            Format = "4K UHD",
            Slug = "4k-custom",
            ContentHash = "CAFEBABE",
            RawLog = "log",
            Titles =
            [
                new ReleaseTitle
                {
                    Index = 0, DiscDbName = "Argo", Type = "MainMovie", Included = true,
                    Duration = "2:00:00", DisplaySize = "60 GB", Size = 60_000_000_000,
                    Chapters = 20, SourceFile = "00001.mpls", SegmentMap = "5",
                },
            ],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Equal("https://thediscdb.com/contribute", plan.ContributeUrl);
        Assert.Equal("Argo", plan.MediaTitle);
        Assert.Equal(2012, plan.Year);
        Assert.Equal("883929548873", plan.Upc);
        Assert.Equal("B01LTHO3QO", plan.Asin);
        Assert.Equal("1", plan.RegionCode);
        Assert.Equal("en-us", plan.Locale);
        Assert.Equal("4K UHD + Blu-ray (2016)", plan.ReleaseTitle);
        Assert.Equal("ARGO_4K", plan.DiscName);
        Assert.Equal("4K UHD", plan.DiscFormat);
        Assert.Equal("4k-custom", plan.DiscSlug); // stored (DiscDB/user) slug preserved
        Assert.Equal("CAFEBABE", plan.ContentHash);
        Assert.Equal("4k-uhd--blu-ray-2016", plan.ReleaseSlug); // resolved slug preferred over the format default

        var item = Assert.Single(plan.Items);
        Assert.Equal(0, item.Index);
        Assert.Equal("Argo", item.Name);
        Assert.Equal("MainMovie", item.Type);
        Assert.Equal(20, item.Chapters);
        Assert.Equal(1, item.SegmentCount); // "5" -> one segment
    }

    [Fact]
    public void BuildFromReleaseHidesSyntheticLabelIdentity()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Feature", Type = "MainMovie", Included = true }],
        };
        // A label-tier release stores "LABEL-<name>" / "<name> (Label)" as identity keys, not real
        // Amazon/DiscDB metadata — the contribution hand-off must not surface them as copy-ready values.
        var release = SampleReleaseWith(disc);
        release.Asin = Riparr.Core.Releases.LabelRelease.SyntheticAsin("Project X");
        release.ReleaseTitle = Riparr.Core.Releases.LabelRelease.SyntheticTitle("Project X");

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Null(plan.Asin);
        Assert.Null(plan.ReleaseTitle);
    }

    [Fact]
    public void BuildFromReleaseExcludesNonIncludedTitles()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray",
            Titles =
            [
                new ReleaseTitle { Index = 0, DiscDbName = "Feature", Type = "MainMovie", Included = true },
                new ReleaseTitle { Index = 1, DiscDbName = "Hidden", Type = "Extra", Included = false },
            ],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Single(plan.Items);
        Assert.Equal(0, plan.Items[0].Index);
    }

    [Fact]
    public void BuildFromReleaseFallsBackToPlaceholderForUnnamedTitle()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray",
            Titles = [new ReleaseTitle { Index = 3, DiscDbName = "", Type = "Extra", Included = true }],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Equal("Title 03", plan.Items[0].Name);
    }

    [Fact]
    public void BuildFromReleaseSummaryTextCarriesTypeSourceAndSeasonEpisode()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray",
            Titles =
            [
                new ReleaseTitle
                {
                    Index = 0, DiscDbName = "Pilot", Type = "Episode", Included = true,
                    Duration = "0:42:00", DisplaySize = "5 GB", Size = 5_000_000_000,
                    Chapters = 6, SourceFile = "00800.mpls", SegmentMap = "1,2", Season = 1, Episode = 1,
                },
            ],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Contains("Name: Pilot", plan.SummaryText);
        Assert.Contains("Type: Episode", plan.SummaryText);
        Assert.Contains("Source file name: 00800.mpls", plan.SummaryText);
        Assert.Contains("Segment count: 2", plan.SummaryText);
        Assert.Contains("Season: 1", plan.SummaryText);
        Assert.Contains("Episode: 1", plan.SummaryText);
    }

    // ---- Shared helpers used by the scan-merge path (GuessFormat / Slugify) ----------------

    [Fact]
    public void GuessFormatDetectsBluRayFromMplsSources()
    {
        var disc = new DiscInfo { Titles = [new LocalTitle { Index = 0, SourceFile = "00001.mpls" }] };
        Assert.Equal("Blu-ray", ContributionPlanBuilder.GuessFormat(disc));
    }

    [Fact]
    public void GuessFormatDetectsDvdFromVobSources()
    {
        var disc = new DiscInfo { Titles = [new LocalTitle { Index = 0, SourceFile = "VTS_01_1.VOB" }] };
        Assert.Equal("DVD", ContributionPlanBuilder.GuessFormat(disc));
    }

    [Theory]
    [InlineData("4K UHD", "4k-uhd")]
    [InlineData("Blu-ray", "blu-ray")]
    [InlineData("  DVD  ", "dvd")]
    public void SlugifyLowercasesAndHyphenates(string input, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.Slugify(input));

    // ---- Convention slugs (TheDiscDb discussion #59) ---------------------------------------

    [Theory]
    [InlineData("Blu-ray", "bd")]
    [InlineData("4K UHD", "4k")]
    [InlineData("DVD", "dvd")]
    [InlineData("HD DVD", "hd-dvd")] // unknown format falls back to the plain slug
    [InlineData(null, "")]
    public void FormatCodeAbbreviatesKnownFormats(string? input, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.FormatCode(input));

    [Theory]
    [InlineData("Blu-ray", 1, 1, 6, "bd-s01d01")]  // TV: disctype-sXXdYY
    [InlineData("DVD", 3, 12, 24, "dvd-s03d12")]
    [InlineData("4K UHD", null, 1, 1, "4k")]        // movie, single disc: bare code
    [InlineData("Blu-ray", null, 2, 3, "bd-d02")]   // movie, multi-disc: keep slugs unique
    public void BuildDiscSlugFollowsConvention(string format, int? season, int discNumber, int discCount, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.BuildDiscSlug(format, season, discNumber, discCount));

    [Theory]
    [InlineData(2010, "Blu-ray", "en-gb", null, "2010-bd-gb")]  // year-disctype-countrycode
    [InlineData(2016, "4K UHD", null, "US", "2016-4k-us")]      // 2-letter region code as country
    [InlineData(2016, "4K UHD", null, "A", "2016-4k")]          // Blu-ray region letter isn't a country
    [InlineData(2012, "DVD", "en", "1", "2012-dvd")]            // no region subtag, DVD region digit
    [InlineData(null, "Blu-ray", "en-us", null, "blu-ray")]     // no year -> old bare-format fallback
    public void BuildReleaseSlugFollowsConvention(int? year, string format, string? locale, string? regionCode, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.BuildReleaseSlug(year, format, locale, regionCode));

    [Fact]
    public void DiscSeasonAgreesAcrossIncludedTitlesIgnoringSeasonlessExtras()
    {
        var disc = new ReleaseDisc
        {
            Titles =
            [
                new ReleaseTitle { Index = 0, Season = 2, Included = true },
                new ReleaseTitle { Index = 1, Season = 2, Included = true },
                new ReleaseTitle { Index = 2, Season = null, Included = true },  // extra
                new ReleaseTitle { Index = 3, Season = 9, Included = false },    // excluded: ignored
            ],
        };
        Assert.Equal(2, ContributionPlanBuilder.DiscSeason(disc));

        disc.Titles[2].Season = 3; // mixed seasons -> unknown
        Assert.Null(ContributionPlanBuilder.DiscSeason(disc));
    }

    [Fact]
    public void BuildFromReleaseDerivesConventionSlugsWhenStoredSlugsAreBlank()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Pilot", Included = true, Season = 1 }],
        };
        var release = SampleReleaseWith(disc);
        release.ReleaseSlug = null;

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Equal("2012-bd-us", plan.ReleaseSlug); // year + format code + locale country
        Assert.Equal("bd-s01d01", plan.DiscSlug);     // TV disc: disctype-sXXdYY
    }

    [Theory]
    [InlineData(null, true)]            // blank = "use the default", never warns
    [InlineData("  ", true)]
    [InlineData("2010-bd-uk", true)]
    [InlineData("2016-4k", true)]       // country unknown is fine
    [InlineData("2012-dvd-us", true)]
    [InlineData("blu-ray", false)]      // old bare-format shape
    [InlineData("2010-bluray-uk", false)]
    [InlineData("dune-part-two-4k", false)]
    public void IsConventionReleaseSlugWarnsOnUnconventionalShapes(string? slug, bool expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.IsConventionReleaseSlug(slug));

    [Theory]
    [InlineData(null, true)]
    [InlineData("bd", true)]
    [InlineData("4k", true)]
    [InlineData("bd-s01d01", true)]
    [InlineData("dvd-s10d03", true)]
    [InlineData("bd-d02", true)]
    [InlineData("blu-ray", false)]
    [InlineData("bd-s1d1", false)]      // convention zero-pads
    [InlineData("disc-1", false)]
    public void IsConventionDiscSlugWarnsOnUnconventionalShapes(string? slug, bool expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.IsConventionDiscSlug(slug));

    [Fact]
    public void DiscSlugSeasonFormIsGatedOnSeriesMediaType()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Pilot", Included = true, Season = 1 }],
        };
        var release = SampleReleaseWith(disc);

        // An explicit Movie never gets the sXXdYY form, even with stray Season values.
        release.MediaType = "Movie";
        Assert.Equal("bd", ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl).DiscSlug);

        release.MediaType = "Series";
        Assert.Equal("bd-s01d01", ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl).DiscSlug);

        // Pre-MediaType rows: seasons present => treated as TV (keeps the old behavior).
        release.MediaType = null;
        Assert.Equal("bd-s01d01", ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl).DiscSlug);
    }

    [Fact]
    public void BuildFromReleaseMapsTmdbIdToExternalIdentity()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "bd",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Feature", Included = true }],
        };
        var release = SampleReleaseWith(disc);
        release.MediaType = "Movie";
        release.TmdbId = "68734";

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Equal("68734", plan.ExternalId);
        Assert.Equal("TMDB", plan.ExternalProvider);
        Assert.Equal("Movie", plan.MediaType);
    }

    [Fact]
    public void BuildFromReleaseLeavesExternalIdentityNullWithoutTmdbId()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "bd",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Feature", Included = true }],
        };
        var release = SampleReleaseWith(disc); // no TmdbId set

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Null(plan.ExternalId);
        Assert.Null(plan.ExternalProvider);
    }

    [Fact]
    public void BuildFromReleaseTreatsLegacyAutoSlugAsBlank()
    {
        // Older builds stored Slugify(format) ("blu-ray") on every disc; that's not user input, so the
        // convention default wins over it.
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "blu-ray",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Feature", Included = true }],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Equal("bd", plan.DiscSlug);
    }
}
