using System.Text.Json.Serialization;
using Riparr.Core.Models;

namespace Riparr.Core.Status;

/// <summary>
/// One moment worth telling the outside world about - a disc going in, a rip finishing. Sent on the
/// <c>/api/v1/events</c> stream with <see cref="Type"/> as the SSE event name; the Home Assistant
/// integration re-fires it as <c>riparr_event</c>. <see cref="Data"/> is flattened into the JSON beside
/// <c>type</c> and <c>at</c>.
/// </summary>
public sealed record RiparrEvent(string Type, DateTimeOffset At)
{
    [JsonExtensionData]
    public Dictionary<string, object?> Data { get; init; } = [];
}

/// <summary>The event names on the stream. Part of the API contract, like the status enums.</summary>
public static class RiparrEventTypes
{
    public const string DiscInserted = "disc_inserted";
    public const string DiscIdentified = "disc_identified";
    public const string ScanReady = "scan_ready";
    public const string ScanFailed = "scan_failed";
    public const string DriveNotResponding = "drive_not_responding";
    public const string DiscRemoved = "disc_removed";
    public const string RipStarted = "rip_started";
    public const string RipCompleted = "rip_completed";
    public const string RipFailed = "rip_failed";
    public const string RipCanceled = "rip_canceled";
    public const string ReleaseCompleted = "release_completed";
    public const string DiskSpaceLow = "disk_space_low";
    public const string TaskStarted = "task_started";
    public const string TaskFinished = "task_finished";
}

/// <summary>Builds <see cref="RiparrEvent"/>s from drive-board transitions and rip-job outcomes.</summary>
public static class RiparrEvents
{
    /// <summary>
    /// The events between two drive-board snapshots. A drive that wasn't on the previous board (startup, a
    /// USB drive plugged in) is a baseline, not an insertion, so a disc already in the tray when Riparr starts
    /// doesn't announce itself; its later steps (identified, scan ready) still do. The same goes for a drive that
    /// was unplugged or whose agent was offline, and losing one isn't a disc going in or out.
    /// </summary>
    public static IReadOnlyList<RiparrEvent> ForDrives(
        IReadOnlyList<DriveStatus> previous, IReadOnlyList<DriveStatus> current, DateTimeOffset now)
    {
        List<RiparrEvent> events = [];
        foreach (var cur in current)
        {
            var prev = previous.FirstOrDefault(p => p.Index == cur.Index);
            if (prev is not { Reachable: true } || !cur.Reachable) continue;

            RiparrEvent Make(string type) => DriveEvent(type, cur, now);

            if (prev.State == DriveDiscState.NoDisc && cur.State != DriveDiscState.NoDisc)
                events.Add(Make(RiparrEventTypes.DiscInserted));

            if (cur.MatchLabel is not null && cur.MatchLabel != prev.MatchLabel)
            {
                var e = Make(RiparrEventTypes.DiscIdentified);
                e.Data["matchedBy"] = StatusComposer.MatchedBy(cur);
                events.Add(e);
            }

            if (cur.State != prev.State)
            {
                switch (cur.State)
                {
                    // Back to Scanned after a rip with the disc still in is the rip ending, not a new scan.
                    case DriveDiscState.Scanned when prev.State != DriveDiscState.Ripping:
                        events.Add(Make(RiparrEventTypes.ScanReady));
                        break;
                    case DriveDiscState.ScanFailed:
                        var failed = Make(RiparrEventTypes.ScanFailed);
                        failed.Data["error"] = cur.Error;
                        events.Add(failed);
                        break;
                    case DriveDiscState.NotResponding:
                        events.Add(Make(RiparrEventTypes.DriveNotResponding));
                        break;
                    case DriveDiscState.NoDisc:
                        events.Add(Make(RiparrEventTypes.DiscRemoved));
                        break;
                }
            }
        }
        return events;
    }

    /// <summary>An event about a rip job: <c>rip_started</c>, or the terminal one for its status.</summary>
    public static RiparrEvent ForJob(string type, RipJob job, DateTimeOffset now)
    {
        var e = new RiparrEvent(type, now);
        e.Data["driveIndex"] = job.DriveIndex;
        e.Data["jobId"] = job.Id;
        e.Data["release"] = StatusComposer.ReleaseName(job);
        e.Data["disc"] = job.DiscNumber;
        e.Data["discCount"] = Math.Max(1, job.DiscCount);
        e.Data["identified"] = job.Identified;
        e.Data["coverUrl"] = Releases.CoverUrls.ForApi(job.CoverUrl);
        if (type == RiparrEventTypes.RipStarted) return e;

        e.Data["outputDirectory"] = job.OutputDirectory;
        e.Data["titlesCompleted"] = job.Titles.Count(t => t.Status == RipJobStatus.Completed);
        e.Data["titlesTotal"] = job.Titles.Count;
        e.Data["durationSeconds"] = job.StartedAt is DateTimeOffset s
            ? (int?)Math.Round(((job.CompletedAt ?? now) - s).TotalSeconds)
            : null;
        if (type == RiparrEventTypes.RipFailed) e.Data["error"] = StatusComposer.JobError(job);
        return e;
    }

    /// <summary>The terminal event type for a finished job's status.</summary>
    public static string TerminalType(RipJobStatus status) => status switch
    {
        RipJobStatus.Completed => RiparrEventTypes.RipCompleted,
        RipJobStatus.Failed => RiparrEventTypes.RipFailed,
        _ => RiparrEventTypes.RipCanceled,
    };

    private static RiparrEvent DriveEvent(string type, DriveStatus d, DateTimeOffset now)
    {
        var e = new RiparrEvent(type, now);
        e.Data["driveIndex"] = d.Index;
        e.Data["driveName"] = d.DisplayName;
        e.Data["driveAlias"] = d.Alias;
        e.Data["hardwareId"] = d.HardwareId;
        e.Data["discLabel"] = d.MatchLabel ?? d.Scan?.DiscName;
        return e;
    }
}
