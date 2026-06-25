using Ripper.Core.Models;
using Ripper.Infrastructure.Io;

namespace Ripper.Infrastructure.Jobs;

/// <summary>
/// Builds a <see cref="RipJob"/> from a completed scan + the user's title selection: resolves the
/// output folder, maps selected local titles to their output filenames, and carries the metadata
/// (raw output, cover, disc info) for the worker to write beside the MKVs.
/// </summary>
public static class RipJobFactory
{
    public static RipJob Create(
        ScanResult scan, int driveIndex, IEnumerable<int> selectedLocalIndices, string outputBasePath)
    {
        var selected = selectedLocalIndices.ToHashSet();
        var discIndex = scan.MatchedDiscIndex ?? 0;
        var mediaTitle = scan.MediaTitle ?? scan.DiscName;

        var outputDir = OutputPathBuilder.EnsureDiscDirectory(
            outputBasePath, mediaTitle, scan.Year, scan.ReleaseFullTitle, discIndex);

        var titles = scan.Titles
            .Where(t => selected.Contains(t.LocalIndex))
            .Select(t => new RipJobTitle
            {
                TitleIndex = t.LocalIndex,
                OutputFileName = t.ResolvedName ?? $"Title_{t.LocalIndex:00}",
                SourceFile = t.SourceFile,
            })
            .ToList();

        return new RipJob
        {
            DriveIndex = driveIndex,
            DiscName = scan.DiscName,
            OutputDirectory = outputDir,
            Titles = titles,
            RawMakeMkvOutput = scan.RawMakeMkvOutput,
            CoverUrl = scan.CoverUrl,
            DiscInfo = scan.DiscInfo,
        };
    }
}
