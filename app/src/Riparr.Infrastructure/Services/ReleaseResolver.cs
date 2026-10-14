using Riparr.Core.Abstractions;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Resolves a disc to a named release via a prioritized waterfall:
/// content hash → DiscDB-by-UPC → a missing disc of a set already started (by title layout) → disc label.
/// Each tier degrades gracefully to the next.
/// </summary>
public sealed class ReleaseResolver(IDiscDbClient discDb, IReleaseCache? cache = null, DiscMatchFinder? finder = null)
{
    public async Task<ReleaseResult?> ResolveAsync(string? upc, DiscInfo discInfo, CancellationToken ct = default)
    {
        // Cache hit: a prior disc of the same set (same UPC) already resolved the release — reuse it
        // so we don't re-query DiscDB and so each disc maps against the same disc list.
        var cached = cache?.Get(upc);
        if (cached is not null) return cached;

        var resolved = await ResolveUncachedAsync(upc, discInfo, ct);
        if (resolved is not null) cache?.Put(upc, resolved);
        return resolved;
    }

    private async Task<ReleaseResult?> ResolveUncachedAsync(string? upc, DiscInfo discInfo, CancellationToken ct)
    {
        // 1. Content hash — the primary lookup: exact disc identity, no typing needed. Skip the
        //    mkv:-prefixed structure pseudo-hash (assigned when the on-disc structure couldn't be
        //    read); it exists only for local re-scan matching and can never be in DiscDB.
        if (DiscContentHasher.IsRealHash(discInfo.ContentHash))
        {
            var byHash = await discDb.GetByContentHashAsync(discInfo.ContentHash, ct);
            if (byHash is not null) return byHash;
        }

        // 2. DiscDB by UPC.
        if (!string.IsNullOrEmpty(upc))
        {
            var byUpc = await discDb.GetByUpcAsync(upc, ct);
            if (byUpc is not null) return byUpc;
        }

        // 3. A disc of a set the user has started whose hash didn't match (another pressing): recognized by
        //    its title layout against the set's undone catalogued discs.
        if (finder is not null && await finder.FindMissingSetDiscAsync(discInfo, ct) is { } sibling) return sibling;

        // 4. Disc label.
        return BuildLabelRelease(discInfo);
    }

    // Last-resort release built from the disc's internal volume label.
    private static ReleaseResult? BuildLabelRelease(DiscInfo discInfo)
    {
        if (string.IsNullOrEmpty(discInfo.Name)) return null;

        return new ReleaseResult
        {
            Source = ReleaseSource.Label,
            MediaItem = new DiscDbMediaItem
            {
                Title = discInfo.Name,
                // A disc volume label carries no reliable release year, so leave it blank rather than
                // guessing the current year (which surfaced as a confidently-wrong year in the contribute
                // grid). The user fills it in on the Contributions page.
                Year = null,
                Type = MediaTypeDetector.GuessFromTitle(discInfo.Name),
            },
            Release = new DiscDbRelease
            {
                FullTitle = LabelRelease.SyntheticTitle(discInfo.Name),
                Asin = LabelRelease.SyntheticAsin(discInfo.Name),
                Discs = [],
            },
        };
    }
}
