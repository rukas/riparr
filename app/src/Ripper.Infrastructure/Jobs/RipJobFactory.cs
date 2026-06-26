using Ripper.Core.Models;
using Ripper.Core.Naming;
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
        ScanResult scan, int driveIndex, IEnumerable<int> selectedLocalIndices, string outputBasePath,
        IReadOnlyDictionary<int, string>? nameOverrides = null)
    {
        var selected = selectedLocalIndices.ToHashSet();

        // Library layout: Base/<Media (Year)>/. Per-title sub-paths (Season NN/…) live in OutputFileName.
        var outputDir = OutputPathBuilder.EnsureMediaDirectory(outputBasePath, scan.MediaFolder);

        var titles = scan.Titles
            .Where(t => selected.Contains(t.LocalIndex))
            .Select(t => new RipJobTitle
            {
                TitleIndex = t.LocalIndex,
                OutputFileName = ResolveOutputName(t, nameOverrides),
                SourceFile = t.SourceFile,
            })
            .ToList();

        return new RipJob
        {
            DriveIndex = driveIndex,
            DiscName = scan.DiscName,
            OutputDirectory = outputDir,
            Titles = titles,
            // Release grouping so the UI can show "Disc N of M" instead of standalone jobs.
            ReleaseKey = scan.MediaFolder,
            ReleaseTitle = scan.ReleaseFullTitle ?? scan.MediaTitle ?? scan.DiscName,
            DiscNumber = scan.MatchedDiscIndex is int discIndex ? discIndex + 1 : null,
            DiscCount = scan.DiscCount,
            RawMakeMkvOutput = scan.RawMakeMkvOutput,
            CoverUrl = scan.CoverUrl,
            DiscInfo = scan.DiscInfo,
        };
    }

    // Prefer a user-supplied override (sanitized per path segment); otherwise the template name,
    // falling back to a generic Title_NN so the output filename is never empty.
    private static string ResolveOutputName(ScanTitle title, IReadOnlyDictionary<int, string>? overrides)
    {
        var fallback = title.ResolvedName ?? $"Title_{title.LocalIndex:00}";

        if (overrides is not null
            && overrides.TryGetValue(title.LocalIndex, out var raw)
            && SanitizeRelativePath(raw) is { Length: > 0 } cleaned)
        {
            return cleaned;
        }

        return fallback;
    }

    // Sanitize a "Season 01/Episode"-style relative path: clean each segment, keep '/' separators,
    // drop empty segments. Returns "" when nothing usable remains.
    private static string SanitizeRelativePath(string value) =>
        string.Join('/', value
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(FileNameSanitizer.SanitizePathSegment)
            .Where(s => !string.IsNullOrWhiteSpace(s)));
}
