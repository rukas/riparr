using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// ReleaseScanMerger: the pure scan->release merge extracted out of SessionState. Covers the three
// re-scan bugs (naming preserved, identity overwrite, disc number kept) + the carried-release hint check.
public class ReleaseScanMergerTests
{
    private static ScanTitle Title(int index, string? resolved = null, string? discDbName = null,
        string? itemType = null, long size = 1_000, bool suggestedKeep = true) =>
        new(LocalIndex: index, Duration: "1:00:00", DisplaySize: "1 GB", Size: size,
            ResolvedName: resolved, DiscDbName: discDbName, ItemType: itemType, MatchTier: null,
            IsMapped: discDbName is not null, SuggestedKeep: suggestedKeep, SourceFile: $"{index}.mpls");

    private static ScanResult Scan(
        string contentHash, bool identified = false, string? upc = null, string? asin = null,
        string? mediaTitle = null, int discCount = 0, int? matchedDiscIndex = null,
        string? discFormat = null, string? discSlug = null, string? mediaType = null,
        string? tmdbId = null,
        params ScanTitle[] titles)
    {
        var info = new DiscInfo
        {
            Name = "DISC",
            ContentHash = contentHash,
            Titles = titles.Select(t => new LocalTitle
            {
                Index = t.LocalIndex, Duration = t.Duration, Size = t.Size, SegmentMap = "1", Chapters = 5,
            }).ToList(),
        };
        return new ScanResult(
            DiscName: "DISC", Source: identified ? ReleaseSource.DiscDb : ReleaseSource.Label,
            MediaTitle: mediaTitle, Year: null, ReleaseFullTitle: null, CoverUrl: null,
            MatchedDiscIndex: matchedDiscIndex, DiscCount: discCount, MediaFolder: "Folder",
            Titles: titles, Messages: [], DiscInfo: info, RawMakeMkvOutput: "raw",
            Upc: upc, Asin: asin, DiscSlug: discSlug, MediaType: mediaType, TmdbId: tmdbId,
            Identified: identified, DiscFormat: discFormat);
    }

    // Smallville Season 3: disc 1 ripped into a release carrying the box's UPC; disc 2 scanned with the same
    // UPC typed on its drive card.
    private static Release SetWithDisc1(string upc = "085393972127")
    {
        var release = new Release { Upc = upc };
        ReleaseScanMerger.Merge(release, Scan("DISC1", upc: upc, titles: Title(0)));
        return release;
    }

    [Fact]
    public void A_disc_with_the_same_UPC_joins_the_release_being_built()
    {
        Assert.True(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC2", upc: "085393972127", titles: Title(0))));
        Assert.True(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC2", upc: " 085393972127 ", titles: Title(0))));
    }

    [Fact]
    public void Same_UPC_joins_only_a_release_still_being_built()
    {
        var disc2 = Scan("DISC2", upc: "085393972127", titles: Title(0));

        // Promoted already, or one TheDiscDB knows (that has its own discs): not joined automatically.
        var promoted = SetWithDisc1();
        promoted.PromotedAt = DateTimeOffset.UtcNow;
        var identified = SetWithDisc1();
        identified.Identified = true;
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(promoted, disc2));
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(identified, disc2));

        // A disc TheDiscDB identified goes by its own match; a different or missing UPC never joins; a disc the
        // release already has is a re-scan, not another disc.
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC2", identified: true, upc: "085393972127", titles: Title(0))));
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC2", upc: "012345678905", titles: Title(0))));
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC2", titles: Title(0))));
        Assert.False(ReleaseScanMerger.JoinsBySameUpc(SetWithDisc1(), Scan("DISC1", upc: "085393972127", titles: Title(0))));
    }

    [Fact]
    public void UnidentifiedReScanPreservesUserNamingFields()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));

        // Simulate the user naming the title on /contributions after watching.
        var title = release.Discs[0].Titles[0];
        title.DiscDbName = "Director's Cut";
        title.Type = "Trailer";
        title.Season = 2;
        title.Episode = 3;
        title.Included = false;
        title.OutputFileName = "Custom Name";

        // A re-scan of the same disc must not wipe the saved naming.
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));

        var after = release.Discs[0].Titles[0];
        Assert.Equal("Director's Cut", after.DiscDbName);
        Assert.Equal("Trailer", after.Type);
        Assert.Equal(2, after.Season);
        Assert.Equal(3, after.Episode);
        Assert.False(after.Included);
        Assert.Equal("Custom Name", after.OutputFileName);
    }

    [Fact]
    public void IdentifiedReScanKeepsAlreadyRippedTitleIncluded()
    {
        // A disc scanned + ripped: the title was included and produced a rip on disk.
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", identified: true, titles: Title(0, suggestedKeep: true)));
        var ripped = release.Discs[0].Titles[0];
        ripped.Included = true;
        ripped.RipStatus = RipJobStatus.Completed;
        ripped.OutputPath = @"C:\rips\title00.mkv";

        // A fresh identified re-scan whose DiscDB mapping no longer suggests keeping this title must not
        // "un-include" it - otherwise a fully-ripped disc reads back as not-ripped (files still on disk).
        ReleaseScanMerger.Merge(release, Scan("H1", identified: true, titles: Title(0, suggestedKeep: false)));

        var after = release.Discs[0].Titles[0];
        Assert.True(after.Included);
        Assert.Equal(RipJobStatus.Completed, after.RipStatus);
        Assert.Equal(@"C:\rips\title00.mkv", after.OutputPath);
    }

    [Fact]
    public void IdentifiedScanCarriesTmdbIdOntoRelease()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", identified: true, tmdbId: "68734", titles: Title(0)));
        Assert.Equal("68734", release.TmdbId);

        // A later identified scan can correct it; an unidentified one never wipes a known id.
        ReleaseScanMerger.Merge(release, Scan("H1", identified: false, tmdbId: null, titles: Title(0)));
        Assert.Equal("68734", release.TmdbId);
    }

    [Fact]
    public void ApplyRipResultsPersistsTrackSummary_AndReScanPreservesIt()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));

        release.ApplyRipResults("H1", "/out", [new RipJobTitle
        {
            TitleIndex = 0, OutputFileName = "Movie", Status = RipJobStatus.Completed,
            TrackSummary = "Audio: TrueHD 7.1 eng - Subs: eng (forced)",
        }]);
        Assert.Equal("Audio: TrueHD 7.1 eng - Subs: eng (forced)", release.Discs[0].Titles[0].TrackSummary);

        // A re-scan rebuilds the disc's titles - the rip-outcome fields (incl. the track summary) survive.
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("Audio: TrueHD 7.1 eng - Subs: eng (forced)", release.Discs[0].Titles[0].TrackSummary);
    }

    [Fact]
    public void ReScanWithoutDetectedFormatPreservesSavedFormat()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("Blu-ray", release.Discs[0].Format); // no detection -> .mpls source guesses Blu-ray

        // The user corrects the format (e.g. the disc structure wasn't readable, so detection was blind).
        release.Discs[0].Format = "4K UHD";

        // A re-scan that again detects nothing must not stamp the guess back over the correction.
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("4K UHD", release.Discs[0].Format);
    }

    [Fact]
    public void ReScanDetectedFormatOverridesSavedFormat()
    {
        // A DVD scanned by an older build got stored as "Blu-ray" (the old heuristic's wrong guess).
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("Blu-ray", release.Discs[0].Format);

        // A re-scan with a physically detected format (structure probe / index.bdmv version) is
        // definitive for DVD vs Blu-ray vs 4K UHD, so it corrects the stale value.
        ReleaseScanMerger.Merge(release, Scan("H1", discFormat: "DVD", titles: Title(0)));
        Assert.Equal("DVD", release.Discs[0].Format);
        // No auto-slug is stamped anymore - blank means "derive the convention default when contributing".
        Assert.Equal("", release.Discs[0].Slug);
    }

    [Fact]
    public void ReScanPreservesUserEnteredDiscSlug()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        release.Discs[0].Slug = "bd-s01d01"; // user typed the convention slug on /contributions

        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("bd-s01d01", release.Discs[0].Slug);
    }

    [Fact]
    public void ReScanClearsLegacyAutoSlug()
    {
        // Older builds stamped Slugify(format) on every disc; a re-scan normalizes that back to blank
        // so the disc picks up the convention default instead of keeping the bare format slug.
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        release.Discs[0].Slug = "blu-ray";

        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        Assert.Equal("", release.Discs[0].Slug);
    }

    [Fact]
    public void MediaTypeFollowsIdentityRules()
    {
        // Unidentified scan seeds the heuristic guess (first-write-wins).
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", mediaType: "Movie", titles: Title(0)));
        Assert.Equal("Movie", release.MediaType);

        // A later unidentified scan can't overwrite it…
        ReleaseScanMerger.Merge(release, Scan("H1", mediaType: "Series", titles: Title(0)));
        Assert.Equal("Movie", release.MediaType);

        // …but an identified (DiscDB) scan is authoritative.
        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, upc: "123", discCount: 1, mediaType: "Series", titles: Title(0)));
        Assert.Equal("Series", release.MediaType);
    }

    [Fact]
    public void IdentifiedScanCarriesDiscDbDiscSlug()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, upc: "123", discCount: 1, discSlug: "4k",
                titles: Title(0, discDbName: "Feature")));

        Assert.Equal("4k", release.Discs[0].Slug);
    }

    [Fact]
    public void IdentifiedReScanOverwritesIdentitySeededByAnUnidentifiedScan()
    {
        var release = new Release();
        // First an unmatched scan seeds a guessed title.
        ReleaseScanMerger.Merge(release, Scan("H1", mediaTitle: "Wrong Guess", titles: Title(0)));
        Assert.Equal("Wrong Guess", release.MediaTitle);
        Assert.False(release.Identified);

        // A later matched (DiscDB) re-scan corrects the identity - DiscDB is authoritative.
        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, upc: "123", mediaTitle: "Correct Title", discCount: 1,
                titles: Title(0, discDbName: "Feature")));

        Assert.True(release.Identified);
        Assert.Equal("Correct Title", release.MediaTitle);
        Assert.Equal("123", release.Upc);
    }

    [Fact]
    public void ReScanKeepsExistingDiscNumber()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        ReleaseScanMerger.Merge(release, Scan("H2", titles: Title(0)));
        ReleaseScanMerger.Merge(release, Scan("H3", titles: Title(0)));

        // Discs numbered 1,2,3 in insertion order.
        Assert.Equal(2, release.FindDisc("H2")!.DiscNumber);

        // Re-scanning the middle disc must keep #2, not renumber it to max+1 (=4).
        ReleaseScanMerger.Merge(release, Scan("H2", titles: Title(0)));
        Assert.Equal(2, release.FindDisc("H2")!.DiscNumber);
        Assert.Equal(3, release.Discs.Count);
    }

    [Fact]
    public void RecheckModeAppliesCatalogNamesToRippedTitles()
    {
        // Ripped unidentified, user started a draft name on /contributions.
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        var ripped = release.Discs[0].Titles[0];
        ripped.Included = true;
        ripped.OutputFileName = "Staged Name";
        ripped.DiscDbName = "My Draft Guess";
        ripped.RipStatus = RipJobStatus.Completed;
        ripped.OutputPath = @"C:\rips\title00.mkv";

        // The background re-check finds the disc in DiscDB: catalogue naming must land even though
        // the title is ripped (Scan mode would keep the draft), while rip outcomes are preserved.
        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, mediaTitle: "Real Title", discCount: 1,
                titles: Title(0, resolved: "Real Title (2001)", discDbName: "Feature", itemType: "MainMovie")),
            ScanMergeMode.DiscDbRecheck);

        var after = release.Discs[0].Titles[0];
        Assert.True(release.Identified);
        Assert.Equal("Real Title", release.MediaTitle);
        Assert.Equal("Feature", after.DiscDbName);
        Assert.Equal("MainMovie", after.Type);
        Assert.True(after.Included);
        Assert.Equal("Staged Name", after.OutputFileName);
        Assert.Equal(RipJobStatus.Completed, after.RipStatus);
        Assert.Equal(@"C:\rips\title00.mkv", after.OutputPath);
    }

    [Fact]
    public void RecheckModeKeepsPriorNamingWhereCatalogIsSilent()
    {
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        var ripped = release.Discs[0].Titles[0];
        ripped.DiscDbName = "User Named Extra";
        ripped.Type = "Featurette";
        ripped.RipStatus = RipJobStatus.Completed;
        ripped.OutputPath = @"C:\rips\title00.mkv";

        // The catalogue has no name for this title (unmapped) - the user's naming survives the re-check.
        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, discCount: 1, titles: Title(0, discDbName: null)),
            ScanMergeMode.DiscDbRecheck);

        var after = release.Discs[0].Titles[0];
        Assert.Equal("User Named Extra", after.DiscDbName);
        Assert.Equal("Featurette", after.Type);
    }

    [Fact]
    public void ScanModeStillKeepsRippedTitleNamingOnIdentifiedReScan()
    {
        // Guard: the recheck exception must not leak into normal scans - a live identified re-scan of
        // an already-ripped title keeps the prior naming exactly as before.
        var release = new Release();
        ReleaseScanMerger.Merge(release, Scan("H1", titles: Title(0)));
        var ripped = release.Discs[0].Titles[0];
        ripped.DiscDbName = "My Draft Guess";
        ripped.RipStatus = RipJobStatus.Completed;
        ripped.OutputPath = @"C:\rips\title00.mkv";

        ReleaseScanMerger.Merge(release,
            Scan("H1", identified: true, discCount: 1, titles: Title(0, discDbName: "Feature")));

        Assert.Equal("My Draft Guess", release.Discs[0].Titles[0].DiscDbName);
    }

    [Fact]
    public void CanAcceptRejectsAForeignIdentifiedDisc()
    {
        var release = new Release { Identified = true, Upc = "111" };
        ReleaseScanMerger.Merge(release, Scan("H1", identified: true, upc: "111", discCount: 1, titles: Title(0)));

        // A different identified release (different UPC, unknown hash) must not be appended to this one.
        var foreign = Scan("H9", identified: true, upc: "222", discCount: 1, titles: Title(0));
        Assert.False(ReleaseScanMerger.CanAccept(release, foreign));
    }

    [Fact]
    public void CanAcceptAcceptsKnownDiscReScanBothUnidentifiedAndMatchingIdentity()
    {
        var release = new Release { Identified = true, Upc = "111" };
        ReleaseScanMerger.Merge(release, Scan("H1", identified: true, upc: "111", discCount: 1, titles: Title(0)));

        // Re-scan of a disc already on the release.
        Assert.True(ReleaseScanMerger.CanAccept(release, Scan("H1", identified: true, upc: "111", titles: Title(0))));
        // Same identity, a new disc of the set.
        Assert.True(ReleaseScanMerger.CanAccept(release, Scan("H2", identified: true, upc: "111", titles: Title(0))));

        // Two unidentified: an explicit "add another disc" assertion is trusted.
        var unmatchedRelease = new Release();
        ReleaseScanMerger.Merge(unmatchedRelease, Scan("U1", titles: Title(0)));
        Assert.True(ReleaseScanMerger.CanAccept(unmatchedRelease, Scan("U2", titles: Title(0))));
    }
}
