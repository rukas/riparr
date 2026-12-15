using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Riparr.Infrastructure.Agents;
using Riparr.Web.Auth;

namespace Riparr.Web.Agents;

/// <summary>
/// An agent's pairing token: <c>Authorization: Bearer</c>, or <c>access_token</c> in the query, which is how
/// SignalR sends it on a WebSocket. The paired agent is kept on the request for <see cref="AgentEndpoints.AgentOf"/>.
/// </summary>
public sealed class AgentTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : Request.Query["access_token"].ToString();
        if (Context.RequestServices.GetService<AgentRegistry>()?.Authenticate(token) is not { } agent)
            return Task.FromResult(AuthenticateResult.NoResult());

        Context.Items[AgentEndpoints.AgentItem] = agent;
        return Task.FromResult(RiparrAuth.Success(Scheme.Name, agent.Name, new Claim(ClaimTypes.NameIdentifier, agent.Id)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        RiparrAuth.PlainStatus(Context, StatusCodes.Status401Unauthorized);
        return Task.CompletedTask;
    }
}
