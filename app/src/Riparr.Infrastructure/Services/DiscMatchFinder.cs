using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Hashing;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Infrastructure.Services;

/// <summary>
/// Finds a disc in TheDiscDB when its content hash and UPC both miss, by its title layout
/// (<see cref="DiscLayoutMatcher"/>): another pressing of a catalogued disc hashes differently, and a
/// catalogue UPC can carry a typo. Two places to look, in order of trust:
/// <list type="number">
/// <item>The undone discs of sets the user has started: a matched release with catalogued discs not yet
/// ripped. Specific enough to apply automatically.</item>
/// <item>A title search on the disc's own name: only ever offered (<see cref="MatchSuggestion"/>).</item>
/// </list>
/// </summary>
public sealed partial class DiscMatchFinder(IDiscDbClient discDb, IReleaseStore releases, ILogger<DiscMatchFinder> logger)
{
    /// <summary>Started sets older than this aren't considered "in progress".</summary>
    private static readonly TimeSpan OpenSetAge = TimeSpan.FromDays(60);

    private const int MaxOpenSets = 8;

    /// <summary>The release of a set the user has started whose missing disc this one is, or null.</summary>
    public async Task<ReleaseResult?> FindMissingSetDiscAsync(DiscInfo disc, CancellationToken ct = default)
    {
        if (disc.Titles.Count == 0) return null;

        // Already in a matched release (attached by its layout before, so its hash still misses TheDiscDB):
        // a re-scan keeps that match.
        if (!string.IsNullOrEmpty(disc.ContentHash)
            && await releases.FindByContentHashAsync(disc.ContentHash, ct) is { Identified: true } known
            && await CatalogForAsync(known, ct) is { Release: { } knownRelease } knownEntry
            && DiscLayoutMatcher.BestStrongMatch(disc.Titles, knownRelease.Discs) is not null)
        {
            return knownEntry;
        }

        var cutoff = DateTimeOffset.UtcNow - OpenSetAge;
        var openSets = (await releases.GetAllAsync(ct))
            .Where(r => r.Identified && r.Source == ReleaseSource.DiscDb && r.UpdatedAt >= cutoff
                        && r.CatalogDiscCount is int count && count > r.Discs.Count)
            .Take(MaxOpenSets)
            .ToList();

        foreach (var set in openSets)
        {
            var catalogued = await CatalogForAsync(set, ct);
            if (catalogued?.Release is not { } release) continue;

            var missing = MissingDiscs(set, release);
            if (DiscLayoutMatcher.BestStrongMatch(disc.Titles, missing) is { } match)
            {
                logger.LogInformation("Disc '{Disc}' matched disc {Index} of {Release} by its titles ({Score})",
                    disc.Name, match.Disc.Index, set.DisplayName, match.Describe());
                return catalogued;
            }
        }
        return null;
    }

    /// <summary>A matched release's TheDiscDB entry (every disc), via a disc of it already matched, else its UPC.</summary>
    public async Task<ReleaseResult?> CatalogForAsync(Release release, CancellationToken ct = default)
    {
        if (!release.Identified) return null;
        // Any disc of it TheDiscDB knows by hash (one matched by layout won't be), else its UPC.
        ReleaseResult? catalogued = null;
        foreach (var hash in release.Discs.Select(d => d.ContentHash).Where(DiscContentHasher.IsRealHash))
        {
            catalogued = await discDb.GetByContentHashAsync(hash, ct);
            if (catalogued is not null) break;
        }
        if (catalogued is null && !string.IsNullOrWhiteSpace(release.Upc)) catalogued = await discDb.GetByUpcAsync(release.Upc, ct);
        return catalogued?.Source == ReleaseSource.DiscDb ? catalogued : null;
    }

    /// <summary>The catalogued discs of a release that it doesn't hold yet.</summary>
    public static IEnumerable<DiscDbDisc> MissingDiscs(Release release, DiscDbRelease catalogued) =>
        catalogued.Discs.Where(d => string.IsNullOrEmpty(d.ContentHash) || release.FindDisc(d.ContentHash) is null);

    /// <summary>A catalogued disc this one looks like, found by searching TheDiscDB for its name; null when
    /// nothing fits well enough to offer.</summary>
    /// <param name="metadataTitle">The Blu-ray's disc-library title, a cleaner name than the volume label.</param>
    public async Task<MatchSuggestion?> SuggestByTitleAsync(DiscInfo disc, string? metadataTitle, CancellationToken ct = default)
    {
        if (disc.Titles.Count == 0) return null;
        foreach (var term in SearchTerms(disc.Name, metadataTitle))
        {
            var best = (await discDb.SearchByTitleAsync(term, ct))
                .Where(r => r.Release is not null)
                .SelectMany(r => r.Release!.Discs.Select(d => (Result: r, Score: DiscLayoutMatcher.Score(disc.Titles, d))))
                .Where(x => x.Score.IsStrong)
                .OrderByDescending(x => (double)x.Score.Matched / x.Score.Total)
                .Select(x => ((ReleaseResult, DiscLayoutScore)?)x)
                .FirstOrDefault();
            if (best is not ({ } result, { } score)) continue;

            var item = result.MediaItem;
            var label = $"{item?.Title}{(item?.Year is int y ? $" ({y})" : "")}, " +
                        $"{result.Release?.Title ?? result.Release?.FullTitle ?? "release"}, disc {score.Disc.Index}" +
                        (score.Disc.Format is { } f ? $" ({f})" : "");
            logger.LogInformation("Disc '{Disc}' looks like {Label} ({Score}), from a search for '{Term}'",
                disc.Name, label, score.Describe(), term);
            return new MatchSuggestion(result, score.Disc.Index, label, score.Matched, score.Total);
        }
        return null;
    }

    /// <summary>Names to search for, best first: the disc-library title, then the volume label cleaned of
    /// underscores and disc/format tags ("WAR_DOGS_DISC_2" → "War Dogs"), also run together ("MouseHunt").</summary>
    internal static IReadOnlyList<string> SearchTerms(string? volumeName, string? metadataTitle)
    {
        var terms = new List<string>();
        void Add(string? term)
        {
            term = term?.Trim();
            if (term is { Length: >= 3 } && !terms.Contains(term, StringComparer.OrdinalIgnoreCase)) terms.Add(term);
        }

        Add(metadataTitle);
        if (!string.IsNullOrWhiteSpace(volumeName))
        {
            var words = new List<string>();
            var afterTag = false;
            foreach (var w in Separators().Replace(volumeName, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                // "DISC_1": the number belongs to the tag.
                if (DiscTag().IsMatch(w) || (afterTag && w.All(char.IsDigit))) { afterTag = true; continue; }
                afterTag = false;
                words.Add(w);
            }
            Add(string.Join(' ', words));
            if (words.Count > 1) Add(string.Concat(words));
        }
        return terms;
    }

    [GeneratedRegex(@"[_.\-]+")]
    private static partial Regex Separators();

    // Tokens that describe the disc, not the title: DISC2, D1, BD, 4K, UHD, DVD, WS, …
    [GeneratedRegex(@"^(DIS[CK]\d*|D\d+|BD\d*|BLU-?RAY|BLURAY|UHD|4K|DVD\d*|WS|FS|WIDESCREEN|FULLSCREEN|SE|CE)$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscTag();
}
