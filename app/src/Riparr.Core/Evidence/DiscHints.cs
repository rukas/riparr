namespace Riparr.Core.Evidence;

/// <summary>
/// Unencrypted hints read straight from the mounted disc's filesystem: Blu-ray disc-library metadata
/// and BD-J authoring strings, or the DVD title table and menu button → title map. Raw evidence for
/// naming (TMDB search, AI identify); nothing here decides anything on its own. Absent when the disc
/// isn't mounted (Docker without a host mount) - every consumer must cope with <c>null</c>.
/// </summary>
public sealed record DiscHints(BluRayHints? BluRay = null, DvdHints? Dvd = null);

/// <param name="Metadata">One entry per <c>BDMV/META/DL/bdmt_*.xml</c> (one per language).</param>
/// <param name="AuthoringStrings">Printable strings from the BD-J project files under <c>BDMV/JAR</c>
/// (playlist labels, track role tags like "eng_ACOM_", disc names), deduped and capped.</param>
/// <param name="MenuImageNames">Menu artwork names from the BD-J resources (e.g. "tgsm_bd_search_ch01").</param>
public sealed record BluRayHints(
    IReadOnlyList<BdmtEntry> Metadata,
    IReadOnlyList<string> AuthoringStrings,
    IReadOnlyList<string> MenuImageNames)
{
    /// <summary>The disc's own title: the English entry when there is one, else the first.</summary>
    public string? Title =>
        (Metadata.FirstOrDefault(m => m.Language.Equals("eng", StringComparison.OrdinalIgnoreCase))
         ?? Metadata.FirstOrDefault())?.Name;
}

/// <summary>A <c>bdmt_xxx.xml</c> disc-library entry: the title, its set position, and jacket images.</summary>
public sealed record BdmtEntry(
    string Language,
    string Name,
    int? SetNumber,
    int? SetCount,
    IReadOnlyList<BdmtThumbnail> Thumbnails);

/// <param name="Path">Disc-root-relative path, '/'-separated (e.g. "BDMV/META/DL/X_640.jpg").</param>
public sealed record BdmtThumbnail(string Path, long Size);

/// <summary>The DVD's title table (VIDEO_TS.IFO) and its menus' buttons with what each one does.</summary>
/// <param name="Regions">The regions (1-8) the disc says it plays in, from VIDEO_TS.IFO; null when not read.</param>
/// <param name="RatingCountries">ISO 3166 codes of the countries the disc has parental-rating levels for
/// (VIDEO_TS.IFO's PTL_MAIT, e.g. ["US"]); null when the disc has no such table.</param>
public sealed record DvdHints(
    IReadOnlyList<DvdTitleEntry> Titles,
    IReadOnlyList<DvdMenu> Menus,
    IReadOnlyList<int>? Regions = null,
    IReadOnlyList<string>? RatingCountries = null)
{
    /// <summary>The region as TheDiscDB writes it: <c>1</c>, <c>2,4</c>, or <c>Region free</c> when it plays in
    /// every consumer region (1-6; 7 and 8 are reserved and special venues). Null when unknown or none.</summary>
    public string? RegionCode => Regions switch
    {
        null or [] => null,
        var r when Enumerable.Range(1, 6).All(r.Contains) => "Region free",
        var r => string.Join(",", r.Where(n => n <= 6)) is { Length: > 0 } code ? code : null,
    };

    /// <summary>Every menu button that plays <paramref name="title"/> (directly or via one menu hop).</summary>
    public IEnumerable<(DvdMenu Menu, DvdButton Button)> ButtonsPlaying(int title) =>
        Menus.SelectMany(m => m.Buttons.Where(b => b.Action.Kind == DvdActionKind.PlayTitle && b.Action.Title == title)
            .Select(b => (m, b)));

    /// <summary>"root · button 1; menu 3 · button 2" - the menu buttons that start <paramref name="title"/>
    /// from its beginning (chapter jumps further in are left out), or null when none do.</summary>
    public string? MenuSummary(int title)
    {
        var buttons = ButtonsPlaying(title)
            .Where(x => x.Button.Action.Chapter is null or 1)
            .Select(x => $"{x.Menu.Kind ?? $"menu {x.Menu.Pgc}"} · button {x.Button.Number}")
            .Distinct()
            .Take(3)
            .ToList();
        return buttons.Count == 0 ? null : string.Join("; ", buttons);
    }
}

/// <summary>One title from the DVD's title table. <paramref name="Title"/> is the disc-wide title
/// number, which MakeMKV reports as <c>LocalTitle.OriginalTitleId</c> and TheDiscDB as a DVD
/// title's <c>sourceFile</c>.</summary>
public sealed record DvdTitleEntry(int Title, int TitleSet, int TitleSetTitle, int Chapters, int Angles, int? Seconds);

/// <param name="Domain">"VMGM" (the disc's top menu) or "VTSM n" (title set n's menus).</param>
/// <param name="Pgc">The menu's program chain number within its domain.</param>
/// <param name="Kind">"root", "title", "chapter", "audio", "subtitle" or "angle" for entry menus; null otherwise.</param>
public sealed record DvdMenu(string Domain, int Pgc, string? Kind, IReadOnlyList<DvdButton> Buttons);

/// <summary>A highlighted button on a menu screen. Coordinates are in the menu's video frame
/// (720×480/576); <paramref name="Cell"/> separates screens that share a menu program chain.</summary>
public sealed record DvdButton(int Cell, int Number, int X1, int Y1, int X2, int Y2, DvdAction Action);

public enum DvdActionKind
{
    /// <summary>Plays a title (optionally from a chapter).</summary>
    PlayTitle,

    /// <summary>Opens another menu in the same domain.</summary>
    OpenMenu,

    /// <summary>Anything else: settings, register-driven navigation the reader doesn't evaluate.</summary>
    Other,
}

/// <param name="Title">Disc-wide title number, for <see cref="DvdActionKind.PlayTitle"/>.</param>
/// <param name="Chapter">Starting chapter when the button jumps into a title part-way.</param>
/// <param name="Pgc">The menu opened, or for a one-hop play, the intermediate menu it passed through.</param>
/// <param name="Command">The raw 8-byte VM command as hex, for <see cref="DvdActionKind.Other"/>.</param>
public sealed record DvdAction(DvdActionKind Kind, int? Title = null, int? Chapter = null, int? Pgc = null, string? Command = null);
