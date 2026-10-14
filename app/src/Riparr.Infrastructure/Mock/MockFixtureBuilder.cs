using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Pure helpers for turning a real disc scan into mock-fixture pieces. Used by the <c>gen-mock</c>
/// CLI command; kept side-effect free so it can be unit-tested without hardware.
/// </summary>
public static class MockFixtureBuilder
{
    /// <summary>Build a <see cref="MockDriveFixture"/> from a real scan of a drive.</summary>
    public static MockDriveFixture BuildDrive(
        int index, string name, string? description,
        DiscInfo discInfo, IReadOnlyList<DiscFile>? structureFiles, string? rawOutput)
    {
        var disc = new MockDiscFixture(
            Name: discInfo.Name,
            Type: discInfo.Type,
            Titles: discInfo.Titles
                .Select(t => new MockTitleFixture(
                    t.Index, t.Duration, t.DisplaySize, t.Size, t.SourceFile, t.Chapters, t.SegmentMap,
                    Tracks: t.Tracks.Count == 0 ? null : t.Tracks.Select(tr => new MockTrackFixture(
                        tr.Index,
                        tr.Type.ToString(),
                        Name: NullIfEmpty(tr.Name),
                        LangCode: NullIfEmpty(tr.LangCode),
                        LangName: NullIfEmpty(tr.LangName),
                        CodecShort: NullIfEmpty(tr.CodecShort),
                        CodecLong: NullIfEmpty(tr.CodecLong),
                        Channels: tr.Channels,
                        ChannelLayout: NullIfEmpty(tr.ChannelLayout),
                        VideoSize: NullIfEmpty(tr.VideoSize),
                        Flags: tr.StreamFlags,
                        TreeInfo: NullIfEmpty(tr.TreeInfo))).ToList(),
                    Comment: NullIfEmpty(t.Comment),
                    OriginalTitleId: NullIfEmpty(t.OriginalTitleId)))
                .ToList(),
            Structure: (structureFiles ?? [])
                .Select(f => new MockFileFixture(f.Name, f.Size))
                .ToList(),
            RawOutput: string.IsNullOrEmpty(rawOutput) ? null : rawOutput);

        return new MockDriveFixture(index, name, description, disc);
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// Stamp the locally-computed content hash onto the DiscDB disc at <paramref name="discIndex"/>,
    /// so mock-mode content-hash disc selection maps this physical disc to its catalogued titles.
    /// </summary>
    public static void StampContentHash(ReleaseResult? release, int discIndex, string contentHash)
    {
        if (string.IsNullOrEmpty(contentHash)) return;
        var disc = release?.Release?.Discs.FirstOrDefault(d => d.Index == discIndex);
        if (disc is not null) disc.ContentHash = contentHash;
    }
}
