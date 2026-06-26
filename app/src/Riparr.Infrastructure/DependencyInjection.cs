using Microsoft.Extensions.DependencyInjection;
using Riparr.Core.Abstractions;
using Riparr.Infrastructure.Amazon;
using Riparr.Infrastructure.Degraded;
using Riparr.Infrastructure.DiscDb;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.History;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.MakeMkv;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure;

/// <summary>DI wiring for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Register the Riparr infrastructure services. The MakeMKV client + drive service are chosen by
    /// platform: Windows uses CIM enumeration, Linux (the Docker/Unraid runtime) uses
    /// <c>/dev/sr*</c>; any other OS falls back to the degraded-mode (<c>Null*</c>) implementations
    /// so the app reports "no drive" instead of crashing. Options are bound by the host (see Web's
    /// <c>Program.cs</c>).
    /// </summary>
    public static IServiceCollection AddRiparrInfrastructure(this IServiceCollection services)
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

        // Process-lifetime cache so the next disc of a set reuses the first disc's resolved release.
        services.AddSingleton<IReleaseCache, InMemoryReleaseCache>();
        services.AddScoped<ReleaseResolver>();
        services.AddScoped<ScanService>();
        services.AddScoped<HealthService>();

        // Rip job queue + in-memory store for live jobs, SQLite store for durable history, and the
        // single serial worker (which records each finished job to history).
        services.AddSingleton<IRipJobQueue, ChannelRipJobQueue>();
        services.AddSingleton<IRipJobStore, InMemoryRipJobStore>();
        services.AddSingleton<IRipHistoryStore, SqliteRipHistoryStore>();
        services.AddHostedService<RipJobWorker>();
        return services;
    }
}
