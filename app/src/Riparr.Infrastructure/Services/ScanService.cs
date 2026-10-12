using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Orchestrates a disc scan for the Review UI: read the disc structure → content hash → MakeMKV scan
/// → resolve the release → detect a cross-disc main-feature duplicate → map titles to Plex names →
/// merge the mapping back over every local title (so unmatched titles still appear, suggested-skip).
/// This is the app-layer composition of the Phase 1 logic and the infrastructure clients.
/// </summary>
public sealed class ScanService(
    IDriveService drives,
    IMakeMkvClient makeMkv,
    ReleaseResolver resolver,
    IOptionsMonitor<RiparrOptions> options)
{
    public async Task<ScanResult> ScanAsync(int driveIndex, string? upc, int discIndex = 0, CancellationToken ct = default)
    {
        // 1. Content hash from the on-disc structure — the primary DiscDB lookup key.
        var structure = await drives.ReadDiscStructureAsync(driveIndex, ct);
        var contentHash = structure is not null ? DiscContentHasher.ComputeHash(structure.Files) : "";

        // 2. MakeMKV scan -> parsed titles.
        var scan = await makeMkv.ScanDiscAsync(driveIndex, options.CurrentValue.MakeMkv.MinLengthSeconds, ct);
        var discInfo = scan.DiscInfo;

        // No titles means the disc was never really read — e.g. the tray was opened mid-scan, or the disc
        // is blank/unreadable. Fail loudly so the UI shows a scan error instead of dropping into an empty
        // Review screen and persisting a phantom release with no details. Surface any MakeMKV messages.
        if (discInfo.Titles.Count == 0)
        {
            var detail = discInfo.Errors is { Count: > 0 } errs ? " " + string.Join(" ", errs) : "";
            throw new InvalidOperationException(
                "No titles were found on the disc. Make sure a disc is inserted and the tray is closed, then scan again."
                + detail);
        }
        // Fall back to a structure-derived pseudo-hash when the on-disc structure couldn't be read (empty
        // hash) but we still parsed titles — so the disc can be located on the Release for rip write-back
        // and a re-scan doesn't append a duplicate disc.
        discInfo.ContentHash = !string.IsNullOrEmpty(contentHash)
            ? contentHash
            : discInfo.Titles.Count > 0 ? DiscContentHasher.ComputeStructureHash(discInfo.Titles) : "";

        // 3. Resolve the release (content hash -> UPC -> Amazon -> label).
        var release = await resolver.ResolveAsync(upc, discInfo, driveIndex, ct);

        // 4. Map titles to Plex names + build the Review result (shared with the DiscDB re-check).
        var result = ScanResultComposer.Compose(
            discInfo, release, scan.RawOutput, discIndex, options.CurrentValue.Naming, structure, upc,
            options.CurrentValue.Tracks.PreferredAudioLanguages);

        // For an identified match, probe the destination library folder so the Review screen can warn
        // that this title may already be in the library (a re-rip would otherwise silently merge in with
        // " (2)" filenames). Only meaningful for Track A — unmatched discs stage under identify and get a
        // library folder only at Promote time.
        var (existsInLibrary, libraryFolderPath) =
            ProbeLibraryFolder(result.Identified, result.MediaType, result.MediaFolder);
        return result with
        {
            ExistsInLibrary = existsInLibrary,
            LibraryFolderPath = libraryFolderPath,
            Hints = structure?.Hints,
        };
    }

    // Returns whether the resolved release's library folder already exists on disk, and its full path.
    // No-op (false) unless the scan matched a real release and produced a media folder name.
    private (bool Exists, string? Path) ProbeLibraryFolder(bool identified, string? mediaType, string mediaFolder)
    {
        if (!identified || string.IsNullOrWhiteSpace(mediaFolder))
            return (false, null);

        var output = options.CurrentValue.Output;
        var isSeries = MediaTypeDetector.IsSeriesType(mediaType);
        var root = Path.GetFullPath(isSeries ? output.SeriesPath : output.MoviesPath);
        var full = Path.Combine(root, mediaFolder);
        return (Directory.Exists(full), full);
    }
}
