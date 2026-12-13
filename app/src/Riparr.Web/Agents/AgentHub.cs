using Microsoft.AspNetCore.SignalR;
using Riparr.Core.Agents;
using Riparr.Core.Models;
using Riparr.Infrastructure.Agents;

namespace Riparr.Web.Agents;

/// <summary>
/// The hub Riparr Agents connect to (<see cref="AgentProtocol.HubPath"/>). The connection is authenticated
/// by <see cref="AgentEndpoints"/> before it gets here; everything an agent sends is handed to the
/// <see cref="AgentRegistry"/>. Calls the other way go through <see cref="HubAgentInvoker"/>.
/// </summary>
public sealed class AgentHub(AgentRegistry registry) : Hub
{
    /// <summary>What the server calls itself to agents.</summary>
    public const string ServerName = "Riparr";

    private string AgentId => AgentEndpoints.AgentOf(Context.GetHttpContext()!)!.Id;

    public AgentWelcome Hello(AgentHello hello) =>
        registry.Hello(AgentId, Context.ConnectionId, hello, ServerName, AppVersion.Current);

    public void DrivesChanged(OpticalDrive[] drives) => registry.DrivesChanged(Context.ConnectionId, drives);

    public void SpaceChanged(AgentSpace space) => registry.SpaceChanged(Context.ConnectionId, space);

    public void RipProgress(Guid opId, RipProgress progress) => registry.RipProgress(Context.ConnectionId, opId, progress);

    public void FileReady(Guid opId, AgentFile file) => registry.FileReady(Context.ConnectionId, opId, file);

    public void RipFinished(Guid opId, bool success, string? error) =>
        registry.RipFinished(Context.ConnectionId, opId, success, error);

    public override Task OnConnectedAsync()
    {
        registry.Opened(Context.ConnectionId, Context.Abort);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Disconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

/// <summary><see cref="IAgentInvoker"/> over the hub's connections (SignalR client results).</summary>
public sealed class HubAgentInvoker(IHubContext<AgentHub> hub) : IAgentInvoker
{
    public Task<T> InvokeAsync<T>(string connectionId, string method, object?[] args, CancellationToken ct = default) =>
        hub.Clients.Client(connectionId).InvokeCoreAsync<T>(method, args, ct);

    public Task SendAsync(string connectionId, string method, object?[] args, CancellationToken ct = default) =>
        hub.Clients.Client(connectionId).SendCoreAsync(method, args, ct);
}
