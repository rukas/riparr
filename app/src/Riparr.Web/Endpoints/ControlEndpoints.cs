using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Core.Status;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Services;
using Riparr.Web.Services;

namespace Riparr.Web.Endpoints;

/// <summary>
/// The status API's controls, for Home Assistant's buttons and actionable notifications. They sit in the same
/// <c>/api/v1</c> group as the status, behind the same <c>X-Api-Key</c>, and each does what the matching
/// button on Riparr's own pages does. Drives are addressed by <c>index</c> as the status reports it.
/// Errors answer with <c>{ "error": "…" }</c>: 404 for an unknown drive or job, 409 when the drive or job
/// isn't in a state the action fits.
/// </summary>
public static class ControlEndpoints
{
    public static void MapControlEndpoints(this RouteGroupBuilder api)
    {
        // Eject the disc. Refused while the drive rips (the rip's Cancel ejects it).
        api.MapPost("/drives/{index:int}/eject", async (int index, DriveMonitor monitor, IDriveService drives, IRipJobStore jobs) =>
        {
            if (Find(monitor, index) is not { } drive) return NoDrive(index);
            if (drive.State == DriveDiscState.Offline)
                return Conflict($"{drive.DisplayName} is on {drive.SourceName ?? "an agent"}, which is offline.");
            if (drive.State == DriveDiscState.Disconnected)
                return Conflict($"{drive.DisplayName} is disconnected.");
            if (ActiveJob(jobs, index) is not null)
                return Conflict($"{drive.DisplayName} is ripping: cancel the rip to eject.");
            await drives.EjectAsync(index);
            _ = monitor.PollOnceAsync();
            return Results.Accepted();
        });

        // Scan the disc again (the board's Scan disc / Retry).
        api.MapPost("/drives/{index:int}/scan", (int index, DriveMonitor monitor, IRipJobStore jobs) =>
        {
            if (Find(monitor, index) is not { } drive) return NoDrive(index);
            // A queued rip owns the drive even while it still reads "scanned" (until the monitor's next poll).
            if (ActiveJob(jobs, index) is not null) return Conflict($"{drive.DisplayName} is ripping.");
            if (drive.State is not (DriveDiscState.Detected or DriveDiscState.Scanned or DriveDiscState.ScanFailed))
                return Conflict($"{drive.DisplayName} can't be scanned now (it's {StatusJson.Serialize(drive.State).Trim('"')}).");
            monitor.RequestScan(index);
            return Results.Accepted();
        });

        // Rip the scanned disc with the Review screen's defaults.
        api.MapPost("/drives/{index:int}/rip", async (int index, RemoteRipService rips) =>
        {
            var result = await rips.RipAsync(index);
            return result.Job is { } job
                ? Results.Json(new { jobId = job.Id, release = StatusComposer.ReleaseName(job), titles = job.Titles.Count },
                    StatusJson.Options, statusCode: StatusCodes.Status202Accepted)
                : Results.Json(new { error = result.Error }, StatusJson.Options, statusCode: result.StatusCode);
        });

        // Cancel a queued or running rip (the Rips page's Cancel).
        api.MapPost("/jobs/{id:guid}/cancel", (Guid id, IRipJobStore jobs) =>
        {
            if (jobs.Get(id) is not { } job) return Results.Json(new { error = "No such rip." }, StatusJson.Options, statusCode: 404);
            if (job.Status is not (RipJobStatus.Queued or RipJobStatus.Running)) return Conflict("That rip has already finished.");
            job.Cancellation.Cancel();
            return Results.Accepted();
        });

        // Hold queued rips (running ones carry on), and let them go again.
        api.MapPost("/queue/pause", (RipQueuePause pause) =>
        {
            pause.Pause();
            return Results.Accepted();
        });
        api.MapPost("/queue/resume", (RipQueuePause pause) =>
        {
            pause.Resume();
            return Results.Accepted();
        });
    }

    private static DriveStatus? Find(DriveMonitor monitor, int index) =>
        monitor.GetStatuses().FirstOrDefault(d => d.Index == index);

    // The job that has the drive. One that has ejected and is only uploading from an agent doesn't.
    private static RipJob? ActiveJob(IRipJobStore jobs, int driveIndex) =>
        jobs.GetAll().FirstOrDefault(j => j.DriveIndex == driveIndex && j.HoldsDrive);

    private static IResult NoDrive(int index) =>
        Results.Json(new { error = $"There's no drive {index}." }, StatusJson.Options, statusCode: StatusCodes.Status404NotFound);

    private static IResult Conflict(string error) =>
        Results.Json(new { error }, StatusJson.Options, statusCode: StatusCodes.Status409Conflict);
}
