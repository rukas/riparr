using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Services;

namespace Riparr.Web.Services;

/// <summary>
/// Starts a rip from outside the browser (Home Assistant's Rip button, an actionable phone notification) with
/// exactly what the Review screen would rip if you opened it and pressed Rip without changing anything: the
/// default titles, names and tracks. It drives a <see cref="SessionState"/> of its own, so the release, naming,
/// library-folder and disk-space rules are the Review screen's, not a copy of them.
/// </summary>
public sealed class RemoteRipService(IServiceScopeFactory scopes, DriveMonitor monitor, IRipJobStore jobs)
{
    /// <summary>The outcome: the queued job, or why nothing was queued with the HTTP status that fits.</summary>
    public sealed record Result(RipJob? Job, string? Error, int StatusCode);

    public async Task<Result> RipAsync(int driveIndex)
    {
        var drive = monitor.GetStatuses().FirstOrDefault(d => d.Index == driveIndex);
        if (drive is null) return new(null, $"There's no drive {driveIndex}.", StatusCodes.Status404NotFound);
        if (jobs.GetAll().Any(j => j.DriveIndex == driveIndex && j.Status is RipJobStatus.Queued or RipJobStatus.Running))
            return new(null, $"{drive.DisplayName} is already ripping.", StatusCodes.Status409Conflict);
        if (drive.State != DriveDiscState.Scanned || drive.Scan is not { } scan)
            return new(null, $"{drive.DisplayName} has no scanned disc to rip (it's {drive.State}).", StatusCodes.Status409Conflict);

        using var scope = scopes.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<SessionState>();
        await session.AdoptScanAsync(driveIndex, scan);
        if (session.Current == SessionState.Phase.Error)
            return new(null, session.Error ?? "The disc couldn't be opened for review.", StatusCodes.Status409Conflict);

        var before = jobs.GetAll().Select(j => j.Id).ToHashSet();
        await session.RipSelectedAsync();
        var job = jobs.GetAll().FirstOrDefault(j => j.DriveIndex == driveIndex && !before.Contains(j.Id));
        if (job is null)
        {
            // Refused (missing library folder, not enough space) or nothing selected: undo what opening the
            // review recorded, as the Review screen's Cancel would.
            var error = session.Error ?? "No titles were selected to rip.";
            await session.CancelScanAsync();
            return new(null, error, StatusCodes.Status409Conflict);
        }

        _ = monitor.PollOnceAsync(); // the board shows the drive ripping straight away
        return new(job, null, StatusCodes.Status202Accepted);
    }
}
