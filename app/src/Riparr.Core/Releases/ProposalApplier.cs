using Riparr.Core.Identify;

namespace Riparr.Core.Releases;

/// <summary>Turns stored AI proposals into the editable naming fields. Never overwrites what the user typed:
/// only blank names are filled, and a title's type only changes while its name was blank too.</summary>
public static class ProposalApplier
{
    /// <summary>Record a run's proposals on the release's titles (replacing earlier ones).</summary>
    public static void Record(Release release, IdentificationResult result, DateTimeOffset now)
    {
        foreach (var p in result.Proposals)
        {
            var title = release.Discs.FirstOrDefault(d => d.DiscNumber == p.DiscNumber)
                ?.Titles.FirstOrDefault(t => t.Index == p.TitleIndex);
            if (title is null) continue;
            title.Proposal = new AiProposal
            {
                Type = p.Type,
                Name = p.Name,
                Season = p.Season,
                Episode = p.Episode,
                Keep = p.Keep,
                Contribute = p.Contribute,
                Confidence = p.Confidence,
                Reason = p.Reason,
                Model = result.Model,
                PromptVersion = result.PromptVersion,
                CreatedAt = now,
            };
        }
    }

    /// <summary>Fill blank names (and their type, season, episode, library flag) from proposals at or
    /// above <paramref name="minConfidence"/>. Returns how many names were filled.</summary>
    public static int Apply(Release release, double minConfidence = 0) => ApplyCounts(release, minConfidence).Filled;

    /// <summary>
    /// <see cref="Apply"/>, also counting the titles left out: a blank-named title the model says TheDiscDB
    /// doesn't want (menu, logo, warning) is unticked from the contribution and the library instead of named.
    /// Each proposal is applied once, so a later "use suggestions" doesn't redo what the user undid.
    /// </summary>
    public static (int Filled, int LeftOut) ApplyCounts(Release release, double minConfidence = 0)
    {
        var (filled, leftOut) = (0, 0);
        foreach (var title in release.Discs.SelectMany(d => d.Titles))
        {
            if (title.Proposal is not { Applied: false } p || p.Confidence < minConfidence || !string.IsNullOrWhiteSpace(title.DiscDbName))
                continue;
            if (!p.Contribute)
            {
                p.Applied = true;
                if (!title.Included && !title.PromoteToLibrary) continue;
                title.Included = false;
                title.PromoteToLibrary = false;
                leftOut++;
                continue;
            }
            if (!title.Included || string.IsNullOrWhiteSpace(p.Name)) continue;

            p.Applied = true;
            title.DiscDbName = p.Name;
            title.Type = p.Type;
            if (p.Type == "Episode")
            {
                title.Season ??= p.Season;
                title.Episode ??= p.Episode;
            }
            if (!p.Keep) title.PromoteToLibrary = false;
            filled++;
        }
        return (filled, leftOut);
    }
}
