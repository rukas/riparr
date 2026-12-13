using Riparr.Core.Contribution;
using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Core.Status;

/// <summary>What a ripped release is waiting on the user for - mirrors the Rips page's contribution badge.</summary>
public enum ReleaseAttention
{
    None,
    NeedsNaming,
    NeedsDetails,
    ReadyToSubmit,
}

/// <summary>
/// Builds the <see cref="RiparrStatus"/> document from the live services' state. Pure (inputs in, record
/// out) so the mapping is testable without a host; <c>StatusSnapshotService</c> gathers the inputs.
/// </summary>
public static class StatusComposer
{
    public static RiparrStatus Compose(
        string version,
        StatusHealth health,
        IReadOnlyList<StatusLibrary> libraries,
        IReadOnlyList<DriveStatus> drives,
        IReadOnlyList<RipJob> jobs,
        StatusReleaseCounts releases,
        DateTimeOffset now,
        StatusLastRip? historyLastRip = null,
        IReadOnlyList<StatusTask>? tasks = null,
        bool queuePaused = false)
    {
        var active = jobs.Where(j => j.Status is RipJobStatus.Queued or RipJobStatus.Running).ToList();

        var statusDrives = drives
            .Select(d => Drive(d, ActiveJobFor(active, d.Index), now))
            .ToList();

        var last = jobs
            .Where(j => j.CompletedAt is not null)
            .MaxBy(j => j.CompletedAt);

        return new RiparrStatus(
            version,
            health,
            libraries,
            statusDrives,
            new StatusQueue(
                active.Count(j => j.Status == RipJobStatus.Queued),
                active.Count(j => j.Status == RipJobStatus.Running),
                queuePaused),
            // Jobs live in memory, so they cover rips since Riparr started; release history covers the ones before.
            last is null ? historyLastRip : new StatusLastRip(
                last.Id, ReleaseName(last), last.DiscNumber, last.Status, last.CompletedAt!.Value, Releases.CoverUrls.ForApi(last.CoverUrl), JobError(last)),
            releases,
            tasks ?? []);
    }

    /// <summary>Counts of ripped releases by <see cref="ReleaseAttention"/>, plus re-identified ones still in staging.</summary>
    public static StatusReleaseCounts CountReleases(IEnumerable<Release> releases)
    {
        int naming = 0, details = 0, submit = 0, promote = 0;
        foreach (var r in releases)
        {
            switch (AttentionOf(r))
            {
                case ReleaseAttention.NeedsNaming: naming++; break;
                case ReleaseAttention.NeedsDetails: details++; break;
                case ReleaseAttention.ReadyToSubmit: submit++; break;
            }
            if (r.ReidentifiedAt is not null && r.PromotedAt is null) promote++;
        }
        return new StatusReleaseCounts(naming, details, submit, promote);
    }

    /// <summary>The most recently ripped disc in the release history, as a last rip: when Riparr has just
    /// started and no rip has finished since. A disc's <c>RippedAt</c> dates it; discs ripped before that was
    /// recorded are dated by <paramref name="fileTime"/> (when its files were written), else by their release's
    /// <c>UpdatedAt</c>, which any edit also moves.</summary>
    public static StatusLastRip? LastRipFromHistory(
        IEnumerable<Release> releases, Func<Release, ReleaseDisc, DateTimeOffset?>? fileTime = null)
    {
        var latest = releases
            .SelectMany(r => r.Discs
                .Where(d => d.RipState is RipDiscState.Ripped or RipDiscState.Partial or RipDiscState.Failed)
                .Select(d => (Release: r, Disc: d, At: d.RippedAt ?? fileTime?.Invoke(r, d) ?? r.UpdatedAt)))
            .OrderByDescending(x => x.At)
            .FirstOrDefault();
        if (latest.Release is not { } release) return null;

        var disc = latest.Disc;
        return new StatusLastRip(
            release.Id,
            DisplayName(release),
            release.DiscCount > 1 ? disc.DiscNumber : null,
            disc.RipState == RipDiscState.Ripped ? RipJobStatus.Completed : RipJobStatus.Failed,
            latest.At,
            Releases.CoverUrls.ForApi(release.CoverUrl),
            disc.Titles.FirstOrDefault(t => t.Included && t.RipStatus == RipJobStatus.Failed)?.Error);
    }

    /// <summary>A release's name as Riparr shows it: "Title (Year)", else its release title, media folder or first
    /// disc's name.</summary>
    public static string DisplayName(Release release) =>
        release.MediaTitle is { Length: > 0 } title
            ? release.Year is int year ? $"{title} ({year})" : title
            : release.ReleaseTitle
              ?? (release.MediaFolder is { Length: > 0 } folder ? folder : release.Discs.FirstOrDefault()?.DiscName ?? "");

    /// <summary>The contribution step a ripped release is at; <see cref="ReleaseAttention.None"/> when it's
    /// not ripped yet, already in TheDiscDB, submitted, or the user chose not to contribute it.</summary>
    public static ReleaseAttention AttentionOf(Release r)
    {
        if (r.Status == ReleaseStatus.Scanned) return ReleaseAttention.None;
        if (r.AllImported || r.Identified || r.AllSubmitted || r.ContributionSkipped) return ReleaseAttention.None;
        if (!r.AllTitlesNamed) return ReleaseAttention.NeedsNaming;
        return ContributionRequirements.Missing(r).Count == 0 ? ReleaseAttention.ReadyToSubmit : ReleaseAttention.NeedsDetails;
    }

    /// <summary>How the disc in a drive was identified: <c>disc_hash</c>, <c>upc</c>, <c>suggestion</c>, or
    /// <c>null</c> when it wasn't.</summary>
    public static string? MatchedBy(DriveStatus d) =>
        d.MatchedByUpc ? "upc"
        : d.MatchedBySuggestion ? "suggestion"
        : d.MatchLabel is not null || d.Scan is { Identified: true } ? "disc_hash"
        : null;

    /// <summary>The name shown for a release in events and sensors: the release title the job carries, else the disc name.</summary>
    public static string ReleaseName(RipJob job) =>
        string.IsNullOrWhiteSpace(job.ReleaseTitle) ? job.DiscName : job.ReleaseTitle;

    /// <summary>A job's error, or its first failed title's when the job itself has none.</summary>
    public static string? JobError(RipJob job) =>
        job.Error ?? job.Titles.FirstOrDefault(t => t.Status == RipJobStatus.Failed)?.Error;

    public static StatusJob Job(RipJob job, DateTimeOffset now) => new(
        job.Id,
        job.Status,
        ReleaseName(job),
        job.DiscNumber,
        Math.Max(1, job.DiscCount),
        job.Titles.Count(t => t.Status == RipJobStatus.Completed),
        job.Titles.Count,
        RipJobProgress.Percent(job),
        string.IsNullOrWhiteSpace(job.Progress?.CurrentOp) ? null : job.Progress.CurrentOp,
        job.StartedAt,
        RipJobProgress.EtaSeconds(job, now),
        job.DiscReleased);

    private static StatusDrive Drive(DriveStatus d, RipJob? job, DateTimeOffset now) => new(
        d.Index,
        d.Name,
        d.State,
        d.MatchLabel ?? d.Scan?.DiscName,
        MatchedBy(d) is not null,
        MatchedBy(d),
        d.Error,
        job is null ? null : Job(job, now),
        d.HardwareId,
        d.Alias,
        d.Hardware is { } h
            ? new StatusDriveHardware(h.Vendor, h.Model, h.Firmware, h.SerialShared ? null : h.Serial, h.Connection)
            : null,
        d.Source,
        d.SourceName);

    /// <summary>
    /// The job a drive shows: the one ripping on it, else the next one queued for it, else one that has ejected its
    /// disc and is only finishing uploads from a Riparr Agent (the next disc's rip can be running alongside it).
    /// </summary>
    public static RipJob? ActiveJobFor(IEnumerable<RipJob> active, int driveIndex)
    {
        var forDrive = active.Where(j => j.DriveIndex == driveIndex).ToList();
        return forDrive.FirstOrDefault(j => j.Status == RipJobStatus.Running && !j.DiscReleased)
            ?? forDrive.Where(j => j.Status == RipJobStatus.Queued).OrderBy(j => j.CreatedAt).FirstOrDefault()
            ?? forDrive.FirstOrDefault(j => j.Status == RipJobStatus.Running);
    }
}
