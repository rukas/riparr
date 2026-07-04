using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Mock;

namespace Riparr.Tests;

public class MockFixtureProviderTests
{
    [Fact]
    public void LoadsFixtureFromFile()
    {
        var (provider, _) = MockTestHelpers.ProviderFor(MockTestHelpers.SampleFixture());

        Assert.Single(provider.Fixture.Drives);
        Assert.Equal("TEST_DISC", provider.Fixture.Drives[0].Disc.Name);
        Assert.True(provider.Fixture.MatchEnabled);
    }

    [Fact]
    public void FallsBackToBuiltInDefaultWhenFileMissing()
    {
        var provider = MockTestHelpers.DefaultProvider();

        // Built-in default is the two-disc movie release with a match.
        Assert.Equal(2, provider.Fixture.Drives.Count);
        Assert.True(provider.Fixture.MatchEnabled);
        Assert.NotNull(provider.Fixture.DiscDbMatch);
    }

    [Fact]
    public void FallsBackToBuiltInDefaultWhenFileInvalid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Riparr-mock-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mock-disc.json"), "this is not json");
        var options = new RiparrOptions
        {
            DataPath = dir,
            Mock = new MockOptions { FixturePath = "mock-disc.json" },
        };

        var provider = new MockFixtureProvider(TestOptionsMonitor.Of(options), NullLogger<MockFixtureProvider>.Instance);

        Assert.Equal(2, provider.Fixture.Drives.Count);
    }

    [Fact]
    public void BuiltInDefaultDiscHashesMatchTheirStructure()
    {
        // The default stamps each DiscDB disc's ContentHash from its structure, so per-disc title
        // mapping (content-hash first) resolves. Verify the two sides agree.
        var fixture = MockTestHelpers.DefaultProvider().Fixture;

        foreach (var d in fixture.Drives)
        {
            var hash = Core.Hashing.DiscContentHasher.ComputeHash(
                d.Disc.Structure.Select(f => new Core.Models.DiscFile(f.Path, f.Size)));
            var dbDisc = fixture.DiscDbMatch!.Release!.Discs.First(x => x.Index == d.Index);
            Assert.Equal(dbDisc.ContentHash, hash);
        }
    }
}
