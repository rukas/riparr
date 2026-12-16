namespace Riparr.Core.Configuration;

/// <summary>
/// Strongly-typed app configuration, bound from the <c>Riparr</c> section (appsettings + env
/// overrides for Docker, e.g. <c>Riparr__MakeMkv__ExecutablePath</c>).
/// </summary>
public sealed class RiparrOptions
{
    public const string SectionName = "Riparr";

    public MakeMkvOptions MakeMkv { get; set; } = new();
    public OutputOptions Output { get; set; } = new();
    public DiscDbOptions DiscDb { get; set; } = new();
    public TmdbOptions Tmdb { get; set; } = new();
    public PlexOptions Plex { get; set; } = new();
    public UpcItemDbOptions UpcItemDb { get; set; } = new();
    public WishListOptions WishList { get; set; } = new();
    public NamingOptions Naming { get; set; } = new();
    public ContributionOptions Contribution { get; set; } = new();
    public TrackSelectionOptions Tracks { get; set; } = new();
    public MonitorOptions Monitor { get; set; } = new();
    public DrivesOptions Drives { get; set; } = new();
    public AgentsOptions Agents { get; set; } = new();
    public MockOptions Mock { get; set; } = new();
    public ToolsOptions Tools { get; set; } = new();
    public AiOptions Ai { get; set; } = new();
    public FeaturesOptions Features { get; set; } = new();
    public ApiOptions Api { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();

    /// <summary>
    /// Folder for app state (the SQLite job-history DB, the settings overrides file). Relative paths
    /// resolve against the working directory. Docker should map a volume here to persist across
    /// container recreation (e.g. <c>Riparr__DataPath=/config</c>).
    /// </summary>
    public string DataPath { get; set; } = "data";
}

/// <summary>
/// Switches for the naming helpers for discs TheDiscDB doesn't know, so each can be turned off on its
/// own (Settings → Features). The local, offline ones default on; AI suggestions (which send data to a
/// provider) are <see cref="AiOptions.Enabled"/>, off by default.
/// </summary>
public sealed class FeaturesOptions
{
    /// <summary>Playlist analysis: badge play-alls, duplicates, region variants, alternate cuts and decoys,
    /// and untick the redundant ones by default on unidentified discs.</summary>
    public bool PlaylistGraph { get; set; } = true;

    /// <summary>Disc labels and menus: Blu-ray authoring labels, disc-library metadata ("disc 1 of 2") and
    /// the DVD menu button → title map, read from the disc.</summary>
    public bool DiscHints { get; set; } = true;

    /// <summary>Contact sheets: 3×3 frame grids of identify rips (needs ffmpeg).</summary>
    public bool ContactSheets { get; set; } = true;

    /// <summary>Dialogue samples for TV-shaped discs (subtitles, or speech when a speech model is set) -
    /// only gathered for AI suggestions, so they also need AI enabled.</summary>
    public bool DialogueSamples { get; set; } = true;

    /// <summary>Rip all of a disc's titles in one MakeMKV run (deleting the unselected ones after) when
    /// that's estimated to be faster than one run per title, each of which rescans the disc.</summary>
    public bool OnePassRipping { get; set; } = true;

    /// <summary>Episode splitting: spot titles that hold several TV episodes back to back and split their
    /// ripped files at the chapter marks where episodes start (needs ffmpeg). The AI look at each mark
    /// also needs AI enabled.</summary>
    public bool EpisodeSplitting { get; set; } = true;
}

/// <summary>
/// AI-assisted naming of unidentified discs. One OpenAI-compatible client serves every backend:
/// <see cref="Provider"/> picks defaults for <see cref="BaseUrl"/>/<see cref="Model"/>/<see cref="RequestsPerMinute"/>
/// (see <c>AiProviders</c>); "Custom" covers any other OpenAI-compatible server. Nothing is sent
/// anywhere until the user asks for suggestions, unless <see cref="AutoSuggest"/> is on.
/// </summary>
public sealed class AiOptions
{
    public bool Enabled { get; set; }

    /// <summary>"Gemini" (default), "OpenAI" or "Custom".</summary>
    public string Provider { get; set; } = "Gemini";

    /// <summary>OpenAI-compatible base URL; blank uses the provider's.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>API key; blank falls back to the provider's usual environment variable
    /// (<c>GEMINI_API_KEY</c> / <c>OPENAI_API_KEY</c>).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Model id; blank uses the provider's default.</summary>
    public string? Model { get; set; }

    /// <summary>"none", "minimal", "low", "medium", "high"; blank leaves the model's default.</summary>
    public string? ReasoningEffort { get; set; } = "low";

    /// <summary>Client-side request pacing; 0 uses the provider's default.</summary>
    public int RequestsPerMinute { get; set; }

    /// <summary>Suggest names automatically after an identify rip's contact sheets are made, filling blank
    /// names whose suggestion reaches <see cref="AutoApplyConfidence"/>. Off: only the button sends anything.</summary>
    public bool AutoSuggest { get; set; }

    /// <summary>Minimum confidence (0-1) for an automatic suggestion to fill a blank name. 0.8 is where the
    /// review screen marks a suggestion as confident.</summary>
    public double AutoApplyConfidence { get; set; } = DefaultAutoApplyConfidence;

    public const double DefaultAutoApplyConfidence = 0.8;

    /// <summary>Whisper model for transcribing episode-length titles that have no subtitles ("base.en",
    /// "small.en", "tiny.en", …). Runs locally; the model (~75-500 MB) downloads once into
    /// <c>{DataPath}/models</c>. Blank = off.</summary>
    public string? SpeechModel { get; set; }
}

/// <summary>External tools Riparr shells out to besides MakeMKV.</summary>
public sealed class ToolsOptions
{
    /// <summary>Path to <c>ffmpeg</c> (contact sheets). Blank looks it up on PATH; <c>ffprobe</c> is
    /// expected next to it. The Docker image installs both.</summary>
    public string? FfmpegPath { get; set; }
}

public sealed class MakeMkvOptions
{
    /// <summary>
    /// Path to <c>makemkvcon</c>. When unset, the client resolves it per platform
    /// (<c>makemkvcon64.exe</c> on Windows, <c>makemkvcon</c> on Linux).
    /// </summary>
    public string? ExecutablePath { get; set; }

    /// <summary>MakeMKV <c>--minlength</c> in seconds. Ports the script's <c>-MinLength</c> (default 20).</summary>
    public int MinLengthSeconds { get; set; } = 20;
}

public sealed class OutputOptions
{
    /// <summary>Movie library root - the folder Plex/Jellyfin watches for movies. Must already exist
    /// (never auto-created, so a typo can't silently build a library the media server never sees).
    /// Docker maps <c>/movies</c>.</summary>
    public string MoviesPath { get; set; } = "Output/Movies";

    /// <summary>TV library root - the folder Plex/Jellyfin watches for series. Same existence rule as
    /// <see cref="MoviesPath"/>. Docker maps <c>/tv</c>.</summary>
    public string SeriesPath { get; set; } = "Output/TV";

    /// <summary>Staging root for identify-mode rips (unmatched discs, title-number filenames). Temp
    /// space - auto-created; files leave it via "Promote to library". Docker maps <c>/identify</c>.</summary>
    public string IdentifyPath { get; set; } = "Output/_identify";

    /// <summary>Whether to skip downloading the cover image (front.jpg) into the rip folder.</summary>
    public bool SkipCoverImageCopy { get; set; }

    /// <summary>
    /// Free space (in GB) that must remain on the target volume after a rip. The pre-rip check requires
    /// free space ≥ this disc's selected titles + the bytes still to be written by in-progress rips on
    /// the same volume + this floor. <c>0</c> disables the floor (a rip that literally won't fit is still
    /// blocked).
    /// </summary>
    public double MinFreeSpaceGb { get; set; }
}

public sealed class DiscDbOptions
{
    public string ApiUrl { get; set; } = "https://thediscdb.com/graphql/";
    public string ImageBaseUrl { get; set; } = "https://thediscdb.com/images/";

    /// <summary>Periodically re-query TheDiscDB for unidentified releases' content hashes, so a disc
    /// somebody contributes after we ripped it still picks up its catalogue names automatically.</summary>
    public bool RecheckEnabled { get; set; } = true;

    /// <summary>Hours between scheduled re-checks. Clamped to ≥ 1; keep it generous - TheDiscDB is a
    /// small community service, and a new contribution appearing is a rare event.</summary>
    public int RecheckIntervalHours { get; set; } = 12;
}

/// <summary>
/// Direct access to TheMovieDB's search API, used to look a title's TMDB id up by name when assigning
/// the <c>externalId</c> a contribution needs. This is separate from TheDiscDB's <c>externalData</c>
/// proxy (which resolves an id you already have) - searching by name requires TMDB's own API, so it
/// needs a credential. The token is free to register (themoviedb.org → Settings → API → create a v4
/// "API Read Access Token"). Entirely optional: with no token the search box is hidden and the manual
/// id/URL entry still works everywhere.
/// </summary>
public sealed class TmdbOptions
{
    /// <summary>
    /// The v4 "API Read Access Token" (a long JWT), sent as <c>Authorization: Bearer</c>. Empty disables
    /// the "Search TMDB by name" affordance; pasting one turns it on with no restart (reload on save).
    /// </summary>
    public string ApiReadAccessToken { get; set; } = "";

    /// <summary>TMDB REST v3 base (the v4 token authenticates the same <c>/3</c> endpoints).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.themoviedb.org/3";

    /// <summary>Base for poster thumbnails; <c>w92</c> is the smallest size, enough for a result-list thumb.</summary>
    public string ImageBaseUrl { get; set; } = "https://image.tmdb.org/t/p/w92";
}

/// <summary>
/// Read-only access to a Plex Media Server, so the library search can say which titles (and in which
/// resolutions) are already in Plex. Riparr only reads the library - it never changes anything in Plex.
/// Blank <see cref="BaseUrl"/> or <see cref="Token"/> leaves Plex out of the search.
/// </summary>
public sealed class PlexOptions
{
    /// <summary>The server's address as Riparr can reach it, e.g. <c>http://192.168.1.10:32400</c>.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>An <c>X-Plex-Token</c> for an account that can see the libraries.</summary>
    public string Token { get; set; } = "";

    /// <summary>Minutes between library refreshes. Clamped to ≥ 1; a refresh is one request per library.</summary>
    public int RefreshMinutes { get; set; } = 10;

    /// <summary>This Riparr's identity to Plex (<c>X-Plex-Client-Identifier</c>): made once, at the first "Sign in
    /// with Plex", and kept so Plex lists Riparr as one device under Authorized Devices.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>The plex.tv account token from "Sign in with Plex". Usually the same as <see cref="Token"/>, but a
    /// shared server has its own token, which can't read the account's Watchlist.</summary>
    public string AccountToken { get; set; } = "";

    /// <summary>Plex Discover, where the Watchlist lives (the same unofficial endpoints Overseerr uses).</summary>
    public string DiscoverBaseUrl { get; set; } = "https://discover.provider.plex.tv";
}

/// <summary>
/// UPCitemdb, which names the product behind a UPC that TheDiscDB doesn't know (a title to start the TMDB search
/// from). With no key Riparr uses the free trial endpoint: no sign-up, about 100 lookups a day per IP address.
/// </summary>
public sealed class UpcItemDbOptions
{
    /// <summary>A paid plan's key. Blank uses the free trial endpoint.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>The <c>key_type</c> header sent with <see cref="ApiKey"/>; UPCitemdb's plans use <c>3scale</c>.</summary>
    public string KeyType { get; set; } = "3scale";

    public string BaseUrl { get; set; } = "https://api.upcitemdb.com/prod";
}

/// <summary>Where the wish list gets its items, besides the ones added in Riparr.</summary>
public sealed class WishListOptions
{
    /// <summary>Treat the signed-in Plex account's Watchlist as part of the wish list (read-only).</summary>
    public bool UsePlexWatchlist { get; set; }

    /// <summary>Take an item off the Plex Watchlist once it's owned. Off by default: people also use the
    /// Watchlist for "watch this", not just "buy this".</summary>
    public bool RemoveFromPlexWatchlistWhenOwned { get; set; }
}

/// <summary>
/// Settings for contributing disc data back to TheDiscDB. The contribution mutations are bound to the
/// logged-in Identity user (an admin-minted API key carries no user identity, so it can't own a
/// contribution), which is why automated submission replays the browser session cookie
/// (<see cref="AuthCookie"/>). Without a cookie the UI falls back to the guided hand-off and only
/// automates the one anonymous step: uploading the raw MakeMKV log.
/// <see cref="BaseUrl"/> is the site host used for the deep link, the contribution GraphQL endpoint
/// (<see cref="GraphQlUrl"/>), and to reconstruct the log-upload URL from the contribution/disc ids.
/// </summary>
public sealed class ContributionOptions
{
    public string BaseUrl { get; set; } = "https://thediscdb.com";

    /// <summary>
    /// The raw <c>.AspNetCore.Identity.Application</c> cookie value, captured from a logged-in
    /// thediscdb.com browser session and replayed on the authenticated contribution mutations. Empty
    /// when the user hasn't configured it (automated submit is then unavailable). Expires periodically
    /// - a 302/401 from the server means it needs re-pasting.
    /// </summary>
    public string AuthCookie { get; set; } = "";

    /// <summary>
    /// Shared secret the browser-extension cookie-sync endpoint (<c>POST /api/contribution/cookie</c>)
    /// requires in the <c>X-Riparr-Token</c> header. Empty disables the endpoint (returns 403), so the
    /// cookie-push path is opt-in - upgrading Riparr never silently opens a write surface.
    /// </summary>
    public string CookieSyncToken { get; set; } = "";

    /// <summary>The contribution GraphQL endpoint, derived from <see cref="BaseUrl"/>
    /// (e.g. <c>https://thediscdb.com/graphql/contributions</c>).</summary>
    public string GraphQlUrl => $"{BaseUrl.TrimEnd('/')}/graphql/contributions";

    /// <summary>When the browser extension successfully pushed a session cookie last.</summary>
    public DateTimeOffset? CookieLastSyncedAt { get; set; }
}

/// <summary>
/// Disc-insertion monitoring. When enabled, a background worker polls the optical drives, and a
/// newly inserted disc is identified (content-hash lookup against TheDiscDB) and - with
/// <see cref="AutoScan"/> - immediately scanned with MakeMKV, so the Review screen is one click
/// away by the time the user reaches the browser. Works per drive, so multi-drive hosts can have
/// several discs detected/scanned/ripping at once.
/// </summary>
public sealed class MonitorOptions
{
    /// <summary>Poll the drives in the background for disc insertion/removal. Off, detection still
    /// runs while the scan page is open (the page polls), just not in the background.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between drive polls. Clamped to ≥ 1. The probe is cheap (no disc read).</summary>
    public int PollSeconds { get; set; } = 3;

    /// <summary>Automatically run the full MakeMKV scan when a disc is detected. Off, detection still
    /// shows the disc on the drive board and scanning becomes a per-drive button.</summary>
    public bool AutoScan { get; set; } = true;
}

/// <summary>
/// Which machines' drives Riparr uses. Read once at startup (appsettings or environment, like Mock).
/// </summary>
public sealed class DrivesOptions
{
    /// <summary>Use this server's own optical drives. Turn it off on a server with none (a Docker
    /// container whose drives are all on Riparr Agents), so it doesn't look for any.</summary>
    public bool Local { get; set; } = true;
}

/// <summary>
/// Riparr Agents: small apps on other PCs that own those PCs' drives and MakeMKV, so this server can rip
/// from them. <see cref="Enabled"/> is read once at startup (appsettings or environment, like Mock).
/// </summary>
public sealed class AgentsOptions
{
    /// <summary>Accept agent connections (the <c>/agent/hub</c> hub and the upload endpoint).</summary>
    public bool Enabled { get; set; }
}

/// <summary>Which subtitle languages are kept by default.</summary>
public enum SubtitleMode
{
    /// <summary>No subtitles.</summary>
    None,

    /// <summary>Subtitles in the preferred languages.</summary>
    Preferred,

    /// <summary>Every subtitle language on the disc.</summary>
    All,
}

/// <summary>
/// Defaults for which audio/subtitle <em>languages</em> a rip keeps. Selection is by language (and
/// track type) because that's what <c>makemkvcon</c> can actually express - its default-selection
/// string operates on track attributes, not individual tracks, so within-language distinctions
/// (commentary, embedded cores, forced subs) can't be toggled from the CLI (that's a MakeMKV-GUI-only
/// capability). These seed the per-title language checkboxes on the Review screen; the user's final
/// choice is what rips.
/// </summary>
public sealed class TrackSelectionOptions
{
    /// <summary>Keep every audio and subtitle language on the disc, ignoring the preferences below.</summary>
    public bool SelectAllLanguages { get; set; }

    /// <summary>Comma/space-separated ISO 639-2 codes (e.g. <c>eng, jpn</c>). Empty keeps every language.</summary>
    public string PreferredAudioLanguages { get; set; } = "eng";

    /// <summary>Keep audio tracks that carry no language tag (often the only track on the disc).</summary>
    public bool KeepUnknownLanguageAudio { get; set; } = true;

    /// <summary>Default subtitle policy.</summary>
    public SubtitleMode SubtitleMode { get; set; } = SubtitleMode.Preferred;

    /// <summary>Comma/space-separated ISO 639-2 codes for subtitles. Empty keeps every language.</summary>
    public string PreferredSubtitleLanguages { get; set; } = "eng";
}

/// <summary>
/// Developer-only mock mode. When <see cref="Enabled"/>, the drive + MakeMKV + DiscDB
/// services are replaced with fixture-driven mocks so the whole scan → rip → history → contribute
/// UI can be walked through in seconds with no hardware, no network, and no real rips. Selected at
/// startup (the services are singletons), so toggling requires a restart. Defaults to on in
/// <c>appsettings.Development.json</c> and off in <c>appsettings.json</c>.
/// </summary>
public sealed class MockOptions
{
    /// <summary>Replace real drive/MakeMKV/DiscDB services with fixture-driven mocks.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Fixture JSON path. Relative paths resolve against <see cref="RiparrOptions.DataPath"/>. When
    /// the file is absent or invalid, a built-in default fixture is used.
    /// </summary>
    public string? FixturePath { get; set; } = "mock-disc.json";

    /// <summary>Seconds the fake rip streams progress per title, so the progress bars are visible.</summary>
    public int RipSeconds { get; set; } = 3;

    /// <summary>
    /// With no fixture file, give the drives the agent's built-in discs (two other films) instead of the
    /// server's two-disc set, so a mock agent's drives don't show the same release as the server's.
    /// </summary>
    public bool AgentDrives { get; set; }
}

/// <summary>
/// The status API (<c>/api/v1/*</c>) that the Home Assistant integration reads. Off until a key is set:
/// with no <see cref="Key"/> the endpoints answer 404, so updating Riparr never opens an endpoint nobody
/// asked for.
/// </summary>
public sealed class ApiOptions
{
    /// <summary>Shared secret sent in the <c>X-Api-Key</c> header. Blank disables the API.</summary>
    public string? Key { get; set; }
}

/// <summary>How people sign in to Riparr's own pages.</summary>
public enum AuthMethod
{
    /// <summary>No sign-in: anyone who can reach Riparr can use it. The default, so an upgrade never locks
    /// anyone out; it stays this way until someone sets sign-in up.</summary>
    None,

    /// <summary>A sign-in page and a cookie.</summary>
    Forms,
}

/// <summary>
/// Sign-in for the web UI and the endpoints it uses. The status API, agents and the browser extension keep
/// their own keys (<see cref="ApiOptions.Key"/>, pairing tokens, <see cref="ContributionOptions.CookieSyncToken"/>)
/// whatever this is set to.
/// </summary>
public sealed class AuthOptions
{
    /// <summary>
    /// <see cref="AuthMethod.Forms"/> asks for the account's password; it takes effect once there is an account
    /// (until then the pages go to the setup page). <c>AUTH_METHOD=None</c> is the way back in when locked out.
    /// </summary>
    public AuthMethod Method { get; set; } = AuthMethod.None;

    /// <summary>Set on a new install's first start: the pages go to the setup page until sign-in is set up or skipped.</summary>
    public bool SetupPending { get; set; }

    /// <summary>The "anyone can use Riparr" notice was dismissed.</summary>
    public bool BannerDismissed { get; set; }

    /// <summary>
    /// Don't ask for sign-in from addresses on the home network (private and loopback addresses). A request that
    /// came through a proxy Riparr doesn't trust (it still carries forwarding headers) never counts as local.
    /// </summary>
    public bool SkipForLocalAddresses { get; set; }

    /// <summary>
    /// The reverse proxies (addresses or networks, such as <c>172.18.0.0/16</c>, comma separated) whose
    /// <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> Riparr believes: the client's real address (for the
    /// sign-in lockout and <see cref="SkipForLocalAddresses"/>) and whether it used https. Empty: none.
    /// </summary>
    public string TrustedProxies { get; set; } = "";

    public PlexAuthOptions Plex { get; set; } = new();
}

/// <summary>
/// "Sign in with Plex", beside the password. The owner links their Plex account in Settings; other Plex
/// accounts can be let in by name or email. Everyone who signs in can do everything: there are no roles.
/// </summary>
public sealed class PlexAuthOptions
{
    public bool Enabled { get; set; }

    /// <summary>The linked owner's Plex account id, and their Plex username (for display).</summary>
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";

    /// <summary>Other Plex accounts let in: usernames or emails, comma separated.</summary>
    public string AllowedUsers { get; set; } = "";
}
