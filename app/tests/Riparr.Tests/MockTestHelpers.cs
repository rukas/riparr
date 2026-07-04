using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Infrastructure.Mock;

namespace Riparr.Tests;

/// <summary>Shared builders for the mock-mode tests: a provider over a temp fixture file + a small sample.</summary>
internal static class MockTestHelpers
{
    /// <summary>Write <paramref name="fixture"/> to a temp file and build a provider + options over it.</summary>
    public static (MockFixtureProvider Provider, RiparrOptions Options) ProviderFor(MockFixture fixture, int ripSeconds = 1)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Riparr-mock-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "mock-disc.json"), JsonSerializer.Serialize(fixture, MockFixtureProvider.JsonOptions));

        var options = new RiparrOptions
        {
            DataPath = dir,
            Mock = new MockOptions { FixturePath = "mock-disc.json", RipSeconds = ripSeconds },
        };
        var provider = new MockFixtureProvider(TestOptionsMonitor.Of(options), NullLogger<MockFixtureProvider>.Instance);
        return (provider, options);
    }

    /// <summary>A provider with a fixture path that doesn't exist, so the built-in default is used.</summary>
    public static MockFixtureProvider DefaultProvider()
    {
        var options = new RiparrOptions
        {
            DataPath = Path.Combine(Path.GetTempPath(), "Riparr-mock-tests"),
            Mock = new MockOptions { FixturePath = Guid.NewGuid().ToString("N") + ".json" },
        };
        return new MockFixtureProvider(TestOptionsMonitor.Of(options), NullLogger<MockFixtureProvider>.Instance);
    }

    /// <summary>A small self-consistent fixture: one drive, a matched release whose disc hash matches the structure.</summary>
    public static MockFixture SampleFixture(bool matchEnabled = true)
    {
        var structure = new List<MockFileFixture>
        {
            new("BDMV/STREAM/00800.m2ts", 10_000_000_000),
            new("BDMV/STREAM/00112.m2ts", 500_000_000),
        };
        var hash = DiscContentHasher.ComputeHash(structure.Select(f => new DiscFile(f.Path, f.Size)));

        var disc = new MockDiscFixture(
            Name: "TEST_DISC",
            Type: "Blu-ray",
            Titles:
            [
                new(0, "1:30:00", "10.0 GB", 10_000_000_000, "00800.m2ts", 12, "1-12"),
                new(1, "0:05:00", "0.5 GB", 500_000_000, "00112.m2ts", 1, "112"),
            ],
            Structure: structure,
            RawOutput: "MSG:1005,0,1,\"MakeMKV (test)\"");

        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            ImageUrl = "http://img/x.jpg",
            MediaItem = new DiscDbMediaItem { Title = "Test Movie", Year = 2024, Type = "Movie" },
            Release = new DiscDbRelease
            {
                Title = "Test Movie",
                FullTitle = "Test Movie (2024)",
                Upc = "111111111111",
                Discs =
                [
                    new DiscDbDisc
                    {
                        Index = 0,
                        ContentHash = hash,
                        Titles =
                        [
                            new DiscDbTitle
                            {
                                Index = 0, Duration = "1:30:00", ItemType = "MainMovie", Description = "Test Movie",
                                HasItem = true, Item = new DiscDbItem { Title = "Test Movie", Type = "Movie" },
                            },
                        ],
                    },
                ],
            },
        };

        return new MockFixture([new(0, "E:", "Mock drive", disc)], matchEnabled, release);
    }
}
