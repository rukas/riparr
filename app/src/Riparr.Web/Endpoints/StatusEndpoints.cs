using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Status;
using Riparr.Infrastructure.Status;

namespace Riparr.Web.Endpoints;

/// <summary>
/// The status API the Home Assistant integration reads: <c>GET /api/v1/status</c> (one snapshot) and
/// <c>GET /api/v1/events</c> (a Server-Sent Events stream of the snapshot plus lifecycle events). Off
/// (404) until <c>Api:Key</c> is set; then every request needs that key in <c>X-Api-Key</c> (401 without).
/// The controls (eject, scan, rip, cancel, pause) are in <see cref="ControlEndpoints"/>.
/// </summary>
public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this WebApplication app)
    {
        // Plain status codes, not the Blazor Not Found / error HTML, as on the other API groups.
        var api = app.MapGroup("/api/v1")
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .DisableAntiforgery()
            .AddEndpointFilter(async (context, next) =>
            {
                var options = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<RiparrOptions>>();
                var presented = context.HttpContext.Request.Headers[ApiKeyCheck.HeaderName].ToString();
                return ApiKeyCheck.Check(options.CurrentValue.Api.Key, presented) switch
                {
                    ApiAccess.Disabled => Results.NotFound(),
                    ApiAccess.Denied => Results.Unauthorized(),
                    _ => await next(context),
                };
            });

        api.MapGet("/status", async (StatusSnapshotService snapshots, CancellationToken ct) =>
            Results.Text(StatusJson.Serialize(await snapshots.GetAsync(ct)), "application/json"));

        api.MapGet("/events", (StatusStream stream, HttpContext http, CancellationToken ct) =>
        {
            // Proxies (nginx, Unraid's reverse proxies) buffer responses by default, which would hold events back.
            http.Response.Headers["X-Accel-Buffering"] = "no";
            return TypedResults.ServerSentEvents(ToSse(stream, ct));
        });

        api.MapControlEndpoints();
    }

    private static async IAsyncEnumerable<SseItem<string>> ToSse(StatusStream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in stream.RunAsync(ct))
            yield return new SseItem<string>(item.Json, item.Event);
    }
}
