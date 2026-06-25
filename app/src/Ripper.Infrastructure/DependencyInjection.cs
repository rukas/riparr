using Microsoft.Extensions.DependencyInjection;
using Ripper.Core.Abstractions;
using Ripper.Infrastructure.Degraded;
using Ripper.Infrastructure.Drives;
using Ripper.Infrastructure.MakeMkv;
using Ripper.Infrastructure.Services;

namespace Ripper.Infrastructure;

/// <summary>DI wiring for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Register the Ripper infrastructure services. On Windows, wires the real MakeMKV client and
    /// the CIM-based drive service; otherwise falls back to the degraded-mode (<c>Null*</c>)
    /// implementations (Linux support lands in Session 13). DiscDB + Amazon stay <c>Null*</c> until
    /// Session 8. Options are bound by the host (see Web's <c>Program.cs</c>).
    /// </summary>
    public static IServiceCollection AddRipperInfrastructure(this IServiceCollection services)
    {
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IMakeMkvClient, MakeMkvCliClient>();
            services.AddSingleton<IDriveService, WindowsDriveService>();
        }
        else
        {
            services.AddSingleton<IMakeMkvClient, NullMakeMkvClient>();
            services.AddSingleton<IDriveService, NullDriveService>();
        }

        services.AddSingleton<IDiscDbClient, NullDiscDbClient>();
        services.AddSingleton<IAmazonScraper, NullAmazonScraper>();
        services.AddScoped<HealthService>();
        return services;
    }
}
