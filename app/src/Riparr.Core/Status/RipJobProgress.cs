using Riparr.Core.Models;

namespace Riparr.Core.Status;

/// <summary>
/// How far along a rip job is as a whole, and when it should finish. Shared by the Rips page's bar and
/// the status API so both show the same number.
/// </summary>
public static class RipJobProgress
{
    /// <summary>Below this fraction done the ETA is mostly noise (the first title's start), so none is given.</summary>
    public const double MinFractionForEta = 0.03;

    /// <summary>Fraction (0–1) of the job done. A one-pass rip finishes every title at the very end, so it uses
    /// MakeMKV's own total, once it's saving (the disc scan before that runs its own 0–100%). A per-title rip
    /// counts finished titles plus the running one's progress, weighted by title size when every size is known
    /// (a 30 GB feature and a 200 MB trailer aren't the same amount of work).</summary>
    public static double Fraction(RipJob job)
    {
        if (job.Titles.Count == 0) return 0;
        if (job.Status == RipJobStatus.Completed) return 1;
        if (job.OnePass) return job.Progress is { IsSaving: true } p ? Clamp(p.OverallPercent / 100.0) : 0;

        // The running title's bar counts only while it's being written; its prep steps fill the same bar first.
        var current = job.Progress is { IsWritingTitle: true } writing ? Clamp(writing.CurrentTitlePercent / 100.0) : 0;
        double Share(RipJobTitle t) => t.Status switch
        {
            RipJobStatus.Completed => 1,
            RipJobStatus.Running => current,
            _ => 0,
        };

        if (job.Titles.All(t => t.Size > 0))
        {
            var total = job.Titles.Sum(t => (double)t.Size);
            return Clamp(job.Titles.Sum(t => t.Size * Share(t)) / total);
        }
        return Clamp(job.Titles.Sum(Share) / job.Titles.Count);
    }

    /// <summary><see cref="Fraction"/> as a whole percentage. 100 only once the job has completed: size weighting
    /// otherwise rounds a disc with only small titles left (extras after a 30 GB feature) up to 100% while it's
    /// still ripping.</summary>
    public static int Percent(RipJob job)
    {
        var percent = (int)Math.Round(Fraction(job) * 100);
        return job.Status == RipJobStatus.Completed ? percent : Math.Min(percent, 99);
    }

    /// <summary>Seconds left, extrapolated from the time spent so far; <c>null</c> when the job isn't running,
    /// hasn't started, or is too early to tell.</summary>
    public static int? EtaSeconds(RipJob job, DateTimeOffset now)
    {
        if (job.Status != RipJobStatus.Running || job.StartedAt is not DateTimeOffset started) return null;
        var fraction = Fraction(job);
        if (fraction < MinFractionForEta) return null;
        var elapsed = (now - started).TotalSeconds;
        if (elapsed <= 0) return null;
        return (int)Math.Round(elapsed * (1 - fraction) / fraction);
    }

    private static double Clamp(double v) => Math.Clamp(v, 0, 1);
}
