using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Agents;
using Riparr.Core.Models;
using Riparr.Core.Status;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.Services;

namespace Riparr.Infrastructure.Agents;

/// <summary>
/// Tells each connected agent what the server knows about its drives (the disc's name, the job and its
/// progress), so the agent's own window can show it. Sent every couple of seconds, and only when something
/// changed for that agent.
/// </summary>
public sealed class AgentSummaryWorker(
    AgentRegistry agents, DriveMonitor monitor, IRipJobStore jobs, DriveRouter router, IAgentInvoker invoker,
    ILogger<AgentSummaryWorker> logger) : BackgroundService
{
    private readonly Dictionary<string, string> _sent = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Sending drive summaries to agents failed");
            }
        }
    }

    private async Task PushAsync(CancellationToken ct)
    {
        var board = monitor.GetStatuses();
        var active = jobs.GetAll().Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running).ToList();
        foreach (var agent in agents.Agents)
        {
            if (agent.ConnectionId is not { } conn) continue;
            var summaries = Summaries(agent.Id, board, active);
            var key = string.Join("|", summaries);
            if (_sent.GetValueOrDefault(agent.Id) == key) continue;
            await invoker.SendAsync(conn, AgentProtocol.ToAgent.DriveSummaries, [summaries], ct);
            _sent[agent.Id] = key;
        }
    }

    /// <summary>One summary per drive of the agent's, by the agent's own drive index.</summary>
    internal AgentDriveSummary[] Summaries(string agentId, IReadOnlyList<DriveStatus> board, IReadOnlyList<RipJob> active) =>
    [
        .. board
            .Where(d => string.Equals(d.Source, agentId, StringComparison.OrdinalIgnoreCase))
            .Select(d => (Drive: d, Local: router.LocalIndexFor(d.Index)))
            .Where(x => x.Local is not null)
            .Select(x =>
            {
                // Like the drive's card in Riparr: a job that has ejected its disc and is only uploading isn't the
                // drive's any more (the agent lists those uploads itself).
                var job = StatusComposer.ActiveJobFor(active.Where(j => j.HoldsDrive), x.Drive.Index);
                var label = job is not null ? StatusComposer.ReleaseName(job) : x.Drive.MatchLabel ?? x.Drive.Scan?.DiscName;
                return new AgentDriveSummary(x.Local!.Value, label, State(x.Drive, job), job is null ? null : RipJobProgress.Percent(job));
            })
            .OrderBy(s => s.DriveIndex),
    ];

    private static string State(DriveStatus drive, RipJob? job) => job switch
    {
        { Status: RipJobStatus.Queued } => "Queued to rip",
        { Progress.CurrentOp: { } op } when op.StartsWith("Uploading", StringComparison.Ordinal) => "Uploading",
        not null => "Ripping",
        _ => drive.State switch
        {
            DriveDiscState.NoDisc => "Empty",
            DriveDiscState.Reading => "Reading the disc",
            DriveDiscState.Detected => "Disc detected",
            DriveDiscState.Scanning => "Scanning",
            DriveDiscState.Scanned => "Ready to review in Riparr",
            DriveDiscState.ScanFailed => "Scan failed",
            DriveDiscState.NotResponding => "Not responding",
            _ => drive.State.ToString(),
        },
    };
}
