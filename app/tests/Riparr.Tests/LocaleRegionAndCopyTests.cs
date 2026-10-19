using Riparr.Core.Configuration;
using Riparr.Core.Contribution;
using Riparr.Core.Evidence;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Io;
using Riparr.Infrastructure.Promotion;

namespace Riparr.Tests;

// A contribution's locale/region (release value → DVD region from VIDEO_TS.IFO → Settings default), and the
// promote copy's byte progress.
public class LocaleRegionAndCopyTests
{
    // ---- DVD region mask ----------------------------------------------------------------------

    private static byte[] VmgWithMask(byte mask)
    {
        var vmg = new byte[0x100];
        vmg[0x23] = mask;
        return vmg;
    }

    [Theory]
    [InlineData(0b1111_1110, "1")]          // plays in region 1 only
    [InlineData(0b1111_0101, "2,4")]        // regions 2 and 4
    [InlineData(0b0000_0000, "Region free")] // every region
    [InlineData(0b1100_0000, "Region free")] // 1-6 (7 and 8 masked off, as many "region 0" discs are)
    [InlineData(0b1111_1111, null)]         // plays nowhere: no code
    public void DvdRegionMaskBecomesTheDiscDbRegionCode(byte mask, string? expected)
    {
        var regions = DvdNavigationReader.ReadRegions(VmgWithMask(mask));
        Assert.Equal(expected, new DvdHints([], [], regions).RegionCode);
    }

    [Fact]
    public void TruncatedVmgHasNoRegion() => Assert.Null(DvdNavigationReader.ReadRegions(new byte[0x20]));

    // ---- Resolution ---------------------------------------------------------------------------

private static Release ReleaseWith(string? upc = null, params DvdHints[] dvds) => new()
    {
        MediaTitle = "Heat",
        Upc = upc,
        Discs = dvds.Length == 0
            ? [new ReleaseDisc { DiscNumber = 1, Format = "Blu-ray" }]
            : [.. dvds.Select((h, i) => new ReleaseDisc { DiscNumber = i + 1, Format = "DVD", Hints = new DiscHints(Dvd: h) })],
    };

    private static DvdHints Dvd(int[]? regions = null, string[]? countries = null) => new([], [], regions, countries);

    // UPCs with valid check digits: a US one (883929… is Warner US) and a UK one (5051892… is Warner UK).
    private const string UsUpc = "883929548873";
    private const string UkUpc = "5051892123457";

    [Fact]
    public void ReleaseValuesWin()
    {
        var release = ReleaseWith(UkUpc, Dvd([2], ["GB"]));
        release.Locale = "de-de";
        release.RegionCode = "B";
        Assert.Equal("de-de", ContributionPlanBuilder.ResolveLocale(release));
        Assert.Equal("B", ContributionPlanBuilder.ResolveRegionCode(release));
    }

    [Fact]
    public void TheDvdBeatsTheUpc()
    {
        var release = ReleaseWith(UsUpc, Dvd([2], ["GB"]));
        Assert.Equal(new DerivedValue("2", "the DVD"), ContributionPlanBuilder.DerivedRegionCode(release));
        Assert.Equal(new DerivedValue("en-gb", "the DVD's ratings (the UK)"), ContributionPlanBuilder.DerivedLocale(release));
    }

    [Fact]
    public void ADvdRatedForSeveralCountriesSaysNothingAboutTheLocale()
    {
        var release = ReleaseWith(null, Dvd([1], ["US", "CA"]));
        Assert.Null(ContributionPlanBuilder.DerivedLocale(release));
        Assert.Equal("1", ContributionPlanBuilder.ResolveRegionCode(release));
    }

    [Fact]
    public void ABluRayFallsBackToTheUpcsCountry()
    {
        var us = ReleaseWith(UsUpc);
        Assert.Equal(("en-us", "1"), (ContributionPlanBuilder.ResolveLocale(us), ContributionPlanBuilder.ResolveRegionCode(us)));
        Assert.Equal("the UPC (the US)", ContributionPlanBuilder.DerivedLocale(us)!.Source);

        var uk = ReleaseWith(UkUpc);
        Assert.Equal(("en-gb", "2"), (ContributionPlanBuilder.ResolveLocale(uk), ContributionPlanBuilder.ResolveRegionCode(uk)));
    }

    [Fact]
    public void NothingToGoOnLeavesBothBlank()
    {
        var release = ReleaseWith(null);
        Assert.Equal((null, null), (ContributionPlanBuilder.ResolveLocale(release), ContributionPlanBuilder.ResolveRegionCode(release)));
        // A mistyped UPC (bad check digit) names no country rather than the wrong one.
        var typo = ReleaseWith("5051892123456");
        Assert.Null(ContributionPlanBuilder.ResolveLocale(typo));
    }

    [Fact]
    public void PlansCarryTheResolvedValues()
    {
        var release = ReleaseWith(UkUpc, Dvd([2]));
        var plan = ContributionPlanBuilder.BuildFromRelease(release, release.Discs[0], "https://thediscdb.com");
        Assert.Equal(("en-gb", "2"), (plan.Locale, plan.RegionCode));
        var boxset = ContributionPlanBuilder.BuildBoxsetPlan(release);
        Assert.Equal(("en-gb", "2"), (boxset.Locale, boxset.RegionCode));
    }

    [Theory]
    [InlineData("883929548873", "US")]   // 12-digit UPC-A
    [InlineData("0883929548873", "US")]  // the same as EAN-13
    [InlineData("5051892123457", "GB")]
    [InlineData("4010232123459", "DE")]
    [InlineData("5412345678908", "BE")]  // Belgium: region, but no single locale
    public void UpcPrefixesNameTheirCountry(string upc, string country) =>
        Assert.Equal(country, ReleaseMarkets.ForUpc(upc)?.Country);

    [Fact]
    public void AMultilingualCountryGivesARegionButNoLocale()
    {
        var release = ReleaseWith("5412345678908");
        Assert.Null(ContributionPlanBuilder.ResolveLocale(release));
        Assert.Equal("2", ContributionPlanBuilder.ResolveRegionCode(release));
    }

    [Fact]
    public void DvdRatingCountriesAreReadFromTheVmg()
    {
        var vmg = new byte[0x1000];
        vmg[0xCF] = 1;                          // PTL_MAIT at sector 1 (offset 0x800)
        vmg[0x801] = 2;                         // two countries
        "US"u8.CopyTo(vmg.AsSpan(0x808));
        "CA"u8.CopyTo(vmg.AsSpan(0x810));
        Assert.Equal(["US", "CA"], DvdNavigationReader.ReadRatingCountries(vmg));
        Assert.Null(DvdNavigationReader.ReadRatingCountries(new byte[0x1000])); // no table
    }

    [Fact]
    public void ChoicesMatchListedValuesWhateverTheirCase()
    {
        Assert.Equal("en-us", ReleaseRegionChoices.Find(ReleaseRegionChoices.Locales, "en-US")?.Value);
        Assert.Equal("Region free", ReleaseRegionChoices.Find(ReleaseRegionChoices.RegionCodes, " region free ")?.Value);
        // Not listed: the dropdown shows these under "Other…".
        Assert.Null(ReleaseRegionChoices.Find(ReleaseRegionChoices.RegionCodes, "A,B,C"));
        Assert.Null(ReleaseRegionChoices.Find(ReleaseRegionChoices.Locales, ""));
    }

    // ---- Copy progress ------------------------------------------------------------------------

    [Fact]
    public void CrossVolumeMoveCopiesInBlocksAndReportsBytes()
    {
        var dir = Directory.CreateTempSubdirectory("riparr-copy-");
        try
        {
            var source = Path.Combine(dir.FullName, "src.mkv");
            var bytes = new byte[9 * 1024 * 1024 + 123]; // more than two 4 MiB blocks
            new Random(7).NextBytes(bytes);
            File.WriteAllBytes(source, bytes);
            var destination = Path.Combine(dir.FullName, "out", "Heat (1995).mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var reports = new List<long>();

            var copied = ProgressFileMover.Move(source, destination, sameVolume: false, reports.Add, sourceDeleteFailed: null);

            Assert.True(copied);
            Assert.False(File.Exists(source));
            Assert.False(File.Exists(destination + ProgressFileMover.PartialSuffix));
            Assert.Equal(bytes, File.ReadAllBytes(destination));
            Assert.True(reports.Count >= 3);
            Assert.Equal(bytes.Length, reports[^1]);
            Assert.Equal(reports.OrderBy(x => x), reports); // only ever grows
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void SameVolumeMoveIsARename()
    {
        var dir = Directory.CreateTempSubdirectory("riparr-copy-");
        try
        {
            var source = Path.Combine(dir.FullName, "src.mkv");
            File.WriteAllBytes(source, [1, 2, 3]);
            var destination = Path.Combine(dir.FullName, "dst.mkv");
            var reports = new List<long>();

            Assert.False(ProgressFileMover.Move(source, destination, sameVolume: true, reports.Add, sourceDeleteFailed: null));
            Assert.Empty(reports);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(destination));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProgressPercentAndEtaComeFromBytes()
    {
        var p = new PromotionProgress(2, 3, "x.mkv", BytesDone: 25, BytesTotal: 100, BytesPerSecond: 5);
        Assert.Equal((25, 15), (p.Percent, p.EtaSeconds));
        // No sizes: by files; no rate: no ETA.
        var byFiles = new PromotionProgress(2, 4, "x.mkv");
        Assert.Equal((25, (int?)null), (byFiles.Percent, byFiles.EtaSeconds));
    }
}
