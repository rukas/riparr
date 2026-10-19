using Riparr.Core.Library;

namespace Riparr.Tests;

// The wish-list rules: verdicts, seasons, formats, ticking off, and merging with the Plex Watchlist.
public class WishListTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);

    private static WishEntry Movie(WishFormat format = WishFormat.Any, string tmdb = "438631") =>
        new(new WishItem { MediaType = "Movie", TmdbId = tmdb, Title = "Dune", Year = 2021, Format = format }, WishOrigin.Riparr);

    private static WishEntry Show(params int[] seasons) =>
        new(new WishItem { MediaType = "Series", TmdbId = "1438", Title = "The Wire", Year = 2002, Seasons = [.. seasons] }, WishOrigin.Riparr);

    // ---- Verdict ranking ----

    [Fact]
    public void A_wanted_title_outranks_not_in_your_library()
    {
        var wish = WishList.Check(Movie(), owned: false, MediaFormats.Unknown, [], MediaFormats.Hd, []);

        Assert.NotNull(wish);
        Assert.Equal("On your wish list", wish.Summary);
        Assert.Equal(LibraryVerdict.OnWishList, LibraryVerdicts.Decide(false, MediaFormats.Unknown, MediaFormats.Hd, wish));
    }

    [Fact]
    public void Owned_in_any_format_satisfies_an_any_format_entry()
    {
        Assert.Null(WishList.Check(Movie(), owned: true, MediaFormats.Sd, [], MediaFormats.Uhd, []));
        // Without a wish, the usual verdicts apply.
        Assert.Equal(LibraryVerdict.Upgrade, LibraryVerdicts.Decide(true, MediaFormats.Sd, MediaFormats.Uhd, null));
        Assert.Equal(LibraryVerdict.HaveIt, LibraryVerdicts.Decide(true, MediaFormats.Uhd, MediaFormats.Hd, null));
    }

    [Fact]
    public void Own_the_dvd_want_the_4k_stays_on_the_list_and_outranks_upgrade()
    {
        var wish = WishList.Check(Movie(WishFormat.UhdOnly), owned: true, MediaFormats.Sd, [], MediaFormats.Uhd, []);

        Assert.NotNull(wish);
        Assert.False(wish.WrongFormat);
        Assert.Equal(LibraryVerdict.OnWishList, LibraryVerdicts.Decide(true, MediaFormats.Sd, MediaFormats.Uhd, wish));
    }

    [Fact]
    public void A_wrong_format_product_is_called_out()
    {
        var wish = WishList.Check(Movie(WishFormat.UhdOnly), owned: false, MediaFormats.Unknown, [], MediaFormats.Hd, []);

        Assert.NotNull(wish);
        Assert.True(wish.WrongFormat);
        Assert.Equal("On your list, but you wanted 4K", wish.Summary);
    }

    [Fact]
    public void A_plain_title_search_has_no_format_to_be_wrong_about()
    {
        var wish = WishList.Check(Movie(WishFormat.UhdOnly), owned: false, MediaFormats.Unknown, [], MediaFormats.Unknown, []);

        Assert.False(wish!.WrongFormat);
    }

    [Fact]
    public void A_got_entry_no_longer_applies()
    {
        var entry = Movie();
        entry.Item.GotAt = Now;

        Assert.Null(WishList.Check(entry, owned: false, 0, [], 0, []));
    }

    // ---- Seasons ----

    [Fact]
    public void Partly_owned_shows_say_what_you_have_and_want()
    {
        var wish = WishList.Check(Show(2, 3, 4), owned: true, MediaFormats.Hd, [1], MediaFormats.Unknown, []);

        Assert.Equal("You have S1, want S2–S4", wish!.Summary);
        Assert.Equal([2, 3, 4], wish.Wanted);
    }

    [Fact]
    public void A_box_set_lists_which_wanted_seasons_it_covers()
    {
        var wish = WishList.Check(Show(2, 3, 4), owned: true, MediaFormats.Hd, [1], MediaFormats.Hd, [1, 2, 3]);

        Assert.Equal("Has S2–S3 from your list", wish!.Summary);
        Assert.Equal([2, 3], wish.Covered);
    }

    [Fact]
    public void A_season_set_with_none_of_the_wanted_seasons_isnt_flagged()
    {
        Assert.Null(WishList.Check(Show(4), owned: false, 0, [], MediaFormats.Hd, [1, 2]));
    }

    [Fact]
    public void Owning_every_wanted_season_means_nothing_left_to_want()
    {
        Assert.Null(WishList.Check(Show(2, 3), owned: true, MediaFormats.Hd, [1, 2, 3], 0, []));
    }

    [Fact]
    public void Whole_series_expands_to_tmdb_seasons_minus_owned_and_specials()
    {
        Assert.Equal([2, 3, 5], WishList.ExpandWholeSeries([0, 1, 2, 3, 4, 5], [1, 4]));
    }

    [Fact]
    public void Season_lists_read_as_ranges()
    {
        Assert.Equal("S1, S3–S5, S7", WishList.SeasonList([7, 3, 1, 4, 5]));
        Assert.Equal("S2", WishList.SeasonList([2]));
    }

    // ---- Ticking off ----

    [Fact]
    public void A_movie_ticks_off_once_owned_in_the_wanted_format()
    {
        var item = Movie(WishFormat.BluRayOrBetter).Item;

        Assert.False(WishList.Tick(item, owned: true, MediaFormats.Sd, [], Now));
        Assert.True(item.IsOpen);
        Assert.False(WishList.Tick(item, owned: true, MediaFormats.Unknown, [], Now)); // unknown format doesn't satisfy a format
        Assert.True(WishList.Tick(item, owned: true, MediaFormats.Hd, [], Now));
        Assert.Equal(Now, item.GotAt);
    }

    [Fact]
    public void A_show_ticks_off_a_season_at_a_time_and_closes_with_the_last()
    {
        var item = Show(2, 3).Item;

        Assert.True(WishList.Tick(item, owned: true, MediaFormats.Hd, [1, 2], Now));
        Assert.True(item.IsOpen);
        Assert.Equal([3], item.OpenSeasons);
        Assert.Equal([2], item.SeasonsGot.Keys);

        Assert.True(WishList.Tick(item, owned: true, MediaFormats.Hd, [1, 2, 3], Now.AddDays(1)));
        Assert.False(item.IsOpen);
        Assert.Equal(Now.AddDays(1), item.GotAt);
    }

    [Fact]
    public void An_undone_tick_isnt_ticked_straight_back()
    {
        var item = Movie().Item;
        WishList.MarkGot(item, Now);
        WishList.Undo(item);

        Assert.True(item.IsOpen);
        Assert.False(WishList.Tick(item, owned: true, MediaFormats.Hd, [], Now));
        Assert.True(item.IsOpen);
    }

    [Fact]
    public void A_show_with_no_seasons_named_isnt_auto_ticked()
    {
        var item = Show().Item;

        Assert.False(WishList.Tick(item, owned: true, MediaFormats.Hd, [1], Now));
    }

    // ---- Plex Watchlist merge ----

    private static PlexWatchItem WatchDune => new("plex-dune", PlexItemKind.Movie, "Dune", 2021, "438631", null);
    private static PlexWatchItem WatchWire => new("plex-wire", PlexItemKind.Show, "The Wire", 2002, "1438", null, [0, 1, 2, 3, 4, 5]);
    private static PlexWatchItem WatchUnmatched => new("plex-x", PlexItemKind.Movie, "Festival Short", 2024, null, null);

    [Fact]
    public void Plex_items_join_the_list_and_unmatched_ones_are_left_out()
    {
        var entries = WishList.Merge([], [WatchDune, WatchWire, WatchUnmatched]);

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(WishOrigin.Plex, e.Origin));
        var wire = entries.Single(e => e.Item.IsSeries).Item;
        Assert.True(wire.WholeSeries);
        Assert.Equal([1, 2, 3, 4, 5], wire.Seasons);
    }

    [Fact]
    public void A_local_entry_for_the_same_title_wins_and_is_badged_as_edited()
    {
        var local = Show(3).Item;
        local.Note = "Criterion only";

        var entries = WishList.Merge([local], [WatchWire, WatchDune]);

        Assert.Equal(2, entries.Count);
        var wire = entries.Single(e => e.Item.IsSeries);
        Assert.Same(local, wire.Item);
        Assert.Equal(WishOrigin.PlexEdited, wire.Origin);
        Assert.Equal([3], wire.Item.Seasons);
    }

    [Fact]
    public void A_plex_items_id_is_stable_so_an_override_finds_it_after_a_refresh()
    {
        var first = WishList.FromPlex(WatchDune);
        var second = WishList.FromPlex(WatchDune with { Title = "Dune (2021)" });
        Assert.Equal(first.Id, second.Id);

        // The override is the Plex item, edited and saved locally: same id, same Plex key.
        var edited = first.Clone();
        edited.Format = WishFormat.UhdOnly;
        var entries = WishList.Merge([edited], [WatchDune]);

        var entry = Assert.Single(entries);
        Assert.Equal(WishFormat.UhdOnly, entry.Item.Format);
        Assert.Equal(WishOrigin.PlexEdited, entry.Origin);
    }

    [Fact]
    public void Same_title_needs_the_same_kind()
    {
        var movie = Movie().Item;

        Assert.True(WishList.SameTitle(movie, "438631", "Movie", "Dune", 2021));
        Assert.False(WishList.SameTitle(movie, "438631", "Series", "Dune", 2021));
        Assert.True(WishList.SameTitle(new WishItem { Title = "Heat", Year = 1995 }, null, "Movie", "Heat", 1996));
        Assert.False(WishList.SameTitle(new WishItem { Title = "Heat", Year = 1995 }, null, "Movie", "Heat", 1999));
    }
}

// Pasted lists and Google Keep exports.
public class WishListImportTests
{
    [Fact]
    public void Pasted_lines_are_read_with_their_hints()
    {
        var lines = WishListImport.ParseText("""
            - Breaking Bad S3
            • Dune 4K
            ☐ The Wire all seasons
            1. Heat 1995 $10

            ☑ Already Bought
            [x] Also Bought
            """);

        Assert.Equal(4, lines.Count);
        Assert.Equal("Breaking Bad", lines[0].Hints.Title);
        Assert.Equal([3], lines[0].Hints.Seasons);
        Assert.True(lines[0].WantsSeries);
        Assert.Equal(WishFormat.UhdOnly, WishList.FormatFromRank(lines[1].Hints.BestRank));
        Assert.True(lines[2].Hints.AllSeasons);
        Assert.Equal("Heat", lines[3].Hints.Title);
        Assert.Equal(1995, lines[3].Hints.Year);
        Assert.Equal(10m, lines[3].MaxPrice);
    }

    [Fact]
    public void A_keep_checklist_gives_its_unticked_items()
    {
        const string json = """
            { "color": "DEFAULT", "isTrashed": false, "isPinned": false, "isArchived": false, "title": "Discs to find",
              "listContent": [
                { "text": "Breaking Bad S3", "isChecked": false },
                { "text": "Dune 4K", "isChecked": true },
                { "text": "The Wire all seasons", "isChecked": false } ],
              "userEditedTimestampUsec": 1729340000000000, "createdTimestampUsec": 1729000000000000 }
            """;

        var lines = WishListImport.ParseKeepJson(json);

        Assert.Equal(["Breaking Bad", "The Wire"], lines.Select(l => l.Hints.Title));
    }

    [Fact]
    public void A_keep_text_note_gives_its_lines()
    {
        const string json = """{ "isTrashed": false, "title": "Wanted", "textContent": "Heat\nAlien 4K\n" }""";

        Assert.Equal(["Heat", "Alien"], WishListImport.ParseKeepJson(json).Select(l => l.Hints.Title));
    }

    [Fact]
    public void Trashed_notes_and_non_keep_json_give_nothing()
    {
        Assert.Empty(WishListImport.ParseKeepJson("""{ "isTrashed": true, "textContent": "Heat" }"""));
        Assert.Empty(WishListImport.ParseKeepJson("""{ "foo": 1 }"""));
        Assert.Empty(WishListImport.ParseKeepJson("not json"));
    }
}
