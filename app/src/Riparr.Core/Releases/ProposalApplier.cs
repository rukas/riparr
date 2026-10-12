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
                Confidence = p.Confidence,
                Reason = p.Reason,
                Model = result.Model,
                PromptVersion = result.PromptVersion,
                CreatedAt = now,
            };
        }
    }

    /// <summary>Fill blank names (and their type, season, episode, library flag) from proposals at or
    /// above <paramref name="minConfidence"/>. Returns how many titles changed.</summary>
    public static int Apply(Release release, double minConfidence = 0)
    {
        var changed = 0;
        foreach (var title in release.Discs.SelectMany(d => d.Titles))
        {
            if (title.Proposal is not { } p || p.Confidence < minConfidence || !string.IsNullOrWhiteSpace(title.DiscDbName))
                continue;
            if (string.IsNullOrWhiteSpace(p.Name)) continue;

            title.DiscDbName = p.Name;
            title.Type = p.Type;
            if (p.Type == "Episode")
            {
                title.Season ??= p.Season;
                title.Episode ??= p.Episode;
            }
            if (!p.Keep) title.PromoteToLibrary = false;
            changed++;
        }
        return changed;
    }
}
