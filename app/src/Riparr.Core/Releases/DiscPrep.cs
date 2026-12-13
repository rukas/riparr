using Riparr.Core.Models;

namespace Riparr.Core.Releases;

/// <summary>
/// What's still to do on each disc of a set before it can be reviewed: the episode split check and the AI
/// name suggestions. The set-wide "check and name all discs" button runs only these, disc by disc.
/// </summary>
public static class DiscPrep
{
    /// <summary>Ripped titles of the disc no release-wide split check has looked at yet.</summary>
    public static bool NeedsSplitCheck(ReleaseDisc disc) =>
        disc.Titles.Any(t => t.RipStatus == RipJobStatus.Completed && !t.IsSplit
                             && !t.SplitChecked && t.ChapterStarts is null);

    /// <summary>Titles of the disc with a split proposal not yet acted on (split, or "Not episodes"). Naming
    /// such a whole title would be wasted: its episodes get named once it's split.</summary>
    public static IEnumerable<ReleaseTitle> PendingSplits(ReleaseDisc disc) =>
        disc.Titles.Where(t => t.Included && !t.IsSplit && t.RipStatus == RipJobStatus.Completed
                               && t.SplitProposal is { Dismissed: false, StartChapters.Count: >= 2 });

    /// <summary>
    /// Included ripped titles (or a split title's episodes) on the disc with no name and no AI suggestion
    /// yet. A suggestion already made isn't asked for again: it's used, or the user cleared it on purpose.
    /// </summary>
    public static bool NeedsNames(ReleaseDisc disc) =>
        disc.Titles.Any(t => t.Included && t.RipStatus == RipJobStatus.Completed
            && (t.IsSplit
                ? t.Parts.Any(p => string.IsNullOrWhiteSpace(p.Name) && p.Proposal is null)
                : string.IsNullOrWhiteSpace(t.DiscDbName) && t.Proposal is null && t.SplitProposal is not { Dismissed: false }));
}
