using System.Text;

namespace Riparr.Eval;

/// <summary>report.md: the same facts as report.json, as tables a person can scan.</summary>
public static class Markdown
{
    public static string Render(EvalReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# riparr-eval: {r.Release}").AppendLine();
        sb.AppendLine($"- Run: {r.At:yyyy-MM-dd HH:mm} ({r.Seconds:0}s)");
        if (r.DiscName is not null) sb.AppendLine($"- MakeMKV disc name: {r.DiscName}");
        if (r.ContentHash is not null) sb.AppendLine($"- Content hash: `{r.ContentHash}`");
        sb.AppendLine($"- ffmpeg: {r.Ffmpeg ?? "not found"}");
        if (r.Hints is { } h)
        {
            if (h.BluRayTitle is not null) sb.AppendLine($"- Blu-ray metadata title: {h.BluRayTitle}{(h.SetCount > 1 ? $" (disc {h.SetNumber} of {h.SetCount})" : "")}");
            if (h.DvdTitles is not null) sb.AppendLine($"- DVD: {h.DvdTitles} titles, {h.DvdMenusWithButtons} menus with buttons");
        }
        if (r.TmdbCandidates.Count > 0) sb.AppendLine($"- TMDB: {string.Join("; ", r.TmdbCandidates)}");
        foreach (var n in r.Notes) sb.AppendLine($"- Note: {n}");
        sb.AppendLine();

        var proposals = r.Ai?.Proposals.ToDictionary(p => p.TitleIndex) ?? [];
        var truth = r.Truth?.ToDictionary(t => t.Index) ?? [];
        sb.AppendLine("## Titles").AppendLine();
        sb.AppendLine("| # | length | source | label / menu | role | AI type | AI name | keep | contribute | conf | truth |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var t in r.Titles)
        {
            proposals.TryGetValue(t.Index, out var p);
            truth.TryGetValue(t.Index, out var tr);
            var labelOrMenu = t.AuthoringLabel ?? t.Menu ?? "";
            var sheet = t.ContactSheet is null ? "" : $" [sheet]({t.ContactSheet.Replace('\\', '/')})";
            sb.AppendLine($"| {t.Index}{sheet} | {t.Duration} | {Cell(t.SourceFile ?? (t.DvdTitle is null ? "" : $"DVD title {t.DvdTitle}"))} | {Cell(labelOrMenu)} | {t.Role ?? ""} | " +
                          $"{p?.Type ?? ""} | {Cell(p?.Name ?? "")} | {(p is null ? "" : p.Keep ? "yes" : "no")} | {(p is null ? "" : p.Contribute ? "yes" : "no")} | {(p is null ? "" : p.Confidence.ToString("0.00"))} | " +
                          $"{(tr is null ? "" : Cell($"{tr.Type}: {tr.Name}"))} |");
        }
        sb.AppendLine();

        if (r.Comparison is { } c)
        {
            sb.AppendLine("## Against the truth").AppendLine();
            sb.AppendLine($"- Compared {c.Compared} catalogued titles of {c.Proposals} proposals.");
            sb.AppendLine($"- Type match: {c.TypeMatches}/{c.Proposals} (extra kinds count as one family)");
            sb.AppendLine($"- Keep match: {c.KeepMatches}/{c.Proposals} (uncatalogued titles are expected to be dropped)");
            sb.AppendLine($"- Mean name similarity (word overlap): {c.MeanNameSimilarity:0.00}").AppendLine();
        }

        if (r.Ai is { } ai)
        {
            sb.AppendLine("## AI").AppendLine();
            sb.AppendLine($"- {(ai.Ok ? "OK" : $"Failed: {ai.Error}")} · {ai.Model} · prompts {ai.PromptVersion}");
            sb.AppendLine($"- {ai.Requests} requests · {ai.InputTokens:N0} in / {ai.OutputTokens:N0} out / {ai.TotalTokens:N0} total tokens").AppendLine();
            if (ai.Observations is { Count: > 0 } obs)
            {
                sb.AppendLine("| title | seen as | on-screen text | description | dialogue |").AppendLine("|---|---|---|---|---|");
                foreach (var o in obs)
                    sb.AppendLine($"| {o.Key} | {o.Kind} ({o.Confidence:0.00}) | {Cell(o.OnScreenText)} | {Cell(o.Description)} | {Cell(Shorten(o.Dialogue, 120))} |");
                sb.AppendLine();
            }
            sb.AppendLine("Reasons:").AppendLine();
            foreach (var p in ai.Proposals) sb.AppendLine($"- t{p.TitleIndex:00}: {p.Reason}");
            sb.AppendLine();
        }
        sb.AppendLine("Full detail (evidence, stage-B input, every observation) is in report.json.");
        return sb.ToString();
    }

    private static string Cell(string s) => s.ReplaceLineEndings(" ").Replace("|", "/");

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
