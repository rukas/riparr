namespace Riparr.Core.Configuration;

/// <summary>
/// Helpers for translating a settings sub-key (e.g. <c>Output:MoviesPath</c>) to the environment variable
/// that overrides it, and for detecting when that override is present. When an env var is set it wins over
/// the DB value (it sits above the SQLite config source), so the /settings page renders that field
/// read-only and names the variable rather than letting the user edit a value that would be ignored.
/// </summary>
/// <remarks>
/// Every setting can be set with its long name (<c>Riparr__Plex__Token</c>, the .NET configuration path).
/// The settings people set in Docker also have a short name (<c>PLEX_TOKEN</c>) in <see cref="ShortNames"/>.
/// When both are set, the long name wins. A blank variable of either kind counts as unset.
/// </remarks>
public static class SettingKeys
{
    /// <summary>Short environment variable names, by settings sub-key. The Docker image and the Unraid
    /// template use these; the long <c>Riparr__Section__Key</c> names keep working.</summary>
    public static readonly IReadOnlyDictionary<string, string> ShortNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Agents:Enabled"] = "AGENTS_ENABLED",
            ["Drives:Local"] = "USE_LOCAL_DRIVES",
            ["MakeMkv:MinLengthSeconds"] = "MIN_TITLE_SECONDS",
            ["Output:MinFreeSpaceGb"] = "MIN_FREE_SPACE_GB",
            ["Output:SkipCoverImageCopy"] = "SKIP_COVER_IMAGE",
            ["Monitor:Enabled"] = "WATCH_DRIVES",
            ["Monitor:PollSeconds"] = "DRIVE_POLL_SECONDS",
            ["Monitor:AutoScan"] = "AUTO_SCAN",
            ["Tracks:SelectAllLanguages"] = "KEEP_ALL_LANGUAGES",
            ["Tracks:PreferredAudioLanguages"] = "AUDIO_LANGUAGES",
            ["Tracks:KeepUnknownLanguageAudio"] = "KEEP_UNTAGGED_AUDIO",
            ["Tracks:SubtitleMode"] = "SUBTITLE_MODE",
            ["Tracks:PreferredSubtitleLanguages"] = "SUBTITLE_LANGUAGES",
            ["Naming:MovieFolderFormat"] = "MOVIE_FOLDER_FORMAT",
            ["Naming:MovieFileFormat"] = "MOVIE_FILE_FORMAT",
            ["Naming:SeriesFolderFormat"] = "SERIES_FOLDER_FORMAT",
            ["Naming:SeasonFolderFormat"] = "SEASON_FOLDER_FORMAT",
            ["Naming:EpisodeFileFormat"] = "EPISODE_FILE_FORMAT",
            ["Features:PlaylistGraph"] = "FEATURE_PLAYLIST_GRAPH",
            ["Features:DiscHints"] = "FEATURE_DISC_HINTS",
            ["Features:ContactSheets"] = "FEATURE_CONTACT_SHEETS",
            ["Features:DialogueSamples"] = "FEATURE_DIALOGUE_SAMPLES",
            ["Features:OnePassRipping"] = "FEATURE_ONE_PASS_RIPPING",
            ["Features:EpisodeSplitting"] = "FEATURE_EPISODE_SPLITTING",
            ["DiscDb:ApiUrl"] = "DISCDB_API_URL",
            ["DiscDb:ImageBaseUrl"] = "DISCDB_IMAGE_URL",
            ["DiscDb:RecheckEnabled"] = "DISCDB_RECHECK",
            ["DiscDb:RecheckIntervalHours"] = "DISCDB_RECHECK_HOURS",
            ["Contribution:BaseUrl"] = "DISCDB_CONTRIBUTE_URL",
            ["Contribution:AuthCookie"] = "DISCDB_AUTH_COOKIE",
            ["Contribution:CookieSyncToken"] = "DISCDB_COOKIE_SYNC_TOKEN",
            ["Tmdb:ApiReadAccessToken"] = "TMDB_TOKEN",
            ["Tmdb:ApiBaseUrl"] = "TMDB_API_URL",
            ["Tmdb:ImageBaseUrl"] = "TMDB_IMAGE_URL",
            ["Plex:BaseUrl"] = "PLEX_URL",
            ["Plex:Token"] = "PLEX_TOKEN",
            ["Plex:RefreshMinutes"] = "PLEX_REFRESH_MINUTES",
            ["Plex:DiscoverBaseUrl"] = "PLEX_DISCOVER_URL",
            ["UpcItemDb:ApiKey"] = "UPCITEMDB_API_KEY",
            ["UpcItemDb:KeyType"] = "UPCITEMDB_KEY_TYPE",
            ["UpcItemDb:BaseUrl"] = "UPCITEMDB_URL",
            ["WishList:UsePlexWatchlist"] = "USE_PLEX_WATCHLIST",
            ["WishList:RemoveFromPlexWatchlistWhenOwned"] = "REMOVE_OWNED_FROM_WATCHLIST",
            ["Ai:Enabled"] = "AI_ENABLED",
            ["Ai:Provider"] = "AI_PROVIDER",
            ["Ai:BaseUrl"] = "AI_BASE_URL",
            ["Ai:ApiKey"] = "AI_API_KEY",
            ["Ai:Model"] = "AI_MODEL",
            ["Ai:ReasoningEffort"] = "AI_REASONING_EFFORT",
            ["Ai:RequestsPerMinute"] = "AI_REQUESTS_PER_MINUTE",
            ["Ai:AutoSuggest"] = "AI_AUTO_SUGGEST",
            ["Ai:AutoApplyConfidence"] = "AI_AUTO_APPLY_CONFIDENCE",
            ["Ai:SpeechModel"] = "SPEECH_MODEL",
            ["Api:Key"] = "STATUS_API_KEY",
            ["Auth:Method"] = "AUTH_METHOD",
            ["Auth:SkipForLocalAddresses"] = "AUTH_SKIP_LOCAL",
            ["Auth:TrustedProxies"] = "TRUSTED_PROXIES",
        };

    private static readonly HashSet<string> ShortNameSet = new(ShortNames.Values, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a variable name is one of the short names (<c>PLEX_TOKEN</c>, not <c>Riparr__Plex__Token</c>).</summary>
    public static bool IsShortName(string? name) => name is not null && ShortNameSet.Contains(name);

    /// <summary>The long environment variable name for a settings sub-key, using the default double-underscore
    /// hierarchy separator (e.g. <c>Output:MoviesPath</c> → <c>Riparr__Output__MoviesPath</c>).</summary>
    public static string LongEnvVarName(string subKey) =>
        $"{RiparrOptions.SectionName}__{subKey.Replace(":", "__")}";

    /// <summary>The environment variable to show for a settings sub-key: the long name when that one is set,
    /// otherwise the short name when the setting has one, otherwise the long name.</summary>
    public static string EnvVarName(string subKey) => EnvVarName(subKey, Environment.GetEnvironmentVariable);

    /// <inheritdoc cref="EnvVarName(string)"/>
    public static string EnvVarName(string subKey, Func<string, string?> env)
    {
        var longName = LongEnvVarName(subKey);
        if (!string.IsNullOrEmpty(env(longName))) return longName;
        return ShortNames.TryGetValue(subKey, out var shortName) ? shortName : longName;
    }

    /// <summary>Whether an environment variable (long or short name) currently overrides, and therefore locks,
    /// this setting. A blank variable doesn't count: the configuration skips it too (Unraid passes template
    /// variables left empty).</summary>
    public static bool IsEnvLocked(string subKey) => IsEnvLocked(subKey, Environment.GetEnvironmentVariable);

    /// <inheritdoc cref="IsEnvLocked(string)"/>
    public static bool IsEnvLocked(string subKey, Func<string, string?> env) =>
        !string.IsNullOrEmpty(env(LongEnvVarName(subKey)))
        || (ShortNames.TryGetValue(subKey, out var shortName) && !string.IsNullOrEmpty(env(shortName)));
}
