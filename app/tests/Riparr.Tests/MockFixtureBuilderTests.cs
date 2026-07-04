using System.Text.Json;
using Riparr.Core.Models;
using Riparr.Infrastructure.Mock;

namespace Riparr.Tests;

public class MockFixtureBuilderTests
{
    [Fact]
    public void BuildDriveMapsScanFieldsAndRoundTrips()
    {
        var discInfo = new DiscInfo
        {
            Name = "MY_DISC",
            Type = "Blu-ray",
            Titles =
            [
                new LocalTitle { Index = 0, Duration = "2:00:00", DisplaySize = "40 GB", Size = 40_000_000_000, SourceFile = "00800.m2ts", Chapters = 24, SegmentMap = "1-24" },
            ],
        };
        var structure = new List<DiscFile> { new("BDMV/STREAM/00800.m2ts", 40_000_000_000) };

        var drive = MockFixtureBuilder.BuildDrive(2, "G:", "captured", discInfo, structure, "raw-output");

        Assert.Equal(2, drive.Index);
        Assert.Equal("G:", drive.Name);
        Assert.Equal("MY_DISC", drive.Disc.Name);
        Assert.Single(drive.Disc.Titles);
        Assert.Equal("00800.m2ts", drive.Disc.Titles[0].SourceFile);
        Assert.Single(drive.Disc.Structure);
        Assert.Equal("raw-output", drive.Disc.RawOutput);

        // Round-trips through the shared serializer options (compare by field; records compare
        // their List<> members by reference, so whole-record equality won't hold across a copy).
        var json = JsonSerializer.Serialize(drive, MockFixtureProvider.JsonOptions);
        var back = JsonSerializer.Deserialize<MockDriveFixture>(json, MockFixtureProvider.JsonOptions);
        Assert.NotNull(back);
        Assert.Equal(drive.Index, back!.Index);
        Assert.Equal(drive.Disc.Name, back.Disc.Name);
        Assert.Equal(drive.Disc.Titles[0].SourceFile, back.Disc.Titles[0].SourceFile);
        Assert.Equal(drive.Disc.Structure[0].Size, back.Disc.Structure[0].Size);
        Assert.Equal(drive.Disc.RawOutput, back.Disc.RawOutput);
    }

    [Fact]
    public void StampContentHashSetsMatchingDiscOnly()
    {
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            Release = new DiscDbRelease
            {
                Discs =
                [
                    new DiscDbDisc { Index = 0, ContentHash = "OLD0" },
                    new DiscDbDisc { Index = 1, ContentHash = "OLD1" },
                ],
            },
        };

        MockFixtureBuilder.StampContentHash(release, 1, "NEWHASH");

        Assert.Equal("OLD0", release.Release!.Discs[0].ContentHash);
        Assert.Equal("NEWHASH", release.Release!.Discs[1].ContentHash);
    }

    [Fact]
    public void StampContentHashIgnoresEmptyHashAndMissingRelease()
    {
        var release = new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            Release = new DiscDbRelease { Discs = [new DiscDbDisc { Index = 0, ContentHash = "KEEP" }] },
        };

        MockFixtureBuilder.StampContentHash(release, 0, "");      // empty -> no-op
        MockFixtureBuilder.StampContentHash(null, 0, "X");        // no release -> no throw

        Assert.Equal("KEEP", release.Release!.Discs[0].ContentHash);
    }
}
