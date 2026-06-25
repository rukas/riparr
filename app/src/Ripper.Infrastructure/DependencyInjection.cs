using Microsoft.Extensions.DependencyInjection;
using Ripper.Core.Abstractions;
using Ripper.Infrastructure.Degraded;
using Ripper.Infrastructure.Services;

namespace Ripper.Infrastructure;

/// <summary>DI wiring for the infrastructure layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Register the Ripper infrastructure services. Session 6 wires the degraded-mode
    /// (<c>Null*</c>) implementations; Session 7 swaps in the platform drive service and the real
    /// MakeMKV client. Options are bound by the host (see Web's <c>Program.cs</c>).
    /// </summary>
    public static IServiceCollection AddRipperInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<IDriveService, NullDriveService>();
        services.AddSingleton<IMakeMkvClient, NullMakeMkvClient>();
        services.AddSingleton<IDiscDbClient, NullDiscDbClient>();
        services.AddSingleton<IAmazonScraper, NullAmazonScraper>();
        services.AddScoped<HealthService>();
        return services;
    }
}
