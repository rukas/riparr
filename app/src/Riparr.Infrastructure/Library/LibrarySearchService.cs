using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Library;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Plex;

namespace Riparr.Infrastructure.Library;

/// <summary>
/// "Do I already have this?" - searches Riparr's releases and the Plex library index by title, UPC or ASIN, and
/// merges what each knows into one hit per title. A barcode is first looked up in TheDiscDB to learn what the
/// product is (title, TMDB id, disc formats), so the verdict can say whether it would be an upgrade on what's
/// owned. A barcode TheDiscDB doesn't know is named by UPCitemdb instead, and searched by that title. Each hit is
/// checked against the wish list. Nothing here writes anywhere.
/// </summary>
public sealed class LibrarySearchService(
    IReleaseStore releases,
    IDiscDbClient discDb,
    PlexLibraryIndex plex,
    ILogger<LibrarySearchService> logger,
    IUpcLookupClient? upcLookup = null,
    WishListService? wishList = null)
{
    private const int MaxHits = 20;

    // Show detail (seasons, episode resolutions) costs a Plex request per show, so only the first few get it.
    private const int MaxShowDetails = 5;

    /// <summary>A subject the hit is about: what the title is, independent of where it was found.</summary>
    private sealed class Group(string title, int? year, string? mediaType, string? tmdbId, int score)
    {
        public string Title { get; set; } = title;
        public int? Year { get; set; } = year;
        public string? MediaType { get; set; } = mediaType;
        public string? TmdbId { get; set; } = tmdbId;
        public string Key { get; } = TitleKey.Normalize(title);
        public int Score { get; set; } = score;
        public List<Release> Releases { get; } = [];
        public List<PlexItem> PlexItems { get; } = [];
    }

    private IReadOnlyList<WishEntry> _wishes = [];

    public async Task<LibrarySearchResponse> SearchAsync(string input, CancellationToken ct = default)
    {
        var query = LibraryQuery.Parse(input) ?? new LibraryQuery(LibraryQueryKind.Title, "", null);
        var notes = new List<string>();
        if (!plex.IsConfigured)
            notes.Add("Plex isn't set up, so only Riparr was searched.");
        else if (plex.RefreshedAt is null)
            notes.Add(plex.LastError is { } error ? $"Plex couldn't be read: {error}" : "Riparr is still reading Plex. Try again in a moment.");
        else if (plex.LastError is { } stale)
            notes.Add($"Plex results are from {plex.RefreshedAt:t}; the last refresh failed: {stale}");

        if (query.Text.Length == 0) return new LibrarySearchResponse(query, null, [], notes);

        _wishes = wishList is null ? [] : await wishList.GetEntriesAsync(ct);
        var all = await releases.GetAllAsync(ct);
        return query.Kind == LibraryQueryKind.Title
            ? await SearchTitleAsync(query, all, notes, ct)
            : await SearchCodeAsync(query, all, notes, ct);
    }

    // ---- Title ----

    private async Task<LibrarySearchResponse> SearchTitleAsync(LibraryQuery query, IReadOnlyList<Release> all, List<string> notes, CancellationToken ct)
    {
        var groups = TitleGroups(query.Text, query.Year, all);
        // "Blade Runner 2049" reads as title + year; when that finds nothing, the number was part of the title.
        if (groups.Count == 0 && query.Year is int year)
            groups = TitleGroups($"{query.Text} {year}", null, all);

        var hits = await BuildHitsAsync(groups, productRank: MediaFormats.Unknown, ct);
        return new LibrarySearchResponse(query, null, hits, notes);
    }

    private List<Group> TitleGroups(string text, int? year, IReadOnlyList<Release> all)
    {
        var key = TitleKey.Normalize(text);
        var groups = new List<Group>();

        foreach (var release in all)
        {
            if (release.IsBoxset && release.Movies.Count > 0)
            {
                // A box set answers for each movie in it, and for the set's own name.
                foreach (var movie in release.Movies)
                {
                    var score = TitleKey.MatchScore(key, TitleKey.Normalize(movie.Name));
                    if (score > 0 && YearFits(year, movie.Year))
                        Add(groups, new Group(movie.Name, movie.Year, "Movie", movie.TmdbId, score)).Releases.Add(release);
                }
            }

            var best = new[] { release.MediaTitle, release.ReleaseTitle, release.DisplayName }
                .Max(t => TitleKey.MatchScore(key, TitleKey.Normalize(t)));
            if (best > 0 && YearFits(year, release.Year))
            {
                var group = Add(groups, new Group(release.MediaTitle ?? release.DisplayName, release.Year, release.MediaType, release.TmdbId, best));
                if (!group.Releases.Contains(release)) group.Releases.Add(release);
            }
        }

        foreach (var item in plex.Search(text, year, MaxHits))
        {
            var score = TitleKey.MatchScore(key, TitleKey.Normalize(item.Title));
            Add(groups, FromPlex(item, score)).PlexItems.Add(item);
        }

        // Wanted titles answer too, owned or not, so "Not in your library" can say it's on the list.
        foreach (var wish in _wishes.Where(w => w.Item.IsOpen))
        {
            var score = TitleKey.MatchScore(key, TitleKey.Normalize(wish.Item.Title));
            if (score > 0 && YearFits(year, wish.Item.Year))
                Add(groups, new Group(wish.Item.Title, wish.Item.Year, wish.Item.MediaType, wish.Item.TmdbId, score));
        }

        return groups;
    }

    // ---- Barcode / ASIN ----

    private async Task<LibrarySearchResponse> SearchCodeAsync(LibraryQuery query, IReadOnlyList<Release> all, List<string> notes, CancellationToken ct)
    {
        var byCode = all.Where(r => query.Kind == LibraryQueryKind.Upc
                ? UpcCode.Same(r.Upc, query.Text)
                : string.Equals(r.Asin, query.Text, StringComparison.OrdinalIgnoreCase))
            .ToList();

        ReleaseResult? found = null;
        try
        {
            found = query.Kind == LibraryQueryKind.Upc
                ? await LookUpUpcAsync(query.Text, ct)
                : await discDb.GetByAsinAsync(query.Text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "TheDiscDB lookup for {Code} failed", query.Text);
            notes.Add("TheDiscDB couldn't be reached, so the barcode was only checked against Riparr.");
        }

        var product = found is not null ? ProductFrom(found, query.Text) : byCode.Count > 0 ? ProductFrom(byCode[0], query.Text) : null;
        if (product is null && query.Kind == LibraryQueryKind.Upc && await NameByUpcItemDbAsync(query, all, notes, ct) is { } named)
            return named;
        if (product is null)
        {
            notes.Add(query.Kind == LibraryQueryKind.Upc
                ? "TheDiscDB doesn't know this barcode and nothing in Riparr has it. Try searching by title."
                : "TheDiscDB doesn't know this ASIN and nothing in Riparr has it. Try searching by title.");
            return new LibrarySearchResponse(query, null, [], notes);
        }

        var groups = new List<Group>();
        List<DiscDbMediaItem> items = found is null ? []
            : found.MediaItems.Count > 0 ? found.MediaItems
            : found.MediaItem is { } single ? [single]
            : [];
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Title)) continue;
            AddByIdentity(groups, new Group(item.Title, item.Year, item.Type, item.Externalids?.Tmdb, 3), all);
        }
        foreach (var release in byCode)
        {
            var group = Add(groups, new Group(release.MediaTitle ?? release.DisplayName, release.Year, release.MediaType, release.TmdbId, 3));
            if (!group.Releases.Contains(release)) group.Releases.Add(release);
            if (group.PlexItems.Count == 0) AddPlexByIdentity(group);
        }

        var productRank = product.Formats.Select(MediaFormats.RankOfDisc).DefaultIfEmpty(MediaFormats.Unknown).Max();
        var hits = await BuildHitsAsync(groups, productRank, ct, product.Seasons);
        return new LibrarySearchResponse(query, product, hits, notes);
    }

    /// <summary>
    /// TheDiscDB and Riparr don't know the barcode: ask UPCitemdb what the product is, and search by its title. Null
    /// when UPCitemdb doesn't know it either (or can't be asked; a note says so).
    /// </summary>
    private async Task<LibrarySearchResponse?> NameByUpcItemDbAsync(LibraryQuery query, IReadOnlyList<Release> all, List<string> notes, CancellationToken ct)
    {
        if (upcLookup is null) return null;
        var lookup = await upcLookup.LookupAsync(query.Text, ct);
        if (lookup.Status == UpcLookupStatus.Unavailable)
        {
            notes.Add($"UPC lookup unavailable: {lookup.Error}");
            return null;
        }
        if (lookup.Hints is not { Title.Length: > 0 } hints) return null;

        var product = new ScannedProduct(hints.Title, hints.Year, lookup.Title, hints.DiscFormats, query.Text, lookup.ImageUrl, "UPCitemdb")
        {
            Seasons = hints.Seasons,
        };
        notes.Add($"TheDiscDB doesn't know this barcode. UPCitemdb lists it as “{lookup.Title}”, so Riparr searched for “{hints.Title}”.");

        var groups = TitleGroups(hints.Title, hints.Year, all);
        if (groups.Count == 0 && hints.Year is not null) groups = TitleGroups(hints.Title, null, all);
        var hits = await BuildHitsAsync(groups, hints.BestRank, ct, product.Seasons);
        return new LibrarySearchResponse(query, product, hits, notes);
    }

    private async Task<ReleaseResult?> LookUpUpcAsync(string code, CancellationToken ct)
    {
        // Catalogues store a UPC-A, its EAN-13 form or what was typed; try each.
        foreach (var variant in UpcCode.Variants(code))
        {
            if (await discDb.GetByUpcAsync(variant, ct) is { } hit) return hit;
        }
        return null;
    }

    // A TheDiscDB media item: pull in the Riparr releases and Plex items that are the same title.
    private void AddByIdentity(List<Group> groups, Group subject, IReadOnlyList<Release> all)
    {
        var group = Add(groups, subject);
        foreach (var release in all.Where(r => Same(group, r.TmdbId, r.MediaTitle ?? r.DisplayName, r.Year)
                     || r.Movies.Any(m => Same(group, m.TmdbId, m.Name, m.Year))))
        {
            if (!group.Releases.Contains(release)) group.Releases.Add(release);
        }
        AddPlexByIdentity(group);
    }

    private void AddPlexByIdentity(Group group)
    {
        var items = plex.FindByTmdb(group.TmdbId);
        if (items.Count == 0)
            items = plex.Search(group.Title, group.Year, 5)
                .Where(i => TitleKey.Normalize(i.Title) == group.Key)
                .ToList();
        foreach (var item in items.Where(i => !group.PlexItems.Contains(i)))
            group.PlexItems.Add(item);
    }

    private static ScannedProduct ProductFrom(ReleaseResult found, string code)
    {
        var item = found.MediaItem ?? found.MediaItems.FirstOrDefault();
        var title = found.IsBoxset
            ? found.Release?.Title ?? item?.Title ?? "Unknown release"
            : item?.Title ?? found.Release?.Title ?? "Unknown release";
        var formats = (found.Release?.Discs ?? [])
            .Select(d => d.Format)
            .OfType<string>()
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(MediaFormats.RankOfDisc)
            .ToList();
        return new ScannedProduct(
            title,
            item?.Year ?? found.Release?.Year,
            found.Release?.Title,
            formats,
            code,
            found.ImageUrl ?? found.Release?.ImageUrl ?? item?.ImageUrl,
            "TheDiscDB")
        {
            Seasons = TitleHints.Parse($"{found.Release?.Title} {found.Release?.Slug}").Seasons,
        };
    }

    private static ScannedProduct ProductFrom(Release release, string code) => new(
        release.MediaTitle ?? release.DisplayName,
        release.Year,
        release.ReleaseTitle,
        DiscFormats(release),
        code,
        release.CoverUrl,
        "Riparr")
    {
        Seasons = SeasonsOf(release).ToList(),
    };

    // The seasons a release has: its episode titles' seasons, and any its release title names ("Season 3 Blu-ray").
    private static IEnumerable<int> SeasonsOf(Release release) =>
        release.Discs.SelectMany(d => d.Titles).Where(t => t.Included && t.Season is > 0).Select(t => t.Season!.Value)
            .Concat(TitleHints.Parse(release.ReleaseTitle).Seasons)
            .Distinct()
            .Order();

    // ---- Merging and hits ----

    private static Group FromPlex(PlexItem item, int score) => new(
        item.Title,
        item.Year,
        item.Kind == PlexItemKind.Show ? "Series" : "Movie",
        item.TmdbId,
        score);

    /// <summary>Fold a subject into an existing group for the same title, or start a new one.</summary>
    private static Group Add(List<Group> groups, Group subject)
    {
        var existing = groups.FirstOrDefault(g => Same(g, subject.TmdbId, subject.Title, subject.Year));
        if (existing is null)
        {
            groups.Add(subject);
            return subject;
        }
        existing.Score = Math.Max(existing.Score, subject.Score);
        existing.TmdbId ??= subject.TmdbId;
        existing.Year ??= subject.Year;
        existing.MediaType ??= subject.MediaType;
        return existing;
    }

    // Same title: equal TMDB ids, or - when either side has none - the same folded title and a year that agrees.
    private static bool Same(Group group, string? tmdbId, string? title, int? year)
    {
        if (!string.IsNullOrWhiteSpace(group.TmdbId) && !string.IsNullOrWhiteSpace(tmdbId))
            return string.Equals(group.TmdbId.Trim(), tmdbId.Trim(), StringComparison.Ordinal);
        return TitleKey.Normalize(title) == group.Key && group.Key.Length > 0 && YearFits(group.Year, year);
    }

    private static bool YearFits(int? a, int? b) => a is null || b is null || Math.Abs(a.Value - b.Value) <= 1;

    private async Task<IReadOnlyList<LibraryHit>> BuildHitsAsync(List<Group> groups, int productRank, CancellationToken ct,
        IReadOnlyList<int>? productSeasons = null)
    {
        var ordered = groups
            .OrderByDescending(g => g.Score)
            .ThenByDescending(g => g.Releases.Count > 0 || g.PlexItems.Count > 0)
            .ThenBy(g => g.Title.Length)
            .ThenBy(g => g.Year)
            .Take(MaxHits)
            .ToList();

        var hits = new List<LibraryHit>(ordered.Count);
        var detailsLeft = MaxShowDetails;
        foreach (var group in ordered)
        {
            var riparr = group.Releases.Select(ToMatch).ToList();
            var plexMatches = new List<PlexMatch>();
            foreach (var item in group.PlexItems)
            {
                PlexShowDetail? detail = null;
                if (item.Kind == PlexItemKind.Show && detailsLeft-- > 0)
                    detail = await plex.GetShowDetailAsync(item, ct);
                var versions = detail?.Versions ?? item.Versions;
                plexMatches.Add(new PlexMatch(
                    item.RatingKey,
                    item.Title,
                    item.Year,
                    item.Edition,
                    item.Library,
                    MediaFormats.ResolutionLabels(versions),
                    versions.Select(v => MediaFormats.RankOfResolution(v.Resolution)).DefaultIfEmpty(MediaFormats.Unknown).Max(),
                    detail?.Seasons));
            }

            var ownedRank = group.Releases.SelectMany(r => r.Discs).Select(d => MediaFormats.RankOfDisc(d.Format))
                .Concat(plexMatches.Select(p => p.BestRank))
                .DefaultIfEmpty(MediaFormats.Unknown)
                .Max();
            var owned = riparr.Count > 0 || plexMatches.Count > 0;
            var ownedSeasons = group.Releases.SelectMany(SeasonsOf)
                .Concat(plexMatches.SelectMany(p => p.Seasons ?? []).Where(s => s.Number > 0 && s.EpisodeCount > 0).Select(s => s.Number))
                .Distinct()
                .Order()
                .ToList();
            var wish = _wishes
                .Where(w => WishList.SameTitle(w.Item, group.TmdbId, group.MediaType, group.Title, group.Year))
                .Select(w => WishList.Check(w, owned, ownedRank, ownedSeasons, productRank, productSeasons ?? []))
                .FirstOrDefault(m => m is not null);
            hits.Add(new LibraryHit(
                group.Title,
                group.Year,
                group.MediaType,
                group.TmdbId,
                riparr,
                plexMatches,
                LibraryVerdicts.Decide(owned, ownedRank, productRank, wish),
                ownedRank,
                productRank,
                wish,
                ownedSeasons));
        }
        return hits;
    }

    private static RiparrMatch ToMatch(Release release) => new(
        release.Id,
        release.DisplayName,
        DiscFormats(release),
        State(release),
        release.CoverUrl,
        release.BackCoverUrl,
        release.Upc,
        release.ReleaseTitle);

    private static IReadOnlyList<string> DiscFormats(Release release) =>
        release.Discs
            .Select(d => d.Format)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(MediaFormats.RankOfDisc)
            .ToList();

    private static string State(Release release) =>
        release.PromotedAt is not null ? "In the library"
        : release.Status switch
        {
            ReleaseStatus.Ripped => "Ripped",
            ReleaseStatus.Ripping => "Ripping",
            ReleaseStatus.Partial => "Partly ripped",
            _ => "Scanned, not ripped",
        };
}
