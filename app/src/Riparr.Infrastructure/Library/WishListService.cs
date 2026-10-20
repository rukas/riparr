using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Plex;

namespace Riparr.Infrastructure.Library;

/// <summary>What Riparr and Plex hold of a title: whether it's owned, the best format, and (TV) the seasons.</summary>
public sealed record Ownership(bool Owned, int Rank, IReadOnlyCollection<int> Seasons)
{
    public static readonly Ownership None = new(false, MediaFormats.Unknown, []);
}

/// <summary>One line of an import, matched against TMDB.</summary>
/// <param name="Hits">TMDB's candidates, best first.</param>
/// <param name="Pick">The candidate to add; preset when the match is certain.</param>
/// <param name="Certain">The top hit is the line's title (and year, when given) with no look-alike: no need to ask.</param>
/// <param name="AlreadyListed">An open entry for that title is already on the list.</param>
/// <param name="Library">What Plex and Riparr already hold of <paramref name="Pick"/>.</param>
public sealed record WishImportMatch(
    WishImportLine Line,
    IReadOnlyList<TmdbHit> Hits,
    TmdbHit? Pick,
    bool Certain,
    bool AlreadyListed,
    string? Error = null,
    ImportOwnership? Library = null);

/// <summary>What the library already holds of an import line's match.</summary>
/// <param name="Satisfied">Owned the way the line asks (format, and every season named), so there's nothing to want.</param>
/// <param name="Note">How to say it ("Already in your library (4K)", "You have S1–S2, missing S3"); null when not owned.</param>
public sealed record ImportOwnership(Ownership Owned, bool Satisfied, string? Note)
{
    public static readonly ImportOwnership None = new(Ownership.None, false, null);
}

/// <summary>
/// The wish list: Riparr's own entries plus (when switched on) the Plex Watchlist, ticked off as items turn up in
/// Plex or in Riparr's releases. Library search asks it which hits are wanted.
/// </summary>
public sealed class WishListService(
    IWishListStore store,
    IReleaseStore releases,
    PlexLibraryIndex plex,
    PlexWatchlist watchlist,
    PlexWatchlistClient watchlistClient,
    ITmdbClient tmdb,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<WishListService> logger)
{
    private readonly SemaphoreSlim _tickLock = new(1, 1);

    /// <summary>Raised after any change to the list (an edit, a tick, a Watchlist refresh).</summary>
    public event Action? Changed;

    /// <summary>The list as shown: local entries and the Plex Watchlist merged, local winning on the same title.</summary>
    public async Task<IReadOnlyList<WishEntry>> GetEntriesAsync(CancellationToken ct = default) =>
        WishList.Merge(await store.GetAllAsync(ct), watchlist.Items);

    // ---- Editing ----

    /// <summary>
    /// Add an entry. "The whole series" is expanded to TMDB's seasons minus the ones owned. Adding a title that's
    /// already open on the list adds the new seasons to that entry instead of a second one. Returns the entry saved.
    /// </summary>
    public async Task<WishItem> AddAsync(WishItem item, CancellationToken ct = default)
    {
        if (item.IsSeries && item.WholeSeries && item.Seasons.Count == 0 && item.TmdbId is { } id
            && await tmdb.GetSeasonNumbersAsync(id, ct) is { } all)
        {
            var owned = await OwnershipAsync(item, await releases.GetAllAsync(ct), ct);
            item.Seasons = WishList.ExpandWholeSeries(all, owned.Seasons);
        }
        item.Seasons = item.Seasons.Where(s => s > 0).Distinct().Order().ToList();

        var existing = (await GetEntriesAsync(ct))
            .FirstOrDefault(e => e.Item.IsOpen && WishList.SameTitle(e.Item, item.TmdbId, item.MediaType, item.Title, item.Year));
        if (existing is not null)
        {
            var merged = existing.Item.Clone();
            merged.Seasons = merged.Seasons.Union(item.Seasons).Order().ToList();
            merged.WholeSeries |= item.WholeSeries;
            if (item.Format != WishFormat.Any) merged.Format = item.Format;
            merged.Note = item.Note ?? merged.Note;
            merged.MaxPrice = item.MaxPrice ?? merged.MaxPrice;
            await store.SaveAsync(merged, ct);
            Changed?.Invoke();
            return merged;
        }

        await store.SaveAsync(item, ct);
        Changed?.Invoke();
        return item;
    }

    /// <summary>Change an entry. A Plex Watchlist item becomes a local entry that overrides it (Plex isn't changed).</summary>
    public async Task<WishItem> UpdateAsync(WishEntry entry, Action<WishItem> mutate, CancellationToken ct = default)
    {
        var item = (await store.GetAsync(entry.Item.Id, ct)) ?? entry.Item.Clone();
        if (entry.Origin == WishOrigin.Plex && item.AddedAt == DateTimeOffset.MinValue) item.AddedAt = DateTimeOffset.UtcNow;
        mutate(item);
        item.Seasons = item.Seasons.Where(s => s > 0).Distinct().Order().ToList();
        await store.SaveAsync(item, ct);
        Changed?.Invoke();
        return item;
    }

    /// <summary>Remove a Riparr entry, or drop the Riparr edits of a Plex item (it stays on the list from Plex).</summary>
    public async Task RemoveAsync(WishEntry entry, CancellationToken ct = default)
    {
        await store.DeleteAsync(entry.Item.Id, ct);
        Changed?.Invoke();
    }

    public Task<WishItem> MarkGotAsync(WishEntry entry, CancellationToken ct = default) =>
        UpdateAsync(entry, item => WishList.MarkGot(item, DateTimeOffset.UtcNow), ct);

    public Task<WishItem> UndoGotAsync(WishEntry entry, CancellationToken ct = default) =>
        UpdateAsync(entry, WishList.Undo, ct);

    // ---- Ticking off ----

    /// <summary>
    /// Tick entries off against what's in Plex and Riparr's releases. Returns how many changed. With "Remove from Plex
    /// Watchlist when I get it" on, a closed entry that came from the Watchlist is taken off it.
    /// </summary>
    public async Task<int> TickAsync(CancellationToken ct = default)
    {
        await _tickLock.WaitAsync(ct);
        try
        {
            var all = await releases.GetAllAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var changed = 0;
            foreach (var entry in await GetEntriesAsync(ct))
            {
                if (!entry.Item.IsOpen || entry.Item.NoAutoTick) continue;
                var owned = await OwnershipAsync(entry.Item, all, ct);
                if (!owned.Owned) continue;

                var item = entry.Item.Clone();
                if (!WishList.Tick(item, owned.Owned, owned.Rank, owned.Seasons, now)) continue;
                if (item.AddedAt == DateTimeOffset.MinValue) item.AddedAt = now;
                await store.SaveAsync(item, ct);
                changed++;
                logger.LogInformation("Wish list: ticked off {Title}{Seasons}", item.Title,
                    item.IsSeries ? $" ({WishList.SeasonList(item.SeasonsGot.Keys)})" : "");

                if (!item.IsOpen && entry.FromPlex && item.PlexRatingKey is { } key
                    && options.CurrentValue.WishList.RemoveFromPlexWatchlistWhenOwned)
                {
                    if (await watchlistClient.RemoveAsync(key, ct) is { } error)
                        logger.LogWarning("Couldn't take {Title} off the Plex Watchlist: {Error}", item.Title, error);
                    else
                        watchlist.Forget(key);
                }
            }
            if (changed > 0) Changed?.Invoke();
            return changed;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    /// <summary>What Plex and Riparr's releases hold of a wish-list title.</summary>
    public async Task<Ownership> OwnershipAsync(WishItem item, IReadOnlyList<Release> all, CancellationToken ct = default)
    {
        var owned = false;
        var rank = MediaFormats.Unknown;
        var seasons = new HashSet<int>();

        foreach (var release in all.Where(r => Counts(r) && Matches(item, r)))
        {
            owned = true;
            var discs = release.Discs.Where(d => d.RipState is RipDiscState.Ripped or RipDiscState.Partial || release.PromotedAt is not null).ToList();
            rank = Math.Max(rank, discs.Select(d => MediaFormats.RankOfDisc(d.Format)).DefaultIfEmpty(MediaFormats.Unknown).Max());
            if (item.IsSeries)
            {
                foreach (var season in discs.SelectMany(d => d.Titles).Where(t => t.Included && t.Season is > 0).Select(t => t.Season!.Value))
                    seasons.Add(season);
                foreach (var season in TitleHints.Parse(release.ReleaseTitle).Seasons) seasons.Add(season);
            }
        }

        var kind = item.IsSeries ? PlexItemKind.Show : PlexItemKind.Movie;
        var plexItems = plex.FindByTmdb(item.TmdbId).Where(p => p.Kind == kind).ToList();
        if (plexItems.Count == 0 && string.IsNullOrWhiteSpace(item.TmdbId))
        {
            plexItems = plex.Search(item.Title, item.Year, 5)
                .Where(p => p.Kind == kind && TitleKey.Normalize(p.Title) == TitleKey.Normalize(item.Title))
                .ToList();
        }
        foreach (var p in plexItems)
        {
            owned = true;
            var versions = p.Versions;
            if (p.Kind == PlexItemKind.Show && await plex.GetShowDetailAsync(p, ct) is { } detail)
            {
                versions = detail.Versions;
                foreach (var s in detail.Seasons.Where(s => s.Number > 0 && s.EpisodeCount > 0)) seasons.Add(s.Number);
            }
            rank = Math.Max(rank, versions.Select(v => MediaFormats.RankOfResolution(v.Resolution)).DefaultIfEmpty(MediaFormats.Unknown).Max());
        }

        return new Ownership(owned, rank, seasons);
    }

    // A release counts once something of it is ripped or it's in the library; a scan alone doesn't.
    private static bool Counts(Release r) =>
        r.PromotedAt is not null || r.Discs.Any(d => d.RipState is RipDiscState.Ripped or RipDiscState.Partial);

    private static bool Matches(WishItem item, Release r)
    {
        if (!item.IsSeries && r.IsBoxset && r.Movies.Any(m => WishList.SameTitle(item, m.TmdbId, "Movie", m.Name, m.Year)))
            return true;
        return WishList.SameTitle(item, r.TmdbId, r.MediaType, r.MediaTitle ?? r.DisplayName, r.Year);
    }

    // ---- Import ----

    /// <summary>Match pasted or Keep-exported lines against TMDB. Lines are looked up one after another (TMDB's rate
    /// limit is generous, but a list can be long).</summary>
    public async Task<IReadOnlyList<WishImportMatch>> MatchImportAsync(IReadOnlyList<WishImportLine> lines, CancellationToken ct = default)
    {
        var entries = await GetEntriesAsync(ct);
        var all = await releases.GetAllAsync(ct);
        var matches = new List<WishImportMatch>(lines.Count);
        foreach (var line in lines)
        {
            var result = await tmdb.SearchAsync(line.Hints.Title, line.WantsSeries ? "Series" : null, ct);
            if (!result.Ok)
            {
                matches.Add(new WishImportMatch(line, [], null, false, false, result.Error));
                continue;
            }
            var hits = result.Hits;
            var (pick, certain) = Choose(line, hits);
            var listed = pick is not null && entries.Any(e => e.Item.IsOpen && WishList.SameTitle(e.Item, pick.Id, pick.MediaType, pick.Title, pick.Year));
            var library = pick is null ? ImportOwnership.None : await LibraryStatusAsync(line, pick, all, ct);
            matches.Add(new WishImportMatch(line, hits, pick, certain, listed, Library: library));
        }
        return matches;
    }

    /// <summary>What Plex and Riparr already hold of a line's match (asked again when a different match is picked).</summary>
    public async Task<ImportOwnership> LibraryStatusAsync(WishImportLine line, TmdbHit hit, CancellationToken ct = default) =>
        await LibraryStatusAsync(line, hit, await releases.GetAllAsync(ct), ct);

    private async Task<ImportOwnership> LibraryStatusAsync(WishImportLine line, TmdbHit hit, IReadOnlyList<Release> all, CancellationToken ct)
    {
        var item = ItemFor(line, hit);
        return Describe(item, await OwnershipAsync(item, all, ct));
    }

    /// <summary>
    /// Whether what's owned already covers an import line, and how to say so. A movie is covered when owned in the
    /// format asked for; a show when every season named is owned. "All seasons" is never covered here: owned seasons
    /// are left out when it's added.
    /// </summary>
    internal static ImportOwnership Describe(WishItem item, Ownership owned)
    {
        if (!owned.Owned) return new ImportOwnership(owned, false, null);
        var formatOk = WishList.Satisfies(item.Format, owned.Rank);
        var rank = owned.Rank > MediaFormats.Unknown ? $" ({MediaFormats.RankLabel(owned.Rank)})" : "";
        var wanted = item.Format == WishFormat.UhdOnly ? "4K" : "Blu-ray or better";
        var formatNote = formatOk ? "" : $", but you asked for {wanted}";

        if (!item.IsSeries)
            return formatOk
                ? new ImportOwnership(owned, true, $"Already in your library{rank}")
                : new ImportOwnership(owned, false, $"In your library{rank}{formatNote}");

        var have = owned.Seasons.Where(s => s > 0).Distinct().Order().ToList();
        if (have.Count == 0)
            return new ImportOwnership(owned, false, $"Some of it is in your library{rank}{formatNote}");
        if (item.Seasons.Count == 0)
            return new ImportOwnership(owned, false, $"You have {WishList.SeasonList(have)}{rank}; adding it wants the rest{formatNote}");

        var missing = item.Seasons.Where(s => !formatOk || !have.Contains(s)).ToList();
        if (missing.Count == 0)
            return new ImportOwnership(owned, true, $"Already in your library: {WishList.SeasonList(item.Seasons)}{rank}");
        return new ImportOwnership(owned, false,
            $"You have {WishList.SeasonList(have)}{rank}" + (formatOk ? $", missing {WishList.SeasonList(missing)}" : formatNote));
    }

    /// <summary>The hit to preselect for a line, and whether it's certain enough not to ask: the top hit has the line's
    /// title (and year, when given), and no other hit has the same title.</summary>
    internal static (TmdbHit? Pick, bool Certain) Choose(WishImportLine line, IReadOnlyList<TmdbHit> hits)
    {
        if (hits.Count == 0) return (null, false);
        var key = TitleKey.Normalize(line.Hints.Title);
        var year = line.Hints.Year;
        var exact = hits.Where(h => TitleKey.Normalize(h.Title) == key && (year is null || h.Year is null || Math.Abs(h.Year.Value - year.Value) <= 1)).ToList();
        if (exact.Count == 1) return (exact[0], true);
        // Two "Dune"s (1984 and 2021) and no year on the line: preselect TMDB's first, but ask.
        return (exact.FirstOrDefault() ?? hits[0], false);
    }

    /// <summary>An entry for an import line and the TMDB hit picked for it.</summary>
    public static WishItem ItemFor(WishImportLine line, TmdbHit hit) => new()
    {
        MediaType = hit.MediaType,
        TmdbId = hit.Id,
        Title = hit.Title,
        Year = hit.Year,
        PosterUrl = hit.PosterUrl,
        Seasons = WishList.IsSeries(hit.MediaType) ? [.. line.Hints.Seasons] : [],
        WholeSeries = WishList.IsSeries(hit.MediaType) && (line.Hints.AllSeasons || line.Hints.Seasons.Count == 0),
        Format = WishList.FormatFromRank(line.Hints.BestRank),
        MaxPrice = line.MaxPrice,
    };
}

/// <summary>Ticks the wish list off in the background: after every Plex library or Watchlist refresh, after the list
/// changes (something added may already be owned), and every few minutes for rips that land in Riparr.</summary>
public sealed class WishListWorker(
    WishListService wishList,
    PlexLibraryIndex plex,
    PlexWatchlist watchlist,
    ILogger<WishListWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nudge = new SemaphoreSlim(0);
        void Nudge() { if (nudge.CurrentCount == 0) nudge.Release(); }
        plex.Changed += Nudge;
        watchlist.Changed += Nudge;
        wishList.Changed += Nudge;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await wishList.TickAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Wish list tick failed");
                }

                try
                {
                    await nudge.WaitAsync(Interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        finally
        {
            plex.Changed -= Nudge;
            watchlist.Changed -= Nudge;
            wishList.Changed -= Nudge;
        }
    }
}
