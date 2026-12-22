using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Riparr.Core.Agents;
using Riparr.Infrastructure.Agents;
using Riparr.Web.Auth;

namespace Riparr.Web.Agents;

/// <summary>
/// Everything under <c>/agent</c>: the hub and the upload endpoint, behind the agent's pairing token
/// (<c>Authorization: Bearer</c>, or <c>access_token</c> in the query, which is how SignalR sends it on a
/// WebSocket). Uploads write into the rip's staging folder as <c>{file}.part</c>, resumably: <c>HEAD</c> says
/// how much is there, and each <c>PUT</c> carries a <c>Content-Range</c> that must start exactly there. A
/// complete file is renamed to MakeMKV's own name, which is when the rip worker can see it.
/// </summary>
public static partial class AgentEndpoints
{
    internal const string AgentItem = "riparr.agent";

    /// <summary>The paired agent an authenticated request belongs to.</summary>
    public static AgentPairing? AgentOf(HttpContext context) => context.Items[AgentItem] as AgentPairing;

    /// <summary>Hub size limits and the agent services the web host provides.</summary>
    public static IServiceCollection AddRiparrAgentHub(this IServiceCollection services)
    {
        services.AddSignalR().AddHubOptions<AgentHub>(o =>
        {
            // A disc's structure and MakeMKV's raw scan output come back as single messages.
            o.MaximumReceiveMessageSize = 32 * 1024 * 1024;
            o.EnableDetailedErrors = true;
        });
        services.AddSingleton<IAgentInvoker, HubAgentInvoker>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AgentTokenAuthenticationHandler>(RiparrAuth.AgentScheme, null);
        services.AddAuthorizationBuilder()
            .AddPolicy(RiparrAuth.AgentPolicy, p => p.AddAuthenticationSchemes(RiparrAuth.AgentScheme).RequireAuthenticatedUser());
        return services;
    }

    public static void MapAgentEndpoints(this WebApplication app)
    {
        // Every /agent request needs the agent's pairing token (AgentTokenAuthenticationHandler).
        app.MapHub<AgentHub>(AgentProtocol.HubPath)
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .RequireAuthorization(RiparrAuth.AgentPolicy);

        var uploads = app.MapGroup(AgentProtocol.UploadPath)
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .DisableAntiforgery()
            .RequireAuthorization(RiparrAuth.AgentPolicy);
        uploads.MapMethods("/{opId:guid}/{fileName}", ["HEAD"], (Guid opId, string fileName, HttpContext context, AgentRegistry registry) =>
        {
            if (Target(context, registry, opId, fileName) is not { } t) return Results.NotFound();
            context.Response.Headers[AgentProtocol.UploadOffsetHeader] = t.Held().ToString();
            return Results.Ok();
        });
        uploads.MapPut("/{opId:guid}/{fileName}", UploadAsync);
    }

    /// <summary>
    /// Agents are off: everything under <c>/agent</c> answers 404, sign-in on or not. A 401 would tell an agent its
    /// token is wrong, and it would stop trying until it's paired again.
    /// </summary>
    public static void MapAgentsOff(this WebApplication app) =>
        app.Map(AgentProtocol.HubPath[..AgentProtocol.HubPath.IndexOf('/', 1)] + "/{**path}", () => Results.NotFound())
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .DisableAntiforgery()
            .AllowAnonymous();

    private sealed record UploadTarget(AgentOp Op, AgentFile File, string FinalPath)
    {
        public string PartPath => FinalPath + ".part";

        // Bytes held so far: the whole file once it's been renamed into place.
        public long Held() =>
            System.IO.File.Exists(FinalPath) ? File.Size
            : System.IO.File.Exists(PartPath) ? new FileInfo(PartPath).Length
            : 0;
    }

    private static UploadTarget? Target(HttpContext context, AgentRegistry registry, Guid opId, string fileName)
    {
        if (AgentOf(context) is not { } agent || !SafeName().IsMatch(fileName)) return null;
        if (registry.FindOp(agent.Id, opId) is not { } op || op.ReadyFile(fileName) is not { } file) return null;
        return new UploadTarget(op, file, Path.Combine(op.OutDir, fileName));
    }

    private static async Task<IResult> UploadAsync(Guid opId, string fileName, HttpContext context, AgentRegistry registry)
    {
        if (Target(context, registry, opId, fileName) is not { } t) return Results.NotFound();
        if (!TryParseRange(context.Request.Headers.ContentRange.ToString(), out var start, out var total) || total != t.File.Size)
            return Results.BadRequest("Content-Range must be 'bytes {start}-{end}/{size}' with the announced size.");

        var held = t.Held();
        if (start != held)
        {
            context.Response.Headers[AgentProtocol.UploadOffsetHeader] = held.ToString();
            return Results.Conflict();
        }

        // A disc's titles run to tens of GB.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = null;

        var timer = Stopwatch.StartNew();
        var received = 0L;
        try
        {
            await using var file = new FileStream(t.PartPath, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 20);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (held + received + read > total)
                    return Results.BadRequest("More data than the announced size.");
                await file.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                received += read;
                t.Op.UploadProgress(fileName, held + received, total, received / Math.Max(timer.Elapsed.TotalSeconds, 0.001));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or BadHttpRequestException)
        {
            // The connection dropped: what arrived stays in the .part file for the agent to resume from.
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }

        var now = held + received;
        context.Response.Headers[AgentProtocol.UploadOffsetHeader] = now.ToString();
        if (now == total)
        {
            File.Move(t.PartPath, t.FinalPath, overwrite: true);
            t.Op.FileUploaded(fileName);
        }
        return Results.NoContent();
    }

    // "bytes {start}-{end}/{total}"; an empty file is "bytes */0".
    internal static bool TryParseRange(string header, out long start, out long total)
    {
        start = total = 0;
        var m = ContentRange().Match(header);
        if (!m.Success) return false;
        total = long.Parse(m.Groups["total"].Value);
        if (m.Groups["start"].Success)
        {
            start = long.Parse(m.Groups["start"].Value);
            return start <= long.Parse(m.Groups["end"].Value);
        }
        return total == 0;
    }

    [GeneratedRegex(@"^bytes (?:(?<start>\d+)-(?<end>\d+)|\*)/(?<total>\d+)$")]
    private static partial Regex ContentRange();

    // MakeMKV's own output names: a plain file name ending .mkv, nothing that could climb out of staging.
    [GeneratedRegex(@"^[^\\/:*?""<>|]+\.mkv$", RegexOptions.IgnoreCase)]
    private static partial Regex SafeName();
}
