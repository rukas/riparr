using Riparr.Core.Abstractions;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Resolves a disc to a named release via a prioritized waterfall:
/// content hash → DiscDB-by-UPC → Amazon (bridge back to DiscDB by ASIN,
/// else a synthetic release) → disc label. Each tier degrades gracefully to the next.
/// </summary>
public sealed class ReleaseResolver(
    IDiscDbClient discDb, IAmazonScraper amazon, IDriveService drives, IReleaseCache? cache = null)
{
    public async Task<ReleaseResult?> ResolveAsync(
        string? upc, DiscInfo discInfo, int driveIndex, CancellationToken ct = default)
    {
        // Cache hit: a prior disc of the same set (same UPC) already resolved the release — reuse it
        // so we don't re-query DiscDB/Amazon and so each disc maps against the same disc list.
        var cached = cache?.Get(upc);
        if (cached is not null) return cached;

        var resolved = await ResolveUncachedAsync(upc, discInfo, driveIndex, ct);
        if (resolved is not null) cache?.Put(upc, resolved);
        return resolved;
    }

    private async Task<ReleaseResult?> ResolveUncachedAsync(
        string? upc, DiscInfo discInfo, int driveIndex, CancellationToken ct)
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

        // 3. Amazon (bridges back to DiscDB by ASIN, else a synthetic release).
        var fromAmazon = await ResolveFromAmazonAsync(upc, driveIndex, ct);
        if (fromAmazon is not null) return fromAmazon;

        // 4. Disc label.
        return BuildLabelRelease(discInfo);
    }

    private async Task<ReleaseResult?> ResolveFromAmazonAsync(string? upc, int driveIndex, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(upc)) return null;

        var meta = await amazon.LookupByUpcAsync(upc, ct);
        if (meta is null) return null;

        // Try to bridge to a real DiscDB entry via the found ASIN.
        var bridged = await discDb.GetByAsinAsync(meta.Asin, ct);
        if (bridged is not null)
        {
            // Prefer DiscDB's cover; only fall back to the Amazon image if DiscDB has none.
            if (string.IsNullOrEmpty(bridged.ImageUrl)) bridged.ImageUrl = meta.ImageUrl;
            return bridged;
        }

        return await BuildAmazonReleaseAsync(meta, upc, driveIndex, ct);
    }

    private async Task<ReleaseResult> BuildAmazonReleaseAsync(
        AmazonMetadata meta, string upc, int driveIndex, CancellationToken ct)
    {
        var format = meta.Format;
        if (format == "Unknown Format") format = await DetectDiscFormatAsync(driveIndex, ct);

        string releaseTitle;
        if (format != "Unknown Format")
        {
            var simpleFormat = format switch
            {
                var f when f.Contains("4K") || f.Contains("UHD") => "4k",
                var f when f.Contains("Blu-ray") => "blu-ray",
                var f when f.Contains("DVD") => "dvd",
                _ => "unknown",
            };
            releaseTitle = $"{meta.Year}-{simpleFormat}";
        }
        else
        {
            releaseTitle = meta.Title ?? "";
        }

        return new ReleaseResult
        {
            Source = ReleaseSource.Amazon,
            ImageUrl = meta.ImageUrl,
            MediaItem = new DiscDbMediaItem
            {
                Title = meta.Title,
                Year = meta.Year,
                Type = MediaTypeDetector.GuessFromTitle(meta.Title),
            },
            Release = new DiscDbRelease
            {
                FullTitle = releaseTitle,
                Asin = meta.Asin,
                Upc = upc,
                ReleaseDate = meta.ReleaseDate,
                Discs = [],
            },
        };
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

    private async Task<string> DetectDiscFormatAsync(int driveIndex, CancellationToken ct)
    {
        var structure = await drives.ReadDiscStructureAsync(driveIndex, ct);
        return structure?.MediaType switch
        {
            DiscMediaType.BluRay => "Blu-ray",
            DiscMediaType.UhdBluRay => "4K UHD",
            DiscMediaType.Dvd => "DVD",
            _ => "Unknown Format",
        };
    }
}
