using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Io;

namespace Riparr.Infrastructure.Releases;

/// <summary>
/// Moves a ripped disc from one release to another, for a set whose discs ended up apart (the "part of a
/// set" tick was missed). Only between releases not in TheDiscDB and not yet promoted — their files are
/// still in staging. The disc becomes the target's next disc: its ripped files move into the target's
/// staging folder under "Disc NN" (title by title, so files of other discs sharing a folder stay put), its
/// contact sheets follow, and a source release left with no discs is removed.
/// </summary>
public sealed partial class ReleaseDiscMover(
    IReleaseStore releases,
    IRipJobStore jobs,
    ContactSheetService sheets,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<ReleaseDiscMover> logger)
{
    /// <summary>Move the disc; returns null on success, else why it couldn't be moved.</summary>
    public async Task<string?> MoveDiscAsync(Guid fromId, string contentHash, Guid toId, CancellationToken ct = default)
    {
        if (fromId == toId) return "That's the release it's already in.";
        if (await releases.GetAsync(fromId, ct) is not { } from || await releases.GetAsync(toId, ct) is not { } to)
            return "That release no longer exists.";
        if (from.FindDisc(contentHash) is not { } disc) return "That disc isn't in the release any more.";
        if (from.Identified || to.Identified) return "Only discs of releases not in TheDiscDB can be moved.";
        if (from.PromotedAt is not null || to.PromotedAt is not null) return "A promoted release's files are already in the library.";
        if (jobs.GetAll().Any(j => j.ReleaseId is { } id && (id == fromId || id == toId)
                                   && j.Status is RipJobStatus.Queued or RipJobStatus.Running))
            return "Wait for the rip to finish first.";
        if (to.FindDisc(contentHash) is not null) return "That release already has this disc.";

        var oldNumber = disc.DiscNumber;
        var number = to.Discs.Select(d => d.DiscNumber).DefaultIfEmpty(0).Max() + 1;

        // Ripped files: into the target's staging folder, "Disc NN" like any other disc of an unmatched set.
        string? destination = null;
        var moved = new Dictionary<int, string>();
        var ripped = disc.Titles.Where(t => t.OutputPath is { Length: > 0 } p && File.Exists(p)).ToList();
        if (ripped.Count > 0)
        {
            destination = OutputPathBuilder.EnsureMediaDirectory(SetFolder(to), $"Disc {number:00}");
            try
            {
                foreach (var title in ripped)
                {
                    var target = OutputPathBuilder.NonColliding(Path.Combine(destination, Path.GetFileName(title.OutputPath!)));
                    File.Move(title.OutputPath!, target);
                    moved[title.Index] = target;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Put back what moved, so the disc's record still matches where its files are.
                foreach (var (index, path) in moved)
                {
                    var original = ripped.First(t => t.Index == index).OutputPath!;
                    try { File.Move(path, original); } catch (Exception undo) when (undo is IOException or UnauthorizedAccessException) { }
                }
                logger.LogWarning(ex, "Couldn't move disc {Disc} of {From} to {To}", oldNumber, from.DisplayName, to.DisplayName);
                return $"Couldn't move the ripped files: {ex.Message}";
            }
            TryRemoveEmpty(disc.OutputDirectory);
        }

        // Contact sheets and dialogue samples follow the disc.
        var oldEvidence = Path.Combine(sheets.ReleaseDirectory(fromId), $"disc{oldNumber:00}");
        var newEvidence = Path.Combine(sheets.ReleaseDirectory(toId), $"disc{number:00}");
        try
        {
            if (Directory.Exists(oldEvidence) && !Directory.Exists(newEvidence))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(newEvidence)!);
                Directory.Move(oldEvidence, newEvidence);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Couldn't move contact sheets for disc {Disc}", oldNumber);
        }

        await releases.UpdateAsync(toId, r =>
        {
            disc.DiscNumber = number;
            if (destination is not null) disc.OutputDirectory = destination;
            foreach (var title in disc.Titles)
                if (moved.TryGetValue(title.Index, out var path)) title.OutputPath = path;
            r.Discs.Add(disc);
            r.RecomputeStatus();
        }, ct);

        var left = await releases.UpdateAsync(fromId, r =>
        {
            r.Discs.RemoveAll(d => string.Equals(d.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase));
            r.RecomputeStatus();
        }, ct);
        if (left is { Discs.Count: 0 })
        {
            await releases.DeleteAsync(fromId, ct);
            try { if (Directory.Exists(sheets.ReleaseDirectory(fromId))) Directory.Delete(sheets.ReleaseDirectory(fromId), recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        logger.LogInformation("Moved disc {Old} of {From} to {To} as disc {New}", oldNumber, from.DisplayName, to.DisplayName, number);
        return null;
    }

    // Where the target's discs live: beside its existing ones (a "Disc NN" folder's parent, or a single
    // disc's own folder), else its media folder under the staging root.
    private string SetFolder(Release target)
    {
        var existing = target.Discs.Select(d => d.OutputDirectory).FirstOrDefault(d => !string.IsNullOrEmpty(d));
        if (existing is not null)
        {
            var trimmed = existing.TrimEnd('\\', '/');
            return DiscFolder().IsMatch(Path.GetFileName(trimmed)) ? Path.GetDirectoryName(trimmed)! : trimmed;
        }
        var name = string.Concat((string.IsNullOrWhiteSpace(target.MediaFolder) ? target.DisplayName : target.MediaFolder)
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(Path.GetFullPath(options.CurrentValue.Output.IdentifyPath), name);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^Disc \d+$")]
    private static partial System.Text.RegularExpressions.Regex DiscFolder();

    private static void TryRemoveEmpty(string? directory)
    {
        try
        {
            if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
