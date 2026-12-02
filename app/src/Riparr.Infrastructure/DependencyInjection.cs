using Microsoft.Extensions.DependencyInjection;
using Riparr.Core.Abstractions;
using Riparr.Infrastructure.Agents;
using Riparr.Infrastructure.Configuration;
using Riparr.Infrastructure.Covers;
using Riparr.Infrastructure.Degraded;
using Riparr.Infrastructure.DiscDb;
using Riparr.Infrastructure.Drives;
using Riparr.Core.Identify;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Library;
using Riparr.Infrastructure.MakeMkv;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Plex;
using Riparr.Infrastructure.Promotion;
using Riparr.Infrastructure.Releases;
using Riparr.Infrastructure.Services;
using Riparr.Infrastructure.Status;
using Riparr.Infrastructure.Tmdb;

namespace Riparr.Infrastructure;

/// <summary>DI wiring for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Register the Riparr infrastructure services. This server's own MakeMKV client + drive service are
    /// chosen by platform: Windows uses CIM enumeration, Linux (the Docker/Unraid runtime) uses
    /// <c>/dev/sr*</c>; any other OS falls back to the degraded-mode (<c>Null*</c>) implementations
    /// so the app reports "no drive" instead of crashing. When <paramref name="useMock"/> is set
    /// (the dev-only <c>Riparr:Mock:Enabled</c> flag), the drive/MakeMKV/DiscDB services are
    /// replaced with fixture-driven mocks so the UI can be exercised with no hardware or network.
    /// <para>
    /// The rest of the app sees drives through <see cref="DriveRouter"/>, which joins this server's drives
    /// (unless <paramref name="localDrives"/> is off, <c>Riparr:Drives:Local</c>) with any Riparr Agent's.
    /// </para>
    /// Options are bound by the host (see Web's <c>Program.cs</c>).
    /// </summary>
    public static IServiceCollection AddRiparrInfrastructure(
        this IServiceCollection services, bool useMock = false, bool localDrives = true)
    {
        if (useMock)
        {
            // Fixture-driven mocks. The DiscDB client is mocked too (instead of the HTTP client
            // below) so release resolution is deterministic and offline, and the fixture
            // alone decides whether there's a match.
            services.AddSingleton<MockFixtureProvider>();
            AddLocalDrives<MockDriveService, MockMakeMkvClient>(services);
            services.AddSingleton<IDiscDbClient, MockDiscDbClient>();
        }
        else
        {
            if (OperatingSystem.IsWindows())
                AddLocalDrives<WindowsDriveService, MakeMkvCliClient>(services);
            else if (OperatingSystem.IsLinux())
                AddLocalDrives<LinuxDriveService, MakeMkvCliClient>(services);
            else
                AddLocalDrives<NullDriveService, NullMakeMkvClient>(services);

            // DiscDB over HTTP.
            services.AddHttpClient<IDiscDbClient, DiscDbGraphQlClient>(c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
            });

            // Undo any MakeMKV selection rule stranded by a hard-killed rip. Registered before the worker
            // (hosted services start in registration order) so reconciliation runs before a rip is dequeued.
            // Real-client path only - the mock branch never touches MakeMKV's global settings - and only
            // when this server rips from its own drives.
            if (localDrives) services.AddHostedService<MakeMkvSelectionReconciler>();
        }

        // Every machine's drives behind one IDriveService/IMakeMkvClient, under numbers that stick.
        services.AddSingleton<IDriveRegistryStore, SqliteDriveRegistryStore>();
        services.AddSingleton<DriveRegistry>();
        services.AddSingleton(sp => new DriveSourceCatalog(localDrives
            ? DriveSource.Local(sp.GetRequiredService<LocalDrives>().Drives, sp.GetRequiredService<LocalDrives>().MakeMkv)
            : null));
        services.AddSingleton<DriveRouter>();
        services.AddSingleton<IDriveService>(sp => sp.GetRequiredService<DriveRouter>());
        services.AddSingleton<IMakeMkvClient>(sp => sp.GetRequiredService<DriveRouter>());
        // Riparr Agents (other PCs' drives). Always registered so pages can read the pairings. A paired agent's drives
        // only reach the board once it connects, which needs the hub: the web host registers the hub's invoker (in
        // place of this null one) when Agents:Enabled is on.
        services.AddSingleton<SqliteAgentStore>();
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IAgentInvoker, NullAgentInvoker>();

        // Anonymous contribution log upload (no auth - the user creates the contribution in their
        // browser, the app just POSTs the raw log). Longer timeout: logs can be a few MB.
        // No auto-redirect: an expired session cookie comes back as a 302 to /Account/Login, which the
        // client must see as-is. Following it lands on the login page's HTML (a 200), which then fails
        // JSON parsing with "'<' is an invalid start of a value" instead of reporting the expired cookie.
        services.AddHttpClient<IDiscDbContributionClient, DiscDbContributionClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        // TMDB name→id search (assigning the externalId a contribution needs). Always the real client -
        // it's a plain outbound GET that no-ops without a token, so even mock mode can search once a real
        // token is set, matching how the contribution client is always real.
        services.AddHttpClient<ITmdbClient, TmdbClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
        });

        // Plex, read-only: the library index (refreshed in the background) answers "is it in Plex?" for the
        // library search. Always the real client - it no-ops until an address and token are set.
        services.AddHttpClient<IPlexClient, PlexClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        // "Sign in with Plex" (plex.tv's PIN flow), as Overseerr and Tautulli do it.
        services.AddHttpClient<PlexAccountClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddSingleton<PlexLibraryIndex>();
        // The Plex Watchlist (plex.tv Discover), an optional extra source for the wish list.
        services.AddHttpClient<PlexWatchlistClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddSingleton<PlexWatchlist>();
        services.AddHostedService<PlexLibraryWorker>();
        services.AddScoped<LibrarySearchService>();
        // The wish list (titles wanted, checked when a scan comes up) and its background tick-off.
        services.AddSingleton<IWishListStore, SqliteWishListStore>();
        services.AddSingleton<WishListService>();
        services.AddHostedService<WishListWorker>();
        // UPCitemdb: names a UPC TheDiscDB doesn't know (free trial endpoint without a key; cached per UPC). A
        // singleton, so a rate-limit hold applies to every caller.
        services.AddHttpClient(nameof(UpcItemDbClient), c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<IUpcLookupClient>(sp => new UpcItemDbClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(UpcItemDbClient)),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Riparr.Core.Configuration.RiparrOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<UpcItemDbClient>>()));

        // Cover photos (front and back of the box) as files under the data folder, and the barcode reader the
        // search scanner and the back-cover photo use.
        services.AddSingleton<ICoverStore, FileCoverStore>();
        services.AddSingleton<IBarcodeDecoder, ZxingBarcodeDecoder>();
        services.AddHostedService<CoverMaintenanceWorker>();

        // Process-lifetime cache so the next disc of a set reuses the first disc's resolved release.
        services.AddSingleton<IReleaseCache, InMemoryReleaseCache>();
        services.AddSingleton<DiscMatchFinder>();
        services.AddSingleton<Riparr.Infrastructure.Releases.ReleaseDiscMover>();
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        services.AddScoped<HealthService>();
        // The Docker entrypoint's record of the last MakeMKV install (null outside Docker).
        services.AddSingleton<Riparr.Infrastructure.MakeMkv.MakeMkvInstallStatusStore>();

        // Rip job queue + in-memory store for live jobs, and the single serial worker (which writes each
        // finished job's results back onto its persistent Release).
        services.AddSingleton<IRipJobQueue, ChannelRipJobQueue>();
        services.AddSingleton<IRipJobStore, InMemoryRipJobStore>();
        // Holds queued rips while paused (Home Assistant's pause switch, the Rips page).
        services.AddSingleton<RipQueuePause>();
        // Unified system of record: one Release aggregate owns disc metadata for both rip + contribute,
        // and is the durable backing for rip history and the contributions view.
        services.AddSingleton<IReleaseStore, SqliteReleaseStore>();
        services.AddHostedService<RipJobWorker>();
        // Contact sheets (ffmpeg) for identify rips: made after a rip finishes, served by id on
        // /api/media, pruned once their release is promoted or deleted.
        services.AddSingleton<FfmpegFrameExtractor>();
        services.AddSingleton<IFrameExtractor>(sp => sp.GetRequiredService<FfmpegFrameExtractor>());
        // Episode splitting: titles holding several episodes are split at chapter marks after the rip.
        services.AddSingleton<IEpisodeSplitTools>(sp => sp.GetRequiredService<FfmpegFrameExtractor>());
        services.AddSingleton<ISplitBoundaryJudge, OpenAiSplitBoundaryJudge>();
        services.AddSingleton<EpisodeSplitService>();
        services.AddSingleton<ISpeechTranscriber, WhisperSpeechTranscriber>();
        services.AddSingleton<ContactSheetService>();
        services.AddHostedService<EvidenceJanitor>();
        // AI-assisted naming ("Suggest names"): one OpenAI-compatible identifier for every provider.
        services.AddSingleton<IDiscIdentifier, OpenAiCompatibleIdentifier>();
        // "Check release details": the release's fields against TheDiscDB's rules (text only, on request).
        services.AddSingleton<IReleaseDetailsChecker, ReleaseDetailsChecker>();
        services.AddSingleton<AiIdentifyService>();
        // Moves named identify rips from staging into the library ("Promote to library" on /contributions).
        // Plain file+store I/O, so it works in mock mode too.
        services.AddSingleton<PromotionService>();
        // Polls TheDiscDB for submitted contributions being imported (Submitted → Imported on
        // /contributions). Singleton so its throttle window spans circuits.
        services.AddSingleton<ContributionImportChecker>();
        // Re-checks unidentified releases against TheDiscDB by content hash (someone else may have
        // contributed the disc since we ripped it). Singleton for the same cross-circuit throttle +
        // Changed event; the hosted worker drives it on an interval.
        services.AddSingleton<DiscDbRecheckService>();
        services.AddHostedService<DiscDbRecheckWorker>();
        // Disc-insertion monitor: detects a newly inserted disc on any drive, identifies it by
        // content hash, and auto-runs the MakeMKV scan so the Review screen is a click away. The
        // singleton holds the shared drive board; the worker polls it. Platform-agnostic (it works
        // through IDriveService), so it runs in mock and degraded modes too.
        services.AddSingleton<IDriveAliasStore, SqliteDriveAliasStore>();
        services.AddSingleton<IDriveOrderStore, SqliteDriveOrderStore>();
        services.AddSingleton<DriveMonitor>();
        services.AddHostedService<DriveMonitorWorker>();
        // Status API for Home Assistant (/api/v1/status + the /api/v1/events stream): the hub fans events out
        // to open streams, the bridge turns drive-board changes into events, the worker publishes rip events.
        services.AddSingleton<RiparrEventHub>();
        // The release background work the API reports as tasks (and counts toward "busy").
        services.AddSingleton<IReleaseTaskSource>(sp => sp.GetRequiredService<AiIdentifyService>());
        services.AddSingleton<IReleaseTaskSource>(sp => sp.GetRequiredService<ContactSheetService>());
        services.AddSingleton<IReleaseTaskSource>(sp => sp.GetRequiredService<EpisodeSplitService>());
        services.AddSingleton<IReleaseTaskSource>(sp => sp.GetRequiredService<PromotionService>());
        services.AddSingleton<StatusSnapshotService>();
        services.AddTransient<StatusStream>();
        services.AddHostedService<StatusEventsBridge>();
        return services;
    }

    // This server's own drive service and MakeMKV client, kept as concrete singletons (the router reaches them
    // through LocalDrives, nothing else resolves them as the interfaces).
    private static void AddLocalDrives<TDrives, TMakeMkv>(IServiceCollection services)
        where TDrives : class, IDriveService
        where TMakeMkv : class, IMakeMkvClient
    {
        services.AddSingleton<TDrives>();
        services.AddSingleton<TMakeMkv>();
        services.AddSingleton(sp => new LocalDrives(sp.GetRequiredService<TDrives>(), sp.GetRequiredService<TMakeMkv>()));
    }
}

/// <summary>This server's own drive service and MakeMKV client, before the router joins them with agents'.</summary>
public sealed record LocalDrives(IDriveService Drives, IMakeMkvClient MakeMkv);
