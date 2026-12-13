using Riparr.Core.Models;
using Riparr.Core.Releases;

namespace Riparr.Tests;

// DiscPrep: what the set-wide "split & name all discs" button still has to do on each disc.
public class DiscPrepTests
{
    private static ReleaseTitle Ripped(int index, string? name = null) =>
        new() { Index = index, RipStatus = RipJobStatus.Completed, OutputPath = $"t{index}.mkv", DiscDbName = name };

    private static ReleaseDisc Disc(params ReleaseTitle[] titles) => new() { DiscNumber = 1, Titles = [.. titles] };

    [Fact]
    public void A_title_no_check_has_looked_at_needs_the_split_check()
    {
        Assert.True(DiscPrep.NeedsSplitCheck(Disc(Ripped(0))));
        Assert.False(DiscPrep.NeedsSplitCheck(Disc(new ReleaseTitle { Index = 0, RipStatus = RipJobStatus.Running })));
    }

    [Fact]
    public void Checked_titles_and_ones_with_chapters_read_dont()
    {
        var passedOver = Ripped(0);
        passedOver.SplitChecked = true;
        var read = Ripped(1);
        read.ChapterStarts = [0, 600];
        Assert.False(DiscPrep.NeedsSplitCheck(Disc(passedOver, read)));
    }

    [Fact]
    public void A_waiting_proposal_is_a_pending_split_but_a_dismissed_one_isnt()
    {
        var waiting = Ripped(0);
        waiting.SplitProposal = new SplitProposal { StartChapters = [1, 7] };
        var dismissed = Ripped(1);
        dismissed.SplitProposal = new SplitProposal { StartChapters = [1, 7], Dismissed = true };
        Assert.Equal([0], DiscPrep.PendingSplits(Disc(waiting, dismissed)).Select(t => t.Index));
    }

    [Fact]
    public void Names_are_needed_only_for_blank_titles_without_a_suggestion()
    {
        Assert.True(DiscPrep.NeedsNames(Disc(Ripped(0))));
        Assert.False(DiscPrep.NeedsNames(Disc(Ripped(0, "Episode 1"))));

        var suggested = Ripped(0);
        suggested.Proposal = new AiProposal { Name = "Pikachu's Goodbye" };
        Assert.False(DiscPrep.NeedsNames(Disc(suggested)));

        var leftOut = Ripped(0);
        leftOut.Included = false;
        Assert.False(DiscPrep.NeedsNames(Disc(leftOut)));
    }

    [Fact]
    public void A_title_waiting_to_be_split_isnt_named_whole_but_its_episodes_are_once_split()
    {
        var waiting = Ripped(0);
        waiting.SplitProposal = new SplitProposal { StartChapters = [1, 7] };
        Assert.False(DiscPrep.NeedsNames(Disc(waiting)));

        var split = Ripped(1);
        split.Parts = [new TitlePart { Number = 1, Name = "Ep 1" }, new TitlePart { Number = 2 }];
        Assert.True(DiscPrep.NeedsNames(Disc(split)));
        split.Parts[1].Proposal = new AiProposal { Name = "Ep 2" };
        Assert.False(DiscPrep.NeedsNames(Disc(split)));
    }
}
