using Ripper.Core.Models;
using Ripper.Infrastructure.Jobs;

namespace Ripper.Tests;

// RipJobFactory: selected-title -> RipJobTitle mapping, including user destination-name overrides.
public class RipJobFactoryTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "ripper-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch { /* best effort */ }
    }

    private static ScanResult ScanWith(params ScanTitle[] titles) => ScanWith(0, 1, titles);

    private static ScanResult ScanWith(int? matchedDiscIndex, int discCount, params ScanTitle[] titles) => new(
        DiscName: "DISC",
        Source: ReleaseSource.DiscDb,
        MediaTitle: "Movie",
        Year: 2020,
        ReleaseFullTitle: "Movie (2020)",
        CoverUrl: null,
        MatchedDiscIndex: matchedDiscIndex,
        DiscCount: discCount,
        MediaFolder: "Movie (2020)",
        Titles: titles,
        Messages: [],
        DiscInfo: new DiscInfo(),
        RawMakeMkvOutput: "");

    private static ScanTitle Title(int index, string? resolved) => new(
        LocalIndex: index, Duration: "1:00:00", DisplaySize: "1 GB", Size: 1,
        ResolvedName: resolved, DiscDbName: null, ItemType: null, MatchTier: null,
        IsMapped: resolved is not null, SuggestedKeep: true, SourceFile: $"{index}.mpls");

    [Fact]
    public void UsesTemplateNameWhenNoOverride()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base);

        Assert.Equal("Movie (2020)", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void OverrideReplacesTemplateName()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base, new Dictionary<int, string> { [0] = "My Custom Name" });

        Assert.Equal("My Custom Name", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void OverrideKeepsSubfolderButSanitizesIllegalChars()
    {
        var scan = ScanWith(Title(0, "Season 01/Show - S01E01"));

        var job = RipJobFactory.Create(scan, 0, [0], _base,
            new Dictionary<int, string> { [0] = "Season 02/Ep: Two?" });

        // '/' separator preserved, illegal chars -> underscore.
        Assert.Equal("Season 02/Ep_ Two_", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void BlankOverrideFallsBackToTemplate()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base, new Dictionary<int, string> { [0] = "   " });

        Assert.Equal("Movie (2020)", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void CarriesMultiDiscReleaseContextWithOneBasedDiscNumber()
    {
        // Disc 2 of a 3-disc set: MatchedDiscIndex is 0-based, so DiscNumber should be 2.
        var scan = ScanWith(matchedDiscIndex: 1, discCount: 3, Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base);

        Assert.Equal("Movie (2020)", job.ReleaseKey);   // == MediaFolder
        Assert.Equal("Movie (2020)", job.ReleaseTitle);
        Assert.Equal(2, job.DiscNumber);
        Assert.Equal(3, job.DiscCount);
    }

    [Fact]
    public void LeavesDiscNumberNullWhenNoDiscMatched()
    {
        var scan = ScanWith(matchedDiscIndex: null, discCount: 2, Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base);

        Assert.Null(job.DiscNumber);
        Assert.Equal(2, job.DiscCount);
    }
}
