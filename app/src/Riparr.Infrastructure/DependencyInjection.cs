using Microsoft.Extensions.DependencyInjection;
using Riparr.Core.Abstractions;
using Riparr.Infrastructure.Amazon;
using Riparr.Infrastructure.Degraded;
using Riparr.Infrastructure.DiscDb;
using Riparr.Infrastructure.Drives;
using Riparr.Core.Identify;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.MakeMkv;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Promotion;
using Riparr.Infrastructure.Releases;
using Riparr.Infrastructure.Services;
using Riparr.Infrastructure.Tmdb;

namespace Riparr.Infrastructure;

/// <summary>DI wiring for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Register the Riparr infrastructure services. The MakeMKV client + drive service are chosen by
    /// platform: Windows uses CIM enumeration, Linux (the Docker/Unraid runtime) uses
    /// <c>/dev/sr*</c>; any other OS falls back to the degraded-mode (<c>Null*</c>) implementations
    /// so the app reports "no drive" instead of crashing. When <paramref name="useMock"/> is set
    /// (the dev-only <c>Riparr:Mock:Enabled</c> flag), the drive/MakeMKV/DiscDB/Amazon services are
    /// replaced with fixture-driven mocks so the UI can be exercised with no hardware or network.
    /// Options are bound by the host (see Web's <c>Program.cs</c>).
    /// </summary>
    public static IServiceCollection AddRiparrInfrastructure(this IServiceCollection services, bool useMock = false)
    {
        if (useMock)
        {
            // Fixture-driven mocks. The DiscDB + Amazon clients are mocked too (instead of the HTTP
            // clients below) so release resolution is deterministic and offline, and the fixture
            // alone decides whether there's a match.
            services.AddSingleton<MockFixtureProvider>();
            services.AddSingleton<IMakeMkvClient, MockMakeMkvClient>();
            services.AddSingleton<IDriveService, MockDriveService>();
            services.AddSingleton<IDiscDbClient, MockDiscDbClient>();
            services.AddSingleton<IAmazonScraper, MockAmazonScraper>();
        }
        else
        {
            if (OperatingSystem.IsWindows())
            {
                services.AddSingleton<IMakeMkvClient, MakeMkvCliClient>();
                services.AddSingleton<IDriveService, WindowsDriveService>();
            }
            else if (OperatingSystem.IsLinux())
            {
                services.AddSingleton<IMakeMkvClient, MakeMkvCliClient>();
                services.AddSingleton<IDriveService, LinuxDriveService>();
            }
            else
            {
                services.AddSingleton<IMakeMkvClient, NullMakeMkvClient>();
                services.AddSingleton<IDriveService, NullDriveService>();
            }

            // DiscDB + Amazon over HTTP. A browser-like User-Agent + 30s timeout mirror the PS script;
            // Amazon blocks obvious bots, and the scraper detects CAPTCHA walls.
            const string userAgent =
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

            services.AddHttpClient<IDiscDbClient, DiscDbGraphQlClient>(c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
            });
            services.AddHttpClient<IAmazonScraper, AmazonScraper>(c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            });

            // Undo any MakeMKV selection rule stranded by a hard-killed rip. Registered before the worker
            // (hosted services start in registration order) so reconciliation runs before a rip is dequeued.
            // Real-client path only — the mock branch never touches MakeMKV's global settings.
            services.AddHostedService<MakeMkvSelectionReconciler>();
        }

        // Anonymous contribution log upload (no auth — the user creates the contribution in their
        // browser, the app just POSTs the raw log). Longer timeout: logs can be a few MB.
        services.AddHttpClient<IDiscDbContributionClient, DiscDbContributionClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
        });

        // TMDB name→id search (assigning the externalId a contribution needs). Always the real client —
        // it's a plain outbound GET that no-ops without a token, so even mock mode can search once a real
        // token is set, matching how the contribution client is always real.
        services.AddHttpClient<ITmdbClient, TmdbClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
        });

        // Process-lifetime cache so the next disc of a set reuses the first disc's resolved release.
        services.AddSingleton<IReleaseCache, InMemoryReleaseCache>();
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        services.AddScoped<HealthService>();

        // Rip job queue + in-memory store for live jobs, and the single serial worker (which writes each
        // finished job's results back onto its persistent Release).
        services.AddSingleton<IRipJobQueue, ChannelRipJobQueue>();
        services.AddSingleton<IRipJobStore, InMemoryRipJobStore>();
        // Unified system of record: one Release aggregate owns disc metadata for both rip + contribute,
        // and is the durable backing for rip history and the contributions view.
        services.AddSingleton<IReleaseStore, SqliteReleaseStore>();
        services.AddHostedService<RipJobWorker>();
        // Contact sheets (ffmpeg) for identify rips: made after a rip finishes, served by id on
        // /api/media, pruned once their release is promoted or deleted.
        services.AddSingleton<IFrameExtractor, FfmpegFrameExtractor>();
        services.AddSingleton<ISpeechTranscriber, WhisperSpeechTranscriber>();
        services.AddSingleton<ContactSheetService>();
        services.AddHostedService<EvidenceJanitor>();
        // AI-assisted naming ("Suggest names"): one OpenAI-compatible identifier for every provider.
        services.AddSingleton<IDiscIdentifier, OpenAiCompatibleIdentifier>();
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
        services.AddSingleton<DriveMonitor>();
        services.AddHostedService<DriveMonitorWorker>();
        return services;
    }
}
