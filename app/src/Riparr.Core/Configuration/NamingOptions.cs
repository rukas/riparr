namespace Riparr.Core.Configuration;

/// <summary>
/// User-editable file/folder naming format strings, modelled on Sonarr/Radarr. Tokens are
/// <c>{Token}</c> (case-insensitive) with optional <c>:00</c> numeric padding and Radarr-style
/// optional groups <c>{ literal {Token} }</c> that vanish when the inner token is empty
/// (see <see cref="Riparr.Core.Naming.NamingTemplateEngine"/>). Defaults produce the flat
/// library layout Plex and Jellyfin auto-recognise.
/// </summary>
public sealed class NamingOptions
{
    /// <summary>Movie library folder. Tokens: <c>{Movie Title}</c>, <c>{Release Year}</c>. The year is an
    /// optional group so an unknown year drops the whole <c>" (…)"</c> rather than leaving <c>"()"</c>.</summary>
    public string MovieFolderFormat { get; set; } = "{Movie Title}{ ({Release Year})}";

    /// <summary>Movie file (no extension). Tokens: <c>{Movie Title}</c>, <c>{Release Year}</c>, <c>{Edition}</c>, <c>{Quality}</c>.</summary>
    public string MovieFileFormat { get; set; } = "{Movie Title}{ ({Release Year})} {Edition}";

    /// <summary>Series library folder. Tokens: <c>{Series Title}</c>, <c>{Series Year}</c>.</summary>
    public string SeriesFolderFormat { get; set; } = "{Series Title}{ ({Series Year})}";

    /// <summary>Season sub-folder. Tokens: <c>{Season}</c> (use <c>:00</c> to pad). Season 0 → "Season 00" (specials).</summary>
    public string SeasonFolderFormat { get; set; } = "Season {Season:00}";

    /// <summary>Episode file (no extension). Tokens: <c>{Series Title}</c>, <c>{Season}</c>, <c>{Episode}</c>, <c>{Episode Title}</c>.</summary>
    public string EpisodeFileFormat { get; set; } = "{Series Title} - S{Season:00}E{Episode:00}{ - {Episode Title}}";
}
