using Riparr.Core.Models;
using Riparr.Infrastructure.Jobs;

namespace Riparr.Tests;

// RipJobFactory: selected-title -> RipJobTitle mapping, including user destination-name overrides.
public class RipJobFactoryTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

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
    public void CarriesAuthoritativeReleaseContextThrough()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));
        var ctx = new RipJobContext(
            ReleaseId: Guid.NewGuid(), ReleaseKey: "Movie (2020)", ReleaseTitle: "Movie (2020)",
            DiscNumber: 2, DiscCount: 3, Identified: true);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.Equal(ctx.ReleaseId, job.ReleaseId);
        Assert.Equal("Movie (2020)", job.ReleaseKey);
        Assert.Equal("Movie (2020)", job.ReleaseTitle);
        Assert.Equal(2, job.DiscNumber);
        // Regression guard: the authoritative catalogue count is carried through, NOT clobbered down to
        // "discs ripped so far" (the old _sessionDiscNumber override bug for matched multi-disc sets).
        Assert.Equal(3, job.DiscCount);
        Assert.True(job.Identified);
    }

    [Fact]
    public void CarriesSelectionRuleAndTrackSummaryPerTitle()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"), Title(1, "Extra"));

        var job = RipJobFactory.Create(
            scan, 0, [0, 1], _base,
            selectionRules: new Dictionary<int, string?> { [0] = "-sel:all,+sel:video", [1] = null },
            trackSummaries: new Dictionary<int, string> { [0] = "Audio: TrueHD 7.1 eng — Subs: none" });

        var t0 = job.Titles.Single(t => t.TitleIndex == 0);
        var t1 = job.Titles.Single(t => t.TitleIndex == 1);
        Assert.Equal("-sel:all,+sel:video", t0.SelectionRule);
        Assert.Equal("Audio: TrueHD 7.1 eng — Subs: none", t0.TrackSummary);
        Assert.Null(t1.SelectionRule);
        Assert.Equal("", t1.TrackSummary);
    }

    [Fact]
    public void DefaultsToStandaloneSingleDiscWhenNoContext()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base);

        Assert.Null(job.DiscNumber);
        Assert.Equal(1, job.DiscCount);
        Assert.Equal("Movie (2020)", job.ReleaseKey); // falls back to scan.MediaFolder
    }

    [Fact]
    public void TrackBSharedFolderOverrideRedirectsOutput()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));
        var ctx = new RipJobContext(MediaFolderOverride: "My Box Set", DiscNumber: 2, DiscCount: 2);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.Contains("My Box Set", job.OutputDirectory);
    }

    [Fact]
    public void IdentifyModeUsesTitle_NumberLeadingFilename()
    {
        var scan = ScanWith(Title(5, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [5], _base, context: new RipJobContext(IdentifyMode: true));

        // Filename must start with "title05" so the watched file maps back to MakeMKV title 5.
        Assert.StartsWith("title05", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void IdentifyModeUsesCallerProvidedRootAsIs()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: new RipJobContext(IdentifyMode: true));

        // Staging isolation is the caller's job now (it routes identify rips to the identify root);
        // the factory must not inject its own _identify prefix on top.
        Assert.Equal(Path.Combine(_base, "Movie (2020)"), job.OutputDirectory);
    }

    [Fact]
    public void CarriesTitleDurationAndSizeThrough()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base);

        // The rip status UI shows what's being ripped — length + size must survive into the job title.
        Assert.Equal("1:00:00", job.Titles[0].Duration);
        Assert.Equal("1 GB", job.Titles[0].DisplaySize);
    }

    [Fact]
    public void UnmatchedMultiDiscSetGetsPerDiscSubfolder()
    {
        var scan = ScanWith(Title(0, null));
        var ctx = new RipJobContext(MediaFolderOverride: "My Box Set", DiscNumber: 2, DiscCount: 2, Identified: false);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        // Generic Title_NN names repeat per disc, so each disc needs its own subfolder (the old
        // "Title_00 (2).mkv" collision).
        Assert.EndsWith(Path.Combine("My Box Set", "Disc 02"), job.OutputDirectory);
    }

    [Fact]
    public void MatchedMultiDiscSetKeepsFlatLibraryLayout()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));
        var ctx = new RipJobContext(DiscNumber: 2, DiscCount: 3, Identified: true);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        // Track A template filenames are unique — nesting would break the Plex/Jellyfin layout.
        Assert.DoesNotContain("Disc 02", job.OutputDirectory);
    }

    [Fact]
    public void UnmatchedSingleDiscStaysFlat()
    {
        var scan = ScanWith(Title(0, null));
        var ctx = new RipJobContext(DiscNumber: 1, DiscCount: 1, Identified: false);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.DoesNotContain("Disc 01", job.OutputDirectory);
    }

    [Fact]
    public void IdentifyModeMultiDiscGetsPerDiscSubfolder()
    {
        var scan = ScanWith(Title(0, null));
        var ctx = new RipJobContext(MediaFolderOverride: "My Box Set", DiscNumber: 2, DiscCount: 2, IdentifyMode: true);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.EndsWith(Path.Combine("My Box Set", "Disc 02"), job.OutputDirectory);
    }

    [Fact]
    public void IdentifiedBoxsetRipsToLibraryRoot()
    {
        // Box-set titles carry their own "Movie (Year)" folder, so the job's output directory must
        // be the library root — no set-level folder in between — and the filename leads with it.
        var scan = ScanWith(Title(0, "Daddy's Home (2015)") with { MovieFolder = "Daddy's Home (2015)" })
            with { IsBoxset = true };
        var ctx = new RipJobContext(DiscNumber: 1, DiscCount: 2, Identified: true);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.Equal(_base, job.OutputDirectory);
        Assert.Equal("Daddy's Home (2015)/Daddy's Home (2015)", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void BoxsetSplitOptOutKeepsSharedFolder()
    {
        // The Review checkbox unchecked → one shared folder, bare filenames (normal release shape).
        var scan = ScanWith(Title(0, "Daddy's Home (2015)") with { MovieFolder = "Daddy's Home (2015)" })
            with { IsBoxset = true };
        var ctx = new RipJobContext(DiscNumber: 1, DiscCount: 2, Identified: true, SplitBoxset: false);

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: ctx);

        Assert.Equal(Path.Combine(_base, "Movie (2020)"), job.OutputDirectory);
        Assert.Equal("Daddy's Home (2015)", job.Titles[0].OutputFileName);
    }

    [Fact]
    public void UnidentifiedBoxsetScanStillUsesMediaFolder()
    {
        // IsBoxset only reroutes identified (Track A) rips; identify-mode staging keeps its folder.
        var scan = ScanWith(Title(0, null)) with { IsBoxset = true };

        var job = RipJobFactory.Create(scan, 0, [0], _base, context: new RipJobContext(IdentifyMode: true));

        Assert.Equal(Path.Combine(_base, "Movie (2020)"), job.OutputDirectory);
    }

    [Fact]
    public void IdentifyModeIgnoresNameOverrides()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));
        var overrides = new Dictionary<int, string> { [0] = "My Custom Name" };

        // Name overrides must NOT apply in identify mode — the title number is the only safe handle.
        var job = RipJobFactory.Create(scan, 0, [0], _base, overrides, new RipJobContext(IdentifyMode: true));

        Assert.StartsWith("title00", job.Titles[0].OutputFileName);
        Assert.DoesNotContain("My Custom Name", job.Titles[0].OutputFileName);
    }

    // A user-typed name with ".." segments must not climb out of the output folder.
    [Fact]
    public void OverrideCannotEscapeOutputFolder()
    {
        var scan = ScanWith(Title(0, "Movie (2020)"));

        var job = RipJobFactory.Create(scan, 0, [0], _base, new Dictionary<int, string> { [0] = "../../evil" });

        Assert.DoesNotContain("..", job.Titles[0].OutputFileName.Split('/'));
        var target = Path.GetFullPath(Path.Combine(job.OutputDirectory, job.Titles[0].OutputFileName + ".mkv"));
        Assert.StartsWith(Path.GetFullPath(job.OutputDirectory), target);
    }

    [Theory]
    [InlineData("..", "__")]
    [InlineData(".", "_")]
    [InlineData(" .. ", " __ ")]
    [InlineData("S.W.A.T.", "S.W.A.T.")]
    [InlineData("Movie (2020)", "Movie (2020)")]
    public void SanitizePathSegmentNeutralizesDotSegments(string input, string expected) =>
        Assert.Equal(expected, Riparr.Core.Naming.FileNameSanitizer.SanitizePathSegment(input));
}
