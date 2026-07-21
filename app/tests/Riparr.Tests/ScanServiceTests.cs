using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// Offline test of the scan orchestration's merge step: every local title becomes a row, DiscDB-mapped
// titles carry a resolved name + are suggested-keep, and unmatched local titles appear as skip.
public class ScanServiceTests
{
    [Fact]
    public async Task MergesMappedAndUnmappedLocalTitles()
    {
        // Local disc: title 0 is the main feature (maps by SourceFile), title 1 has no DiscDB match.
        var discInfo = new DiscInfo
        {
            Name = "WONKA",
            Titles =
            [
                new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "1:39:00", DisplaySize = "18.8 GB", Size = 20_000_000_000 },
                new LocalTitle { Index = 1, SourceFile = "99999.mpls", Duration = "0:00:30", DisplaySize = "19 MB", Size = 19_000_000 },
            ],
        };

        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = new DiscDbMediaItem { Title = "Willy Wonka", Year = 1971, Type = "Movie" },
            Release = new DiscDbRelease
            {
                FullTitle = "Willy Wonka (1971)",
                ImageUrl = "Movie/wonka/cover.jpg",
                Discs =
                [
                    new DiscDbDisc { Index = 0, Titles =
                    [
                        new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "1:39:00", Item = new DiscDbItem { Title = "Willy Wonka", Type = "MainMovie" } },
                    ] },
                ],
            },
            ImageUrl = "https://thediscdb.com/images/Movie/wonka/cover.jpg",
        };

        var service = new ScanService(
            new FakeDrives(),
            new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(release),
            TestOptionsMonitor.Of(new RiparrOptions()));

        var result = await service.ScanAsync(driveIndex: 0, upc: "UPC1");

        Assert.Equal(ReleaseSource.DiscDb, result.Source);
        Assert.Equal("Willy Wonka", result.MediaTitle);
        Assert.Equal(1971, result.Year);
        Assert.Equal(2, result.Titles.Count);

        var main = result.Titles.Single(t => t.LocalIndex == 0);
        Assert.True(main.IsMapped);
        Assert.True(main.SuggestedKeep);
        Assert.Equal("Willy Wonka (1971)", main.ResolvedName);
        Assert.Equal("MainMovie", main.ItemType);
        Assert.Equal("SourceFile", main.MatchTier);

        var extra = result.Titles.Single(t => t.LocalIndex == 1);
        Assert.False(extra.IsMapped);
        Assert.False(extra.SuggestedKeep);
        Assert.Null(extra.ResolvedName);
    }

    [Fact]
    public async Task IdentifiedMatchFlagsExistingLibraryFolder()
    {
        var (discInfo, release) = WonkaFixture();

        // First scan with a throwaway library root to learn the computed media folder name.
        var probe = await new ScanService(
            new FakeDrives(), new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(release), TestOptionsMonitor.Of(new RiparrOptions()))
            .ScanAsync(driveIndex: 0, upc: "UPC1");

        var moviesRoot = Path.Combine(Path.GetTempPath(), "riparr-scan-" + Guid.NewGuid().ToString("N"));
        var expectedFolder = Path.Combine(moviesRoot, probe.MediaFolder);
        Directory.CreateDirectory(expectedFolder);
        try
        {
            var options = new RiparrOptions { Output = { MoviesPath = moviesRoot } };
            var result = await new ScanService(
                new FakeDrives(), new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
                ResolverReturning(release), TestOptionsMonitor.Of(options))
                .ScanAsync(driveIndex: 0, upc: "UPC1");

            Assert.True(result.ExistsInLibrary);
            Assert.Equal(Path.GetFullPath(expectedFolder), result.LibraryFolderPath);
        }
        finally
        {
            Directory.Delete(moviesRoot, recursive: true);
        }
    }

    [Fact]
    public async Task IdentifiedMatchWithoutExistingFolderIsNotFlagged()
    {
        var (discInfo, release) = WonkaFixture();
        var moviesRoot = Path.Combine(Path.GetTempPath(), "riparr-scan-" + Guid.NewGuid().ToString("N"));
        var options = new RiparrOptions { Output = { MoviesPath = moviesRoot } };

        var result = await new ScanService(
            new FakeDrives(), new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(release), TestOptionsMonitor.Of(options))
            .ScanAsync(driveIndex: 0, upc: "UPC1");

        Assert.False(result.ExistsInLibrary);
    }

    [Fact]
    public async Task UnmatchedScanNeverProbesLibrary()
    {
        var discInfo = new DiscInfo
        {
            Name = "",
            Titles = [new LocalTitle { Index = 0, Duration = "1:00:00", Size = 1 }],
        };

        var result = await new ScanService(
            new FakeDrives(), new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(null), TestOptionsMonitor.Of(new RiparrOptions()))
            .ScanAsync(driveIndex: 0, upc: null);

        Assert.False(result.ExistsInLibrary);
        Assert.Null(result.LibraryFolderPath);
    }

    // The Wonka main-feature disc used across the library-probe tests: local title 0 maps by SourceFile.
    private static (DiscInfo, ReleaseResult) WonkaFixture()
    {
        var discInfo = new DiscInfo
        {
            Name = "WONKA",
            Titles =
            [
                new LocalTitle { Index = 0, SourceFile = "00800.mpls", Duration = "1:39:00", DisplaySize = "18.8 GB", Size = 20_000_000_000 },
            ],
        };

        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = new DiscDbMediaItem { Title = "Willy Wonka", Year = 1971, Type = "Movie" },
            Release = new DiscDbRelease
            {
                FullTitle = "Willy Wonka (1971)",
                ImageUrl = "Movie/wonka/cover.jpg",
                Discs =
                [
                    new DiscDbDisc { Index = 0, Titles =
                    [
                        new DiscDbTitle { Index = 0, HasItem = true, ItemType = "MainMovie", SourceFile = "00800.mpls", Duration = "1:39:00", Item = new DiscDbItem { Title = "Willy Wonka", Type = "MainMovie" } },
                    ] },
                ],
            },
            ImageUrl = "https://thediscdb.com/images/Movie/wonka/cover.jpg",
        };

        return (discInfo, release);
    }

    [Fact]
    public async Task UnresolvedReleaseYieldsGenericRows()
    {
        var discInfo = new DiscInfo
        {
            Name = "", // no volume label -> the resolver's label tier also misses
            Titles = [new LocalTitle { Index = 0, Duration = "1:00:00", Size = 1 }],
        };

        var service = new ScanService(
            new FakeDrives(),
            new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(null),
            TestOptionsMonitor.Of(new RiparrOptions()));

        var result = await service.ScanAsync(driveIndex: 0, upc: null);

        Assert.Null(result.Source);
        var row = Assert.Single(result.Titles);
        Assert.False(row.IsMapped);
        Assert.False(row.SuggestedKeep);
    }

    [Fact]
    public async Task UnmatchedDiscFormatComesFromDiscStructure()
    {
        // A DVD whose MakeMKV source files don't end in .vob/.ifo used to fall through the old
        // source-file heuristic and get tagged "Blu-ray" — the physical structure is authoritative.
        var discInfo = new DiscInfo
        {
            Name = "",
            Titles = [new LocalTitle { Index = 0, Duration = "1:00:00", Size = 1, SourceFile = "title00" }],
        };
        var dvd = new DiscStructure(DiscMediaType.Dvd, [new DiscFile("VTS_01_1.VOB", 123)]);

        var service = new ScanService(
            new FakeDrives(dvd),
            new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(null),
            TestOptionsMonitor.Of(new RiparrOptions()));

        var result = await service.ScanAsync(driveIndex: 0, upc: null);

        Assert.Equal("DVD", result.DiscFormat);
    }

    [Fact]
    public async Task UnmatchedDiscWithoutStructureHasNoDetectedFormat()
    {
        var discInfo = new DiscInfo
        {
            Name = "",
            Titles = [new LocalTitle { Index = 0, Duration = "1:00:00", Size = 1 }],
        };

        var service = new ScanService(
            new FakeDrives(),
            new FakeMakeMkv(new MakeMkvScanResult(discInfo, "raw")),
            ResolverReturning(null),
            TestOptionsMonitor.Of(new RiparrOptions()));

        var result = await service.ScanAsync(driveIndex: 0, upc: null);

        // No structure read -> null, so the merger's source-file heuristic stays the last resort.
        Assert.Null(result.DiscFormat);
    }

    private sealed class FakeDrives(DiscStructure? structure = null) : IDriveService
    {
        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpticalDrive>>([new OpticalDrive(0, "D:")]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) =>
            Task.FromResult(structure); // default: no structure -> empty content hash
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeMakeMkv(MakeMkvScanResult result) : IMakeMkvClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default) =>
            Task.FromResult(result);
        public IAsyncEnumerable<RipProgress> RipTitleAsync(int driveIndex, int titleIndex, string outDir, int minLengthSec, string? selectionRule = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    // ReleaseResolver is sealed, so build a real one whose DiscDB fake returns the release by UPC.
    private static ReleaseResolver ResolverReturning(ReleaseResult? release) =>
        new(new NoDiscDb(release), new NoAmazon(), new NoDrives());

    private sealed class NoDiscDb(ReleaseResult? release) : IDiscDbClient
    {
        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) => Task.FromResult(release);
        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) => Task.FromResult<ReleaseResult?>(null);
    }

    private sealed class NoAmazon : IAmazonScraper
    {
        public Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default) => Task.FromResult<AmazonMetadata?>(null);
        public Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default) => Task.FromResult<AmazonMetadata?>(null);
    }

    private sealed class NoDrives : IDriveService
    {
        public Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OpticalDrive>>([]);
        public Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct = default) => Task.FromResult<DiscStructure?>(null);
        public Task EjectAsync(int driveIndex, CancellationToken ct = default) => Task.CompletedTask;
    }
}
