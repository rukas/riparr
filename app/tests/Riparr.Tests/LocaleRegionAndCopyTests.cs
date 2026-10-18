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

    private static readonly ContributionDefaults Defaults = new("en-us", "1");

    private static Release ReleaseWith(params string?[] dvdRegions) => new()
    {
        MediaTitle = "Heat",
        Discs = [.. dvdRegions.Select((r, i) => new ReleaseDisc
        {
            DiscNumber = i + 1,
            Format = "DVD",
            Hints = new DiscHints(Dvd: new DvdHints([], [], r is null ? null : r == "free" ? [1, 2, 3, 4, 5, 6] : [int.Parse(r)])),
        })],
    };

    [Fact]
    public void ReleaseValuesWin()
    {
        var release = ReleaseWith("2");
        release.Locale = "de-de";
        release.RegionCode = "B";
        Assert.Equal("de-de", ContributionPlanBuilder.ResolveLocale(release, Defaults));
        Assert.Equal("B", ContributionPlanBuilder.ResolveRegionCode(release, Defaults));
    }

    [Fact]
    public void ADvdsOwnRegionBeatsTheDefault() =>
        Assert.Equal("2", ContributionPlanBuilder.ResolveRegionCode(ReleaseWith("2", "2"), Defaults));

    [Fact]
    public void DvdsThatDisagreeFallBackToTheDefault() =>
        Assert.Equal("1", ContributionPlanBuilder.ResolveRegionCode(ReleaseWith("2", "free"), Defaults));

    [Fact]
    public void NoDvdUsesTheDefaults()
    {
        var release = new Release { MediaTitle = "Heat", Discs = [new ReleaseDisc { DiscNumber = 1, Format = "Blu-ray" }] };
        Assert.Equal("en-us", ContributionPlanBuilder.ResolveLocale(release, Defaults));
        Assert.Equal("1", ContributionPlanBuilder.ResolveRegionCode(release, Defaults));
        Assert.Null(ContributionPlanBuilder.ResolveLocale(release, null));
    }

    [Fact]
    public void BlankSettingsGiveNoDefault()
    {
        var defaults = ContributionDefaults.From(new ContributionOptions { DefaultLocale = " ", DefaultRegionCode = "" });
        Assert.Equal((null, null), (defaults.Locale, defaults.RegionCode));
    }

    [Fact]
    public void PlansCarryTheResolvedValues()
    {
        var release = ReleaseWith("2");
        var plan = ContributionPlanBuilder.BuildFromRelease(release, release.Discs[0], "https://thediscdb.com", Defaults);
        Assert.Equal(("en-us", "2"), (plan.Locale, plan.RegionCode));
        var boxset = ContributionPlanBuilder.BuildBoxsetPlan(release, Defaults);
        Assert.Equal(("en-us", "2"), (boxset.Locale, boxset.RegionCode));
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
