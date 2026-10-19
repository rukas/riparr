using System.Text.Json.Serialization;

namespace Riparr.Core.Library;

/// <summary>The format a wish-list entry asks for. "I own the DVD, want the 4K" is <see cref="UhdOnly"/>.</summary>
public enum WishFormat
{
    Any,
    BluRayOrBetter,
    UhdOnly,
}

/// <summary>
/// One thing on the wish list: a movie, or a TV show with the seasons wanted. Entries tick off when the item turns
/// up in Plex or in Riparr's releases (in the wanted format, when one is set); a TV entry ticks off a season at a
/// time and closes with its last one. Ticked entries stay, under "Got", so a tick can be undone.
/// </summary>
public sealed class WishItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary><c>Movie</c> or <c>Series</c>, as <c>Release.MediaType</c> writes it.</summary>
    public string MediaType { get; set; } = "Movie";

    public string? TmdbId { get; set; }
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }

    /// <summary>The seasons wanted (TV). With <see cref="WholeSeries"/> it's every season TMDB lists, minus the ones
    /// already owned when the entry was added.</summary>
    public List<int> Seasons { get; set; } = [];

    /// <summary>Added as "the whole series" rather than picked seasons.</summary>
    public bool WholeSeries { get; set; }

    public WishFormat Format { get; set; }
    public string? Note { get; set; }

    /// <summary>Shown only; nothing is enforced.</summary>
    public decimal? MaxPrice { get; set; }

    /// <summary>When each wanted season was got (TV).</summary>
    public Dictionary<int, DateTimeOffset> SeasonsGot { get; set; } = [];

    /// <summary>When the entry closed: the movie was got, or the last wanted season.</summary>
    public DateTimeOffset? GotAt { get; set; }

    /// <summary>Set when a tick is undone, so the entry isn't ticked straight back off by what's already owned.</summary>
    public bool NoAutoTick { get; set; }

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The Plex Watchlist item this entry is (or overrides). A local entry with this set is how seasons, a
    /// format, a note or a tick are attached to a Plex item without changing Plex.</summary>
    public string? PlexRatingKey { get; set; }

    [JsonIgnore] public bool IsSeries => WishList.IsSeries(MediaType);

    /// <summary>Wanted seasons not yet got.</summary>
    [JsonIgnore] public IReadOnlyList<int> OpenSeasons => Seasons.Where(s => !SeasonsGot.ContainsKey(s)).Order().ToList();

    [JsonIgnore] public bool IsOpen => GotAt is null;

    public WishItem Clone()
    {
        var copy = (WishItem)MemberwiseClone();
        copy.Seasons = [.. Seasons];
        copy.SeasonsGot = new Dictionary<int, DateTimeOffset>(SeasonsGot);
        return copy;
    }
}

/// <summary>Where a wish-list row on screen comes from.</summary>
public enum WishOrigin
{
    /// <summary>Added in Riparr.</summary>
    Riparr,

    /// <summary>On the Plex Watchlist, untouched in Riparr.</summary>
    Plex,

    /// <summary>On the Plex Watchlist, with seasons, a format, a note or a tick added in Riparr.</summary>
    PlexEdited,
}

/// <summary>A wish-list entry as the list and the search see it: the item and where it came from.</summary>
public sealed record WishEntry(WishItem Item, WishOrigin Origin)
{
    public bool FromPlex => Origin != WishOrigin.Riparr;
}

/// <summary>A movie or show on the Plex Watchlist, as Riparr keeps it.</summary>
public sealed record PlexWatchItem(
    string RatingKey,
    PlexItemKind Kind,
    string Title,
    int? Year,
    string? TmdbId,
    string? PosterUrl,
    IReadOnlyList<int>? TmdbSeasons = null);

/// <summary>
/// Why a search hit is on the wish list, worked out against what's owned and what's in your hand.
/// </summary>
/// <param name="WrongFormat">The product in your hand is a worse format than the entry asks for.</param>
/// <param name="Wanted">Wanted seasons still missing (TV); empty for a movie.</param>
/// <param name="Covered">Of those, the ones the product in your hand has.</param>
/// <param name="Owned">Seasons already owned (TV).</param>
public sealed record WishMatch(
    WishEntry Entry,
    bool WrongFormat,
    IReadOnlyList<int> Wanted,
    IReadOnlyList<int> Covered,
    IReadOnlyList<int> Owned,
    string Summary);

/// <summary>The wish-list rules, kept apart from storage so they can be tested on their own.</summary>
public static class WishList
{
    public static bool IsSeries(string? mediaType) =>
        mediaType is not null && (mediaType.Equals("Series", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("TV", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("show", StringComparison.OrdinalIgnoreCase));

    /// <summary>The lowest <see cref="MediaFormats"/> rank that satisfies the format.</summary>
    public static int MinRank(WishFormat format) => format switch
    {
        WishFormat.UhdOnly => MediaFormats.Uhd,
        WishFormat.BluRayOrBetter => MediaFormats.Hd,
        _ => MediaFormats.Unknown,
    };

    public static string FormatLabel(WishFormat format) => format switch
    {
        WishFormat.UhdOnly => "4K only",
        WishFormat.BluRayOrBetter => "Blu-ray or better",
        _ => "Any format",
    };

    /// <summary>"4K", "Blu-ray": how "you wanted …" reads.</summary>
    private static string Wanted(WishFormat format) => format == WishFormat.UhdOnly ? "4K" : "Blu-ray or better";

    /// <summary>Whether owned copies at <paramref name="ownedRank"/> satisfy the format. An unknown rank only
    /// satisfies <see cref="WishFormat.Any"/>.</summary>
    public static bool Satisfies(WishFormat format, int ownedRank) =>
        format == WishFormat.Any || ownedRank >= MinRank(format);

    /// <summary>
    /// Whether the entry still applies to a title, and how to say so. Null when it doesn't: closed, already owned in
    /// the wanted format, or (with a product in hand) the product has none of the wanted seasons.
    /// </summary>
    /// <param name="owned">Riparr or Plex has the title.</param>
    /// <param name="ownedRank">Best format owned.</param>
    /// <param name="ownedSeasons">Seasons owned (TV).</param>
    /// <param name="productRank">Best format of the product in hand; 0 for a plain title search.</param>
    /// <param name="productSeasons">Seasons the product has (TV); empty when unknown.</param>
    public static WishMatch? Check(
        WishEntry entry,
        bool owned,
        int ownedRank,
        IReadOnlyCollection<int> ownedSeasons,
        int productRank,
        IReadOnlyCollection<int> productSeasons)
    {
        var item = entry.Item;
        if (!item.IsOpen) return null;
        var formatOk = Satisfies(item.Format, ownedRank);
        var wrongFormat = productRank > MediaFormats.Unknown && productRank < MinRank(item.Format);
        var formatNote = wrongFormat ? $", but you wanted {Wanted(item.Format)}" : "";

        if (!item.IsSeries)
        {
            if (owned && formatOk) return null;
            var summary = wrongFormat ? $"On your list, but you wanted {Wanted(item.Format)}" : "On your wish list";
            return new WishMatch(entry, wrongFormat, [], [], [], summary);
        }

        var have = formatOk ? ownedSeasons.Where(s => s > 0).Distinct().Order().ToList() : [];
        var wanted = item.OpenSeasons.Where(s => !have.Contains(s)).ToList();
        // Seasons named but all got (or owned): nothing left to want.
        if (item.Seasons.Count > 0 && wanted.Count == 0) return null;
        // No seasons named (TMDB couldn't list them): wanted until something of it is owned.
        if (item.Seasons.Count == 0 && owned && formatOk) return null;

        if (productSeasons.Count > 0 && wanted.Count > 0)
        {
            var covered = productSeasons.Where(wanted.Contains).Distinct().Order().ToList();
            if (covered.Count == 0) return null;
            return new WishMatch(entry, wrongFormat, wanted, covered, have, $"Has {SeasonList(covered)} from your list{formatNote}");
        }

        string text;
        if (wanted.Count == 0) text = $"On your wish list{formatNote}";
        else if (have.Count > 0) text = $"You have {SeasonList(have)}, want {SeasonList(wanted)}{formatNote}";
        else text = $"On your list: {SeasonList(wanted)}{formatNote}";
        return new WishMatch(entry, wrongFormat, wanted, [], have, text);
    }

    /// <summary>
    /// Ticks the entry off against what's owned. Returns true when it changed. A movie ticks off once owned in the
    /// wanted format; a TV entry ticks off each wanted season owned, and closes with the last. Entries whose tick was
    /// undone (<see cref="WishItem.NoAutoTick"/>) and TV entries with no seasons named are left alone.
    /// </summary>
    public static bool Tick(WishItem item, bool owned, int ownedRank, IReadOnlyCollection<int> ownedSeasons, DateTimeOffset now)
    {
        if (!item.IsOpen || item.NoAutoTick || !Satisfies(item.Format, ownedRank)) return false;
        if (!item.IsSeries)
        {
            if (!owned) return false;
            item.GotAt = now;
            return true;
        }

        if (item.Seasons.Count == 0) return false;
        var changed = false;
        foreach (var season in item.OpenSeasons.Where(ownedSeasons.Contains))
        {
            item.SeasonsGot[season] = now;
            changed = true;
        }
        if (item.OpenSeasons.Count == 0)
        {
            item.GotAt = now;
            changed = true;
        }
        return changed;
    }

    /// <summary>Mark got by hand (all wanted seasons for TV).</summary>
    public static void MarkGot(WishItem item, DateTimeOffset now)
    {
        foreach (var season in item.OpenSeasons) item.SeasonsGot[season] = now;
        item.GotAt = now;
    }

    /// <summary>Undo a tick: the entry is wanted again, and isn't ticked straight back off by what's owned.</summary>
    public static void Undo(WishItem item)
    {
        item.GotAt = null;
        item.SeasonsGot.Clear();
        item.NoAutoTick = true;
    }

    /// <summary>
    /// The list as shown and checked: local entries, plus Plex Watchlist items no local entry covers. A local entry
    /// for the same title wins (its seasons, format and note), and is badged as an edited Plex item when it's one.
    /// </summary>
    public static IReadOnlyList<WishEntry> Merge(IReadOnlyList<WishItem> local, IReadOnlyList<PlexWatchItem> plex)
    {
        var entries = new List<WishEntry>(local.Count + plex.Count);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in local)
        {
            var watch = plex.FirstOrDefault(p => p.RatingKey == item.PlexRatingKey)
                ?? plex.FirstOrDefault(p => SameTitle(item, p));
            if (watch is not null) matched.Add(watch.RatingKey);
            entries.Add(new WishEntry(item, watch is not null || item.PlexRatingKey is not null ? WishOrigin.PlexEdited : WishOrigin.Riparr));
        }
        foreach (var watch in plex)
        {
            if (watch.TmdbId is null || matched.Contains(watch.RatingKey)) continue;
            entries.Add(new WishEntry(FromPlex(watch), WishOrigin.Plex));
        }
        return entries;
    }

    /// <summary>A Plex Watchlist item as a wish-list entry: a movie, or a show as "the whole series" (Plex can't hold
    /// seasons, a format, a note or a price). Its id is derived from the Plex key, so it's stable across refreshes.</summary>
    public static WishItem FromPlex(PlexWatchItem watch) => new()
    {
        Id = StableId(watch.RatingKey),
        MediaType = watch.Kind == PlexItemKind.Show ? "Series" : "Movie",
        TmdbId = watch.TmdbId,
        Title = watch.Title,
        Year = watch.Year,
        PosterUrl = watch.PosterUrl,
        WholeSeries = watch.Kind == PlexItemKind.Show,
        Seasons = watch.TmdbSeasons?.Where(s => s > 0).ToList() ?? [],
        PlexRatingKey = watch.RatingKey,
        AddedAt = DateTimeOffset.MinValue,
    };

    private static Guid StableId(string key)
    {
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("plex-watchlist:" + key));
        return new Guid(hash);
    }

    /// <summary>The same title: equal TMDB ids of the same kind, or (when either has none) the same folded title and a
    /// year within one.</summary>
    public static bool SameTitle(WishItem item, string? tmdbId, string? mediaType, string? title, int? year)
    {
        if (mediaType is not null && IsSeries(mediaType) != item.IsSeries) return false;
        if (!string.IsNullOrWhiteSpace(item.TmdbId) && !string.IsNullOrWhiteSpace(tmdbId))
            return item.TmdbId.Trim() == tmdbId.Trim();
        var key = TitleKey.Normalize(item.Title);
        return key.Length > 0 && key == TitleKey.Normalize(title)
            && (item.Year is null || year is null || Math.Abs(item.Year.Value - year.Value) <= 1);
    }

    private static bool SameTitle(WishItem item, PlexWatchItem watch) =>
        SameTitle(item, watch.TmdbId, watch.Kind == PlexItemKind.Show ? "Series" : "Movie", watch.Title, watch.Year);

    /// <summary>Seasons as ranges: "S2", "S2–S4", "S1, S3–S5".</summary>
    public static string SeasonList(IEnumerable<int> seasons)
    {
        var sorted = seasons.Distinct().Order().ToList();
        var parts = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
            parts.Add(j == i ? $"S{sorted[i]}" : $"S{sorted[i]}–S{sorted[j]}");
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    /// <summary>"The whole series": every season TMDB lists (specials left out), minus the ones already owned.</summary>
    public static List<int> ExpandWholeSeries(IEnumerable<int> tmdbSeasons, IReadOnlyCollection<int> owned) =>
        tmdbSeasons.Where(s => s > 0 && !owned.Contains(s)).Distinct().Order().ToList();

    /// <summary>The format a hint's best disc format asks for: "Dune 4K" wants 4K only.</summary>
    public static WishFormat FormatFromRank(int rank) => rank switch
    {
        MediaFormats.Uhd => WishFormat.UhdOnly,
        MediaFormats.Hd => WishFormat.BluRayOrBetter,
        _ => WishFormat.Any,
    };
}
