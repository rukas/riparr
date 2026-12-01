using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// A mock-mode test fixture: a set of virtual optical drives (each with a disc) plus an optional
/// canned DiscDB match. Loaded from JSON (see <see cref="MockFixtureProvider"/>) or produced by the
/// <c>gen-mock</c> CLI command. Drives the <c>Mock*</c> services so the UI can be walked through
/// without hardware or network.
/// </summary>
/// <param name="Drives">Virtual drives shown in the drive picker; each carries one disc.</param>
/// <param name="MatchEnabled">
/// When <c>true</c> (and <paramref name="DiscDbMatch"/> is set), the mock DiscDB client returns the
/// canned release for every lookup → the "matched release" UI. When <c>false</c>, every lookup
/// misses → the resolver falls back to a disc-label release → the "no DiscDB match" UI.
/// </param>
/// <param name="DiscDbMatch">The canned resolved release (a serialized <see cref="ReleaseResult"/>).</param>
/// <param name="MoreMatches">
/// Other releases the mock DiscDB knows. A content-hash or UPC lookup returns the release whose disc
/// hash or UPC matches, from these or <paramref name="DiscDbMatch"/>; anything else still gets
/// <paramref name="DiscDbMatch"/>.
/// </param>
public sealed record MockFixture(
    List<MockDriveFixture> Drives,
    bool MatchEnabled = true,
    ReleaseResult? DiscDbMatch = null,
    List<ReleaseResult>? MoreMatches = null);

/// <summary>A virtual optical drive and the disc currently in it.</summary>
public sealed record MockDriveFixture(
    int Index,
    string Name,
    string? Description,
    MockDiscFixture Disc);

/// <summary>
/// The disc in a virtual drive: the MakeMKV-scan shape (<paramref name="Titles"/>,
/// <paramref name="RawOutput"/>) plus the on-disc file <paramref name="Structure"/> the content
/// hash is computed from. <paramref name="Errors"/> are MakeMKV's problem messages
/// (<c>"&lt;code&gt; - &lt;text&gt;"</c>, as the robot parser keeps them); with no titles they make a failed scan.
/// </summary>
public sealed record MockDiscFixture(
    string Name,
    string Type,
    List<MockTitleFixture> Titles,
    List<MockFileFixture> Structure,
    string? RawOutput = null,
    List<string>? Errors = null);

/// <summary>One title as MakeMKV would report it (mirrors <see cref="LocalTitle"/>).</summary>
public sealed record MockTitleFixture(
    int Index,
    string Duration,
    string DisplaySize,
    long Size,
    string SourceFile,
    int Chapters = 0,
    string SegmentMap = "",
    List<MockTrackFixture>? Tracks = null,
    string? Comment = null,
    string? OriginalTitleId = null);

/// <summary>One stream of a title (mirrors <see cref="LocalTrack"/>); <c>Flags</c> is the raw
/// AP_AVStreamFlag bitmask (1/2=commentary, 4=descriptive, 256/2048=core-derived, 4096=forced sub).</summary>
public sealed record MockTrackFixture(
    int Index,
    string Type,
    string? Name = null,
    string? LangCode = null,
    string? LangName = null,
    string? CodecShort = null,
    string? CodecLong = null,
    int? Channels = null,
    string? ChannelLayout = null,
    string? VideoSize = null,
    int Flags = 0,
    string? TreeInfo = null);

/// <summary>One on-disc media file (mirrors <see cref="DiscFile"/>); feeds the content hash.</summary>
public sealed record MockFileFixture(string Path, long Size);
