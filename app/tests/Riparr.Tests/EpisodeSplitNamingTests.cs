using System.Text.Json;
using Riparr.Core.Identify;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Splitting;
using Riparr.Infrastructure.Identify;

namespace Riparr.Tests;

// AI names for the episodes of a split title: each episode is its own key ("d1t00p2").
public class EpisodeSplitNamingTests
{
    private static TitleEvidence Part(int part, string duration) =>
        new(1, 0, duration, null, "", 6, "01", null, null, null, ["eng"], [0xFF, 0xD8, 1], Part: part);

    private static ReleaseEvidence Evidence(params TitleEvidence[] titles) =>
        new("Smallville", 2001, "Series", ["Disc 1: SMALLVILLE (DVD)"], titles, [], []);

    [Fact]
    public void Parts_have_their_own_keys_and_say_what_they_are()
    {
        var part = Part(2, "44:09");

        Assert.Equal("d1t00p2", part.Key);
        Assert.Contains("episode 2 cut out of disc title 0", OpenAiCompatibleIdentifier.DescribeTitle(Evidence(part), part));
        using var doc = JsonDocument.Parse(OpenAiCompatibleIdentifier.BuildDiscInput(Evidence(part), new Dictionary<string, TitleObservation>()));
        Assert.Equal("d1t00", doc.RootElement.GetProperty("titles")[0].GetProperty("part_of").GetString());
    }

    [Fact]
    public void Proposals_for_parts_land_on_the_parts()
    {
        var evidence = Evidence(Part(1, "45:04"), Part(2, "44:09"));
        var proposals = OpenAiCompatibleIdentifier.Finalize(OpenAiCompatibleIdentifier.ParseProposals("""
            {"proposals":[
              {"key":"d1t00p1","type":"Episode","name":"Metamorphosis","season":1,"episode":2,"keep":true,"confidence":0.9,"reason":"Dialogue."},
              {"key":"d1t00p2","type":"Episode","name":"Hothead","season":1,"episode":3,"keep":true,"confidence":0.85,"reason":"Dialogue."}
            ]}
            """, evidence)!, evidence);

        Assert.Equal([1, 2], proposals.Select(p => p.Part));

        var title = new ReleaseTitle { Index = 0, RipStatus = RipJobStatus.Completed, Included = true };
        title.Parts = TitleSplit.CreateParts(title, EpisodeSplitPlanner.FromStarts([1, 7], [0, 483, 1228, 1828, 2240, 2661, 2703.8], 5353.6)!);
        title.Parts[1].Name = "Typed by the user";
        var release = new Release { MediaType = "Series", Discs = [new ReleaseDisc { DiscNumber = 1, Titles = [title] }] };

        ProposalApplier.Record(release, new IdentificationResult(true, null, proposals, "m", "v2", 0, 0, 0, 1), DateTimeOffset.UtcNow);
        var filled = ProposalApplier.Apply(release);

        Assert.Null(title.Proposal);
        Assert.Equal(1, filled);
        Assert.Equal(("Metamorphosis", 1, 2), (title.Parts[0].Name, title.Parts[0].Season, title.Parts[0].Episode));
        Assert.Equal("Typed by the user", title.Parts[1].Name); // never overwritten
        Assert.Equal("Metamorphosis / Typed by the user", title.DiscDbName);
    }
}
