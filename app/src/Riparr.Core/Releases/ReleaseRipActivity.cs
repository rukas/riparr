using Riparr.Core.Models;

namespace Riparr.Core.Releases;

/// <summary>
/// The rips still queued or running for one release, as the contribution editor needs them: which of its
/// discs are being written right now (read-only until they finish) and why Promote has to wait. A set ripped
/// a few discs at a time stays workable: the finished discs can be named, split and submitted while the rest
/// rip, but nothing moves the release's files until every rip of it is done.
/// </summary>
public sealed class ReleaseRipActivity
{
    private ReleaseRipActivity(IReadOnlySet<int> discs, bool unplacedJob)
    {
        Discs = discs;
        UnplacedJob = unplacedJob;
    }

    /// <summary>Disc numbers of the release a queued or running rip is writing.</summary>
    public IReadOnlySet<int> Discs { get; }

    /// <summary>A rip of this release whose disc isn't on the release yet (or can't be told apart).</summary>
    public bool UnplacedJob { get; }

    /// <summary>The queued/running rips of <paramref name="release"/>, or <c>null</c> when none is in flight.
    /// A job is matched to its disc the way its results will be written back: by content hash, else by disc
    /// number.</summary>
    public static ReleaseRipActivity? For(Release release, IEnumerable<RipJob> jobs)
    {
        var inFlight = jobs
            .Where(j => j.ReleaseId == release.Id && j.Status is RipJobStatus.Queued or RipJobStatus.Running)
            .ToList();
        if (inFlight.Count == 0) return null;

        var discs = new HashSet<int>();
        var unplaced = false;
        foreach (var job in inFlight)
        {
            var disc = release.FindDisc(job.DiscInfo?.ContentHash)
                       ?? (job.DiscNumber is int n ? release.Discs.FirstOrDefault(d => d.DiscNumber == n) : null);
            if (disc is null) unplaced = true;
            else discs.Add(disc.DiscNumber);
        }
        return new ReleaseRipActivity(discs, unplaced);
    }

    /// <summary>Whether this disc is still being ripped (its titles stay read-only until it finishes).</summary>
    public bool IsRipping(ReleaseDisc disc) => Discs.Contains(disc.DiscNumber);

    /// <summary>"disc 3" / "discs 3 and 4" / "a disc": the discs still ripping, for a sentence.</summary>
    public string DiscsText
    {
        get
        {
            var numbers = Discs.Order().Select(n => n.ToString()).ToList();
            return numbers.Count switch
            {
                0 => "a disc",
                1 => $"disc {numbers[0]}",
                _ => $"discs {string.Join(", ", numbers.Take(numbers.Count - 1))} and {numbers[^1]}",
            };
        }
    }

    /// <summary>Why Promote is unavailable: promoting moves the release's files, and a rip is still writing
    /// into it.</summary>
    public string PromoteBlockedReason =>
        $"Promote once {DiscsText} {(Discs.Count > 1 ? "have" : "has")} finished ripping: " +
        "promoting moves this release's files, and that rip is still writing into it.";

    /// <summary>Why deleting the release (or a disc of it) has to wait.</summary>
    public string DeleteBlockedReason =>
        $"Wait for {DiscsText} to finish ripping (or cancel the rip) before deleting anything from this release.";

    /// <summary>
    /// Whether an unidentified release has discs to work on while others still rip (or recently failed): a disc
    /// not being ripped right now with at least one title ripped. Such a release shows its editor under
    /// Contributions as well as its card under Active.
    /// </summary>
    public static bool HasFinishedDiscs(Release release, ReleaseRipActivity? activity) =>
        !release.Identified
        && release.Discs.Any(d => activity?.IsRipping(d) != true
                                  && d.Titles.Any(t => t.RipStatus == RipJobStatus.Completed));
}
