using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Library;

namespace Riparr.Infrastructure.Plex;

/// <summary>
/// An in-memory copy of the Plex libraries, refreshed in the background (<see cref="PlexLibraryWorker"/>), so
/// "is it in Plex?" is a lookup rather than a round trip while you're standing in a shop. Looked up by TMDB id
/// first (exact), then by normalized title. Show detail (seasons, episode resolutions) is fetched per show on
/// demand and cached until the next refresh.
/// </summary>
public sealed class PlexLibraryIndex(IPlexClient client, ILogger<PlexLibraryIndex> logger)
{
    private sealed record Snapshot(
        IReadOnlyList<PlexItem> Items,
        IReadOnlyDictionary<string, IReadOnlyList<PlexItem>> ByTmdb,
        IReadOnlyList<(string Key, PlexItem Item)> ByTitle);

    private static readonly Snapshot Empty = new([], new Dictionary<string, IReadOnlyList<PlexItem>>(), []);

    private Snapshot _snapshot = Empty;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PlexShowDetail> _shows = new();

    public bool IsConfigured => client.IsConfigured;

    /// <summary>When the last refresh succeeded; null before the first one.</summary>
    public DateTimeOffset? RefreshedAt { get; private set; }

    /// <summary>Why the last refresh failed; null when it worked.</summary>
    public string? LastError { get; private set; }

    public int MovieCount => _snapshot.Items.Count(i => i.Kind == PlexItemKind.Movie);
    public int ShowCount => _snapshot.Items.Count(i => i.Kind == PlexItemKind.Show);

    /// <summary>Raised after every refresh attempt.</summary>
    public event Action? Changed;

    /// <summary>Re-read the libraries. Concurrent calls share one refresh. Returns the error, or null.</summary>
    public async Task<string?> RefreshAsync(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);
        try
        {
            if (!client.IsConfigured)
            {
                _snapshot = Empty;
                RefreshedAt = null;
                LastError = null;
                return null;
            }

            var result = await client.GetLibraryAsync(ct);
            if (!result.Ok)
            {
                // Keep the last good copy: a Plex restart shouldn't empty the search.
                LastError = result.Error;
                logger.LogWarning("Plex library refresh failed: {Error}", result.Error);
                return result.Error;
            }

            _snapshot = Build(result.Value!);
            _shows.Clear();
            RefreshedAt = DateTimeOffset.UtcNow;
            LastError = null;
            return null;
        }
        finally
        {
            _refreshLock.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Items Plex matched to this TMDB id (a movie can sit in two libraries, e.g. "Movies" and "4K").</summary>
    public IReadOnlyList<PlexItem> FindByTmdb(string? tmdbId) =>
        !string.IsNullOrWhiteSpace(tmdbId) && _snapshot.ByTmdb.TryGetValue(tmdbId.Trim(), out var items) ? items : [];

    /// <summary>Items whose title matches the query (see <see cref="TitleKey.MatchScore"/>), best first; a year,
    /// when given, must agree within one (release years differ by region).</summary>
    public IReadOnlyList<PlexItem> Search(string query, int? year, int max = 20)
    {
        var key = TitleKey.Normalize(query);
        if (key.Length == 0) return [];
        return _snapshot.ByTitle
            .Select(e => (e.Item, Score: TitleKey.MatchScore(key, e.Key)))
            .Where(e => e.Score > 0 && (year is null || e.Item.Year is null || Math.Abs(e.Item.Year.Value - year.Value) <= 1))
            .OrderByDescending(e => e.Score)
            .ThenBy(e => e.Item.Title.Length)
            .ThenBy(e => e.Item.Year)
            .Select(e => e.Item)
            .Take(max)
            .ToList();
    }

    /// <summary>A show's seasons and episode resolutions (fetched once per refresh), or null.</summary>
    public async Task<PlexShowDetail?> GetShowDetailAsync(PlexItem show, CancellationToken ct = default)
    {
        if (show.Kind != PlexItemKind.Show) return null;
        if (_shows.TryGetValue(show.RatingKey, out var cached)) return cached;
        var detail = await client.GetShowDetailAsync(show.RatingKey, ct);
        if (detail is not null) _shows[show.RatingKey] = detail;
        return detail;
    }

    private static Snapshot Build(IReadOnlyList<PlexItem> items) => new(
        items,
        items.Where(i => !string.IsNullOrWhiteSpace(i.TmdbId))
            .GroupBy(i => i.TmdbId!)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PlexItem>)g.ToList()),
        items.Select(i => (TitleKey.Normalize(i.Title), i)).ToList());
}

/// <summary>Refreshes the <see cref="PlexLibraryIndex"/> (and the <see cref="PlexWatchlist"/>, when the wish list uses it)
/// at start-up, every <see cref="PlexOptions.RefreshMinutes"/>, and straight away when the Plex settings change.</summary>
public sealed class PlexLibraryWorker(
    PlexLibraryIndex index,
    PlexWatchlist watchlist,
    IOptionsMonitor<RiparrOptions> options,
    ILogger<PlexLibraryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settingsChanged = new SemaphoreSlim(0);
        var last = Fingerprint(options.CurrentValue);
        using var subscription = options.OnChange(o =>
        {
            var now = Fingerprint(o);
            if (now == last) return;
            last = now;
            settingsChanged.Release();
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await index.RefreshAsync(stoppingToken);
                await watchlist.RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plex library refresh failed");
            }

            var minutes = Math.Max(1, options.CurrentValue.Plex.RefreshMinutes);
            try
            {
                // Whichever comes first: the interval, or a settings change.
                await settingsChanged.WaitAsync(TimeSpan.FromMinutes(minutes), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string Fingerprint(RiparrOptions o) =>
        $"{o.Plex.BaseUrl}|{o.Plex.Token}|{o.Plex.AccountToken}|{o.WishList.UsePlexWatchlist}";
}
