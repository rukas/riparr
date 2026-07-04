using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Infrastructure.Mock;

namespace Riparr.Tests;

public class MockModeServiceTests
{
    [Fact]
    public async Task DriveServiceListsFixtureDrives()
    {
        var provider = MockTestHelpers.DefaultProvider();
        var svc = new MockDriveService(provider);

        var drives = await svc.ListDrivesAsync();

        Assert.Equal(2, drives.Count);
        Assert.Equal(0, drives[0].Index);
        Assert.Equal(1, drives[1].Index);
    }

    [Fact]
    public async Task DriveServiceStructureHashesToStampedDiscHash()
    {
        var (provider, _) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        var svc = new MockDriveService(provider);

        var structure = await svc.ReadDiscStructureAsync(0);

        Assert.NotNull(structure);
        var hash = DiscContentHasher.ComputeHash(structure!.Files);
        Assert.Equal(provider.Fixture.DiscDbMatch!.Release!.Discs[0].ContentHash, hash);
    }

    [Fact]
    public async Task MakeMkvScanReturnsFixtureTitles()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        var client = new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options));

        Assert.True(await client.IsAvailableAsync());
        var scan = await client.ScanDiscAsync(0, 20);

        Assert.Equal("TEST_DISC", scan.DiscInfo.Name);
        Assert.Equal(2, scan.DiscInfo.Titles.Count);
        Assert.Equal("1:30:00", scan.DiscInfo.Titles[0].Duration);
        Assert.False(string.IsNullOrEmpty(scan.RawOutput));
    }

    [Fact]
    public async Task MakeMkvScanFiltersByMinLength()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        var client = new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options));

        // The 5-minute (300s) extra is dropped when min length is 600s; the 90-minute feature stays.
        var scan = await client.ScanDiscAsync(0, 600);

        Assert.Single(scan.DiscInfo.Titles);
        Assert.Equal(0, scan.DiscInfo.Titles[0].Index);
    }

    [Fact]
    public async Task MakeMkvRipStreamsToCompletionAndWritesMkv()
    {
        var (provider, options) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());
        var client = new MockMakeMkvClient(provider, TestOptionsMonitor.Of(options));
        var outDir = Path.Combine(Path.GetTempPath(), "Riparr-mock-tests", Guid.NewGuid().ToString("N"));

        RipProgress? last = null;
        await foreach (var p in client.RipTitleAsync(0, 0, outDir, 20))
            last = p;

        Assert.NotNull(last);
        Assert.Equal(100, last!.OverallPercent);
        Assert.True(Directory.EnumerateFiles(outDir, "*.mkv").Any(), "rip should write a placeholder .mkv");

        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task DiscDbClientReturnsReleaseWhenMatchEnabled()
    {
        var (provider, _) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: true));
        var client = new MockDiscDbClient(provider);

        Assert.NotNull(await client.GetByUpcAsync("111111111111"));
        Assert.NotNull(await client.GetByContentHashAsync("anything"));
        Assert.NotNull(await client.GetByAsinAsync("anything"));
        Assert.Equal("Test Movie", (await client.GetByUpcAsync("x"))!.MediaItem!.Title);
    }

    [Fact]
    public async Task DiscDbClientReturnsNullWhenMatchDisabled()
    {
        var (provider, _) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture(matchEnabled: false));
        var client = new MockDiscDbClient(provider);

        Assert.Null(await client.GetByUpcAsync("111111111111"));
        Assert.Null(await client.GetByContentHashAsync("anything"));
        Assert.Null(await client.GetByAsinAsync("anything"));
    }
}
