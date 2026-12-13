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
        // Amazon/DiscDB metadata - the contribution hand-off must not surface them as copy-ready values.
        var release = SampleReleaseWith(disc);
        release.Asin = Riparr.Core.Releases.LabelRelease.SyntheticAsin("Project X");
        release.ReleaseTitle = Riparr.Core.Releases.LabelRelease.SyntheticTitle("Project X");

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Null(plan.Asin);
        Assert.Equal("Blu-ray", plan.ReleaseTitle); // the format-derived suggestion, not "Project X (Label)"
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

    [Fact]
    public void GuessFormatTrustsMakeMkvsDiscType()
    {
        // A DVD's titles usually carry no source file, which used to fall through to "Blu-ray".
        var disc = new DiscInfo { Type = "DVD", Titles = [new LocalTitle { Index = 0 }] };
        Assert.Equal("DVD", ContributionPlanBuilder.GuessFormat(disc));
    }

    [Theory]
    [InlineData("720x480", "DVD")]
    [InlineData("720x576", "DVD")]
    [InlineData("1920x1080", "Blu-ray")]
    public void GuessFormatFallsBackToTheVideoResolution(string videoSize, string expected)
    {
        var video = new LocalTrack { Index = 0, Type = TrackType.Video, VideoSize = videoSize };
        var disc = new DiscInfo { Titles = [new LocalTitle { Index = 0, Tracks = [video] }] };
        Assert.Equal(expected, ContributionPlanBuilder.GuessFormat(disc));
    }

    [Theory]
    [InlineData("4K UHD", "4k-uhd")]
    [InlineData("Blu-ray", "blu-ray")]
    [InlineData("  DVD  ", "dvd")]
    public void SlugifyLowercasesAndHyphenates(string input, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.Slugify(input));

    // ---- Convention slugs (matching TheDiscDb's real catalogue) ----------------------------

    [Theory]
    [InlineData("Blu-ray", "blu-ray")]  // full word - the catalogue's dominant form, not the "bd" code
    [InlineData("4K UHD", "4k")]
    [InlineData("DVD", "dvd")]
    [InlineData("HD DVD", "hd-dvd")] // unknown format falls back to the plain slug
    [InlineData(null, "")]
    public void FormatCodeAbbreviatesKnownFormats(string? input, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.FormatCode(input));

    [Theory]
    [InlineData("4K UHD", 1, "4k")]        // first disc of a format: bare token
    [InlineData("Blu-ray", 1, "blu-ray")]
    [InlineData("Blu-ray", 2, "blu-ray-2")] // further discs of the same format: -2, -3, …
    [InlineData("DVD", 3, "dvd-3")]
    public void BuildDiscSlugFollowsConvention(string format, int ordinalWithinFormat, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.BuildDiscSlug(format, ordinalWithinFormat));

    [Theory]
    [InlineData(2010, "Blu-ray", "2010-blu-ray")]   // year-format, no country code
    [InlineData(2016, "4K UHD", "2016-4k")]
    [InlineData(2012, "DVD", "2012-dvd")]
    [InlineData(null, "Blu-ray", "blu-ray")]        // no year -> bare-format fallback
    public void BuildReleaseSlugFollowsConvention(int? year, string format, string expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.BuildReleaseSlug(year, format));

    [Fact]
    public void ReleaseSlugYearPrefersReleaseDateOverFilmYear()
    {
        // A 1982 film reissued as a 2016 Blu-ray: the slug year is the edition's release date, not the film.
        var release = new Release { Year = 1982, ReleaseDate = "2016-11-01" };
        Assert.Equal(2016, ContributionPlanBuilder.ReleaseSlugYear(release));
    }

    [Fact]
    public void ReleaseSlugYearFallsBackToFilmYearWithoutReleaseDate()
    {
        var release = new Release { Year = 1982, ReleaseDate = null };
        Assert.Equal(1982, ContributionPlanBuilder.ReleaseSlugYear(release));
    }

    [Fact]
    public void BuildFromReleaseDefaultsSlugFromReleaseDateYear()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, Format = "Blu-ray", ContentHash = "H",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Blade Runner", Type = "MainMovie", Included = true }],
        };
        // Film year 1982, released on Blu-ray in 2016, no explicit slug -> default uses the release-date year.
        var release = new Release
        {
            MediaTitle = "Blade Runner", Year = 1982, ReleaseDate = "2016-09-01", ReleaseSlug = null, Discs = [disc],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        Assert.Equal("2016-blu-ray", plan.ReleaseSlug);
    }

    // ---- Suggested release title (and the slug that follows it) -----------------------------

    private static ReleaseDisc FormatDisc(int number, string? format, int? season = null) => new()
    {
        DiscNumber = number, Format = format, ContentHash = $"H{number}",
        Titles = [new ReleaseTitle { Index = 0, DiscDbName = "x", Type = season is null ? "MainMovie" : "Episode", Included = true, Season = season, Episode = season is null ? null : number }],
    };

    [Theory]
    [InlineData(new[] { "Blu-ray" }, "Blu-ray", "2010-blu-ray")]
    [InlineData(new[] { "DVD" }, "DVD", "2010-dvd")]
    [InlineData(new[] { "Blu-ray", "DVD" }, "Blu-ray + DVD", "2010-blu-ray-dvd")]
    [InlineData(new[] { "DVD", "Blu-ray", "4K UHD" }, "4K UHD + Blu-ray + DVD", "2010-4k-blu-ray-dvd")] // best format first
    [InlineData(new[] { "Blu-ray", "Blu-ray", "DVD" }, "Blu-ray + DVD", "2010-blu-ray-dvd")]               // each format once
    public void DefaultReleaseTitleAndSlugListTheSetsFormats(string[] formats, string title, string slug)
    {
        var release = new Release
        {
            MediaTitle = "Shrek Forever After", Year = 2010, MediaType = "Movie",
            Discs = [.. formats.Select((f, i) => FormatDisc(i + 1, f))],
        };

        Assert.Equal(title, ContributionPlanBuilder.DefaultReleaseTitle(release));
        Assert.Equal(slug, ContributionPlanBuilder.DefaultReleaseSlug(release));
    }

    [Fact]
    public void DefaultReleaseTitlePrefixesTheSeasonOfAOneSeasonTvSet()
    {
        var release = new Release
        {
            MediaTitle = "Lie to Me", Year = 2009, ReleaseDate = "2009-08-25", MediaType = "Series",
            Discs = [FormatDisc(1, "DVD", season: 1), FormatDisc(2, "DVD", season: 1)],
        };

        Assert.Equal("Season 1 DVD", ContributionPlanBuilder.DefaultReleaseTitle(release));
        Assert.Equal("2009-season-1-dvd", ContributionPlanBuilder.DefaultReleaseSlug(release));
    }

    [Fact]
    public void DefaultReleaseTitleLeavesOutTheSeasonWhenDiscsSpanSeveral()
    {
        var release = new Release
        {
            MediaTitle = "Smallville", Year = 2001, MediaType = "Series",
            Discs = [FormatDisc(1, "DVD", season: 1), FormatDisc(2, "DVD", season: 2)],
        };

        Assert.Equal("DVD", ContributionPlanBuilder.DefaultReleaseTitle(release));
        Assert.Equal("2001-dvd", ContributionPlanBuilder.DefaultReleaseSlug(release));
    }

    [Fact]
    public void DefaultReleaseTitleIsNullWithoutAnyFormatAndSlugIsBareYear()
    {
        var release = new Release { MediaTitle = "X", Year = 2010, Discs = [FormatDisc(1, null)] };

        Assert.Null(ContributionPlanBuilder.DefaultReleaseTitle(release));
        Assert.Equal("2010", ContributionPlanBuilder.DefaultReleaseSlug(release));
    }

    [Fact]
    public void BuildFromReleaseSubmitsTheSuggestedTitleAndSlugWhenBlank()
    {
        var bluray = FormatDisc(1, "Blu-ray");
        var dvd = FormatDisc(2, "DVD");
        var release = new Release { MediaTitle = "Shrek Forever After", Year = 2010, ReleaseDate = "2010-12-07", Discs = [bluray, dvd] };

        // Every disc carries the release-level title and slug, not one built from its own format.
        foreach (var disc in release.Discs)
        {
            var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);
            Assert.Equal("Blu-ray + DVD", plan.ReleaseTitle);
            Assert.Equal("2010-blu-ray-dvd", plan.ReleaseSlug);
        }
    }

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
        var release = SampleReleaseWith(disc); // film year 2012, release date 2016-11-01
        release.ReleaseSlug = null;
        release.MediaType = "Movie";

        var plan = ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl);

        // Slug year is the release date's year (2016 edition), not the film year (2012).
        Assert.Equal("2016-blu-ray", plan.ReleaseSlug); // year + full-word format, no country
        Assert.Equal("blu-ray", plan.DiscSlug);         // first (only) Blu-ray disc: bare token
    }

    [Theory]
    [InlineData(null, true)]                     // blank = "use the default", never warns
    [InlineData("  ", true)]
    [InlineData("2016-blu-ray", true)]           // the catalogue's dominant form
    [InlineData("2020-4k", true)]
    [InlineData("2019-criterion-blu-ray", true)] // edition between year and format
    [InlineData("2022-4k-steelbook", true)]      // format need not be last
    [InlineData("2010-bd-uk", true)]             // legacy #59 form still recognized
    [InlineData("blu-ray", false)]               // no leading year
    [InlineData("2010-10th-anniversary-edition", false)] // no format token
    [InlineData("dune-part-two-4k", false)]      // no leading year
    public void IsConventionReleaseSlugWarnsOnUnconventionalShapes(string? slug, bool expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.IsConventionReleaseSlug(slug));

    [Theory]
    [InlineData(null, true)]
    [InlineData("blu-ray", true)]       // the catalogue's dominant form
    [InlineData("blu-ray-2", true)]     // further disc of the same format
    [InlineData("4k", true)]
    [InlineData("dvd", true)]
    [InlineData("bd", true)]            // legacy short code still recognized
    [InlineData("bd-s01d01", true)]     // legacy #59 TV form
    [InlineData("BD-S01D01", true)]     // and case-insensitively
    [InlineData("bd-d02", true)]
    [InlineData("bd-s1d1", false)]      // #59 form zero-pads
    [InlineData("disc-1", true)]        // TV: a season set's disc
    [InlineData("s01d01", true)]        // TV: a set spanning seasons
    [InlineData("smallville-1", false)]
    public void IsConventionDiscSlugWarnsOnUnconventionalShapes(string? slug, bool expected) =>
        Assert.Equal(expected, ContributionPlanBuilder.IsConventionDiscSlug(slug));

    [Fact]
    public void DiscSlugIsFormatBasedForMoviesAndPlaceBasedForTv()
    {
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "Blu-ray", Slug = "", DiscName = "SHOW SEASON 1 DISC 3",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Pilot", Included = true, Season = 1 }],
        };
        var release = SampleReleaseWith(disc);

        // A movie disc goes by format. A TV disc goes by its place in the set, as most of the catalogue's TV
        // discs do (a 2026-10 sample of 85: 74 by disc number - disc-1, s01d01, season-1-disc-1 - 11 by format).
        release.MediaType = "Movie";
        Assert.Equal("blu-ray", ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl).DiscSlug);
        release.MediaType = "Series";
        Assert.Equal("disc-3", ContributionPlanBuilder.BuildFromRelease(release, disc, BaseUrl).DiscSlug);
    }

    [Fact]
    public void DiscSlugNumbersFurtherDiscsOfTheSameFormat()
    {
        var bd1 = new ReleaseDisc { DiscNumber = 1, ContentHash = "A", Format = "Blu-ray", Slug = "" };
        var bd2 = new ReleaseDisc { DiscNumber = 2, ContentHash = "B", Format = "Blu-ray", Slug = "" };
        var uhd = new ReleaseDisc { DiscNumber = 3, ContentHash = "C", Format = "4K UHD", Slug = "" };
        var release = SampleReleaseWith(bd1);
        release.Discs = [bd1, bd2, uhd];

        Assert.Equal("blu-ray", ContributionPlanBuilder.BuildFromRelease(release, bd1, BaseUrl).DiscSlug);
        Assert.Equal("blu-ray-2", ContributionPlanBuilder.BuildFromRelease(release, bd2, BaseUrl).DiscSlug);
        Assert.Equal("4k", ContributionPlanBuilder.BuildFromRelease(release, uhd, BaseUrl).DiscSlug); // own format stays bare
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
        // Older builds stored Slugify(format) ("4k-uhd") on every disc; that's not user input, so the
        // convention default ("4k") wins over it.
        var disc = new ReleaseDisc
        {
            DiscNumber = 1, ContentHash = "X", Format = "4K UHD", Slug = "4k-uhd",
            Titles = [new ReleaseTitle { Index = 0, DiscDbName = "Feature", Included = true }],
        };

        var plan = ContributionPlanBuilder.BuildFromRelease(SampleReleaseWith(disc), disc, BaseUrl);

        Assert.Equal("4k", plan.DiscSlug);
    }
}
