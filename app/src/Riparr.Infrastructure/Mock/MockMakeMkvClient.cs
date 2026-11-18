using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Util;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Mock-mode MakeMKV client. Scans return the fixture's titles instantly; rips stream fake progress
/// over <see cref="MockOptions.RipSeconds"/> and write a small placeholder <c>*.mkv</c> into the
/// output dir so <c>RipJobWorker.FinalizeTitle</c> (which renames the newest <c>*.mkv</c>) succeeds —
/// letting the whole rip → history → contribute flow complete without a real disc.
/// </summary>
public sealed class MockMakeMkvClient(
    MockFixtureProvider fixtures,
    IOptionsMonitor<RiparrOptions> options) : IMakeMkvClient
{
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct = default)
    {
        var disc = Find(driveIndex)?.Disc
            ?? throw new InvalidOperationException($"Mock fixture has no disc in drive {driveIndex}.");

        var discInfo = new DiscInfo
        {
            Name = disc.Name,
            Type = disc.Type,
            Errors = disc.Errors ?? [],
            Titles = disc.Titles
                .Where(t => (DurationParser.ToSeconds(t.Duration) ?? 0) >= minLengthSec)
                .Select(t => new LocalTitle
                {
                    Index = t.Index,
                    Duration = t.Duration,
                    Size = t.Size,
                    DisplaySize = t.DisplaySize,
                    Chapters = t.Chapters,
                    SourceFile = t.SourceFile,
                    SegmentMap = t.SegmentMap,
                    Comment = t.Comment ?? "",
                    OriginalTitleId = t.OriginalTitleId ?? "",
                    Tracks = (t.Tracks ?? []).Select(tr => new LocalTrack
                    {
                        Index = tr.Index,
                        Type = Enum.TryParse<TrackType>(tr.Type, ignoreCase: true, out var tt) ? tt : TrackType.Unknown,
                        Name = tr.Name ?? "",
                        LangCode = tr.LangCode ?? "",
                        LangName = tr.LangName ?? "",
                        CodecShort = tr.CodecShort ?? "",
                        CodecLong = tr.CodecLong ?? "",
                        Channels = tr.Channels,
                        ChannelLayout = tr.ChannelLayout ?? "",
                        VideoSize = tr.VideoSize ?? "",
                        StreamFlags = tr.Flags,
                        TreeInfo = tr.TreeInfo ?? "",
                    }).ToList(),
                })
                .ToList(),
        };

        return Task.FromResult(new MakeMkvScanResult(discInfo, disc.RawOutput ?? ""));
    }

    public async IAsyncEnumerable<RipProgress> RipTitleAsync(
        int driveIndex, int titleIndex, string outDir, int minLengthSec,
        string? selectionRule = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        Directory.CreateDirectory(outDir);

        var totalMs = Math.Max(1, options.CurrentValue.Mock.RipSeconds) * 1000;
        const int stepMs = 150;
        var steps = Math.Max(1, totalMs / stepMs);
        var op = $"Saving to MKV file mock_t{titleIndex:00}.mkv";

        for (var i = 1; i <= steps; i++)
        {
            await Task.Delay(stepMs, ct);
            var pct = (int)(100L * i / steps);
            yield return new RipProgress(pct, pct, op);
        }

        // Write the placeholder MKV the worker will pick up and rename. A few KB is enough to look real.
        var file = Path.Combine(outDir, $"mock_t{titleIndex:00}.mkv");
        await File.WriteAllBytesAsync(file, new byte[64 * 1024], ct);

        yield return new RipProgress(100, 100, op);
    }

    public bool SupportsRipAll => true;

    /// <summary>Mock one-pass rip: one placeholder per title of the scanned disc, MakeMKV-style <c>_tNN</c> names.</summary>
    public async IAsyncEnumerable<RipProgress> RipAllAsync(
        int driveIndex, string outDir, int minLengthSec, string? selectionRule = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Directory.CreateDirectory(outDir);
        var titles = Find(driveIndex)?.Disc.Titles
            .Where(t => (DurationParser.ToSeconds(t.Duration) ?? 0) >= minLengthSec)
            .Select(t => t.Index)
            .ToList() ?? [];
        var totalMs = Math.Max(1, options.CurrentValue.Mock.RipSeconds) * 1000;
        const int stepMs = 150;
        var steps = Math.Max(1, totalMs / stepMs);
        for (var i = 1; i <= steps; i++)
        {
            await Task.Delay(stepMs, ct);
            var pct = (int)(100L * i / steps);
            yield return new RipProgress(pct, pct, "Saving all titles to MKV files");
        }
        foreach (var index in titles)
            await File.WriteAllBytesAsync(Path.Combine(outDir, $"mock_t{index:00}.mkv"), new byte[64 * 1024], ct);
        yield return new RipProgress(100, 100, "Saving all titles to MKV files");
    }

    private MockDriveFixture? Find(int driveIndex) =>
        fixtures.Fixture.Drives.FirstOrDefault(d => d.Index == driveIndex);
}
