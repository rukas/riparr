using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Riparr.Core.Agents;
using Riparr.Core.Models;
using Riparr.Infrastructure.Drives;

namespace Riparr.Infrastructure.Agents;

/// <summary>
/// The server's side of every Riparr Agent: which are paired, which are connected (and on which hub
/// connection), each one's <see cref="AgentDriveSource"/> in the <see cref="DriveSourceCatalog"/>, and the
/// rips running on them. The hub and the upload endpoint feed it what agents send; the drive sources read
/// from it. Paired agents are listed from startup (offline until they connect), so their drives come back
/// under the same numbers when they do.
/// </summary>
public sealed class AgentRegistry
{
    private readonly DriveSourceCatalog _catalog;
    private readonly SqliteAgentStore _store;
    private readonly IAgentInvoker _invoker;
    private readonly ILogger<AgentRegistry> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentDriveSource> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _connections = [];
    // How to close each live connection (the hub's Context.Abort), for revoking an agent.
    private readonly ConcurrentDictionary<string, Action> _aborts = new();
    private readonly ConcurrentDictionary<Guid, AgentOp> _ops = new();

    public AgentRegistry(DriveSourceCatalog catalog, SqliteAgentStore store, IAgentInvoker invoker, ILogger<AgentRegistry> logger)
    {
        _catalog = catalog;
        _store = store;
        _invoker = invoker;
        _logger = logger;
        foreach (var pairing in store.GetAll()) Source(pairing.Id, pairing.Name);
    }

    /// <summary>Raised when an agent connects, disconnects, or reports drives or space.</summary>
    public event Action? Changed;

    private void Notify() => Changed?.Invoke();

    /// <summary>Every paired agent's source, connected or not, in pairing order.</summary>
    public IReadOnlyList<AgentDriveSource> Agents
    {
        get { lock (_gate) return [.. _agents.Values]; }
    }

    public AgentDriveSource? Get(string agentId)
    {
        lock (_gate) return _agents.GetValueOrDefault(agentId);
    }

    /// <summary>The paired agent a token belongs to, or null.</summary>
    public AgentPairing? Authenticate(string? token) => _store.FindByToken(token);

    // The agent's source, created and added to the catalog the first time.
    private AgentDriveSource Source(string agentId, string name)
    {
        AgentDriveSource source;
        bool added;
        lock (_gate)
        {
            added = !_agents.TryGetValue(agentId, out source!);
            if (added)
            {
                source = new AgentDriveSource(agentId, this, _invoker);
                source.SetName(name);
                _agents[agentId] = source;
            }
        }
        if (added) _catalog.AddOrReplace(new DriveSource(agentId, name, source, source));
        return source;
    }

    /// <summary>An agent said hello on a new connection. A newer connection replaces an older one.</summary>
    public AgentWelcome Hello(string agentId, string connectionId, AgentHello hello, string serverName, string? serverVersion = null)
    {
        if (hello.ProtocolVersion != AgentProtocol.Version)
        {
            return new AgentWelcome(false,
                $"This agent speaks protocol {hello.ProtocolVersion}, the server {AgentProtocol.Version}. Update the "
                + (hello.ProtocolVersion < AgentProtocol.Version ? "agent." : "server."), serverName, serverVersion);
        }

        var source = Source(agentId, hello.Name);
        string? previous;
        lock (_gate)
        {
            previous = source.ConnectionId;
            if (previous is not null) _connections.Remove(previous);
            _connections[connectionId] = agentId;
            source.Connect(connectionId, hello);
        }
        if (previous is not null) FailOps(agentId, $"{hello.Name} reconnected; the rip it was running was lost.");
        // The catalog entry carries the name the board shows.
        _catalog.AddOrReplace(new DriveSource(agentId, hello.Name, source, source));
        _store.Seen(agentId, hello.Name);
        _logger.LogInformation("Agent {Name} connected (agent {Version})", hello.Name, hello.AgentVersion);
        if (AgentVersions.IsOutdated(hello.AgentVersion, serverVersion))
        {
            _logger.LogInformation("Agent {Name} is {Version}, older than this server's {ServerVersion}; it's offered the update",
                hello.Name, hello.AgentVersion, serverVersion);
        }
        Notify();
        return new AgentWelcome(true, null, serverName, serverVersion);
    }

    /// <summary>Remember how to close a live connection (the hub calls this as one opens).</summary>
    public void Opened(string connectionId, Action abort) => _aborts[connectionId] = abort;

    /// <summary>Pair a new agent; the token is shown once.</summary>
    public (AgentPairing Agent, string Token) Pair(string name)
    {
        var paired = _store.Create(name);
        Source(paired.Agent.Id, paired.Agent.Name);
        Notify();
        return paired;
    }

    /// <summary>Revoke an agent: its token stops working, its connection is closed, its drives leave the board.</summary>
    public void Revoke(string agentId)
    {
        _store.Delete(agentId);
        AgentDriveSource? source;
        lock (_gate) _agents.Remove(agentId, out source);
        if (source?.ConnectionId is { } conn && _aborts.TryGetValue(conn, out var abort)) abort();
        FailOps(agentId, $"{source?.Name ?? "The agent"} was removed.");
        _catalog.Remove(agentId);
        Notify();
    }

    /// <summary>A hub connection closed. Its agent goes offline and its rips fail.</summary>
    public void Disconnected(string connectionId)
    {
        _aborts.TryRemove(connectionId, out _);
        AgentDriveSource? source;
        lock (_gate)
        {
            if (!_connections.Remove(connectionId, out var agentId)) return;
            source = _agents.GetValueOrDefault(agentId);
            if (source?.ConnectionId != connectionId) return;
            source.Disconnect();
        }
        _logger.LogInformation("Agent {Name} disconnected", source.Name);
        FailOps(source.Id, $"Lost the connection to {source.Name}.");
        Notify();
    }

    /// <summary>The agent a live connection belongs to, or null.</summary>
    public AgentDriveSource? ForConnection(string connectionId)
    {
        lock (_gate)
            return _connections.TryGetValue(connectionId, out var id) ? _agents.GetValueOrDefault(id) : null;
    }

    public void DrivesChanged(string connectionId, IReadOnlyList<OpticalDrive> drives)
    {
        if (ForConnection(connectionId) is not { } source) return;
        // Whatever the agent sends, the router decides the machine and number.
        source.SetDrives([.. drives.Select(d => d with { Source = OpticalDrive.LocalSource, SourceName = null, Offline = false, Disconnected = false })]);
        Notify();
    }

    public void SpaceChanged(string connectionId, AgentSpace space)
    {
        if (ForConnection(connectionId) is not { } source) return;
        source.SetSpace(space);
        Notify();
    }

    // ---- rips -------------------------------------------------------------------------------------------

    internal AgentOp BeginOp(AgentDriveSource source, string outDir, bool overlap = false)
    {
        var op = new AgentOp(Guid.NewGuid(), source.Id, source.Name, outDir, overlap);
        _ops[op.Id] = op;
        return op;
    }

    internal void EndOp(AgentOp op) => _ops.TryRemove(op.Id, out _);

    /// <summary>A running rip of this agent's, or null (unknown, finished, or another agent's).</summary>
    public AgentOp? FindOp(string agentId, Guid opId) =>
        _ops.TryGetValue(opId, out var op) && string.Equals(op.AgentId, agentId, StringComparison.OrdinalIgnoreCase)
            ? op
            : null;

    private AgentOp? OpFor(string connectionId, Guid opId) =>
        ForConnection(connectionId) is { } source ? FindOp(source.Id, opId) : null;

    public void RipProgress(string connectionId, Guid opId, RipProgress progress) =>
        OpFor(connectionId, opId)?.Report(progress);

    public void FileReady(string connectionId, Guid opId, AgentFile file) =>
        OpFor(connectionId, opId)?.FileReady(file);

    public void RipFinished(string connectionId, Guid opId, bool success, string? error) =>
        OpFor(connectionId, opId)?.Finished(success, error);

    private void FailOps(string agentId, string error)
    {
        foreach (var op in _ops.Values.Where(o => string.Equals(o.AgentId, agentId, StringComparison.OrdinalIgnoreCase)))
            op.Fail(error);
    }
}
