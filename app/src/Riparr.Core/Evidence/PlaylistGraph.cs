using Riparr.Core.Models;

namespace Riparr.Core.Evidence;

/// <summary>How a title relates to the disc's other titles, from the playlist graph.</summary>
public enum TitleRoleKind
{
    /// <summary>Its own content; nothing else on the disc covers it.</summary>
    Distinct,

    /// <summary>Chains other titles back to back (a "play all"); <see cref="TitleRole.Related"/> lists them.</summary>
    PlayAll,

    /// <summary>Same content as another title (<see cref="TitleRole.Related"/>[0]).</summary>
    Duplicate,

    /// <summary>The same programme as <see cref="TitleRole.Related"/>[0] with a different lead-in
    /// (region/language intro); the related title is the one matching the preferred language.</summary>
    RegionVariant,

    /// <summary>An alternate cut sharing most of its clips with the related title(s), e.g. theatrical vs
    /// extended. Both are kept: which one the user wants is an edition choice.</summary>
    BranchCut,

    /// <summary>One of several feature-length titles of the same length built from the same clips in
    /// different orders: copy-protection decoys. Only TheDiscDB or the user can pick the real one.</summary>
    Decoy,
}

/// <summary>A title's role in the playlist graph, the titles it relates to, and a one-line reason.</summary>
public sealed record TitleRole(TitleRoleKind Kind, IReadOnlyList<int> Related, string Reason)
{
    public static readonly TitleRole Distinct = new(TitleRoleKind.Distinct, [], "");

    /// <summary>Its content is already on the disc in another title, so it's skipped by default.</summary>
    public bool Redundant => Kind is TitleRoleKind.PlayAll or TitleRoleKind.Duplicate or TitleRoleKind.RegionVariant;
}

/// <summary>
/// Classifies a disc's titles from data MakeMKV already reports (segment maps, durations, sizes), so
/// play-alls, duplicates, region variants, alternate cuts and decoys can be badged and pre-deselected
/// without any AI.
///
/// Blu-ray titles are compared by their segment maps (m2ts clip ids). Very short clips (bumpers, a
/// 4-second outro shared by every featurette) are ignored when comparing, once their length is known.
/// DVD segment maps are cell numbers inside each title's own program chain ("1" on nearly every extra),
/// so they can't be compared across titles: DVDs fall back to duration + size.
/// </summary>
public static class PlaylistGraph
{
    /// <summary>Clips at or under this length don't count as content when comparing Blu-ray titles.</summary>
    public const int MinorSegmentSeconds = 10;

    /// <summary>Titles at least this long that share a length (±<see cref="DecoyToleranceSeconds"/>)
    /// and clips are decoy candidates.</summary>
    private const int DecoyMinSeconds = 600;
    private const int DecoyToleranceSeconds = 2;

    /// <summary>Titles made of the same clips are duplicates only when their lengths are this close.</summary>
    private const int DuplicateToleranceSeconds = 2;

    /// <summary>Longest lead-in (per variant) that still counts as a region intro.</summary>
    private const int MaxLeadInSeconds = 120;

    /// <summary>A play-all's children must cover at least this share of its clips.</summary>
    private const double PlayAllCoverage = 0.6;

    /// <summary>Classify every title. Titles not otherwise related are <see cref="TitleRole.Distinct"/>.</summary>
    /// <param name="preferredLanguages">ISO 639-2 codes (e.g. "eng"); picks which region variant is kept.</param>
    public static IReadOnlyDictionary<int, TitleRole> Classify(
        IReadOnlyList<LocalTitle> titles, IReadOnlyCollection<string>? preferredLanguages = null)
    {
        var roles = titles.ToDictionary(t => t.Index, _ => TitleRole.Distinct);
        if (titles.Count < 2) return roles;

        if (IsBluRay(titles)) ClassifyBySegments(titles, preferredLanguages ?? [], roles);
        else ClassifyByDuration(titles, roles);
        return roles;
    }

    private static bool IsBluRay(IReadOnlyList<LocalTitle> titles) => titles.Any(t =>
        t.SourceFile.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase)
        || t.SourceFile.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase));

    // ---- Blu-ray: segment maps ------------------------------------------------------------------

    private sealed class Node(LocalTitle title, List<int> segments)
    {
        public LocalTitle Title { get; } = title;
        public int Index => Title.Index;
        public int Seconds => Title.DurationSeconds ?? 0;
        public List<int> Segments { get; } = segments;
        public List<int> Major { get; set; } = segments;
        public HashSet<int> MajorSet { get; set; } = [.. segments];
        public bool IsClip => Title.SourceFile.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase);
    }

    private static void ClassifyBySegments(
        IReadOnlyList<LocalTitle> titles, IReadOnlyCollection<string> preferred, Dictionary<int, TitleRole> roles)
    {
        var nodes = titles
            .Select(t => new Node(t, ParseSegments(t.SegmentMap)))
            .Where(n => n.Segments.Count > 0)
            .ToList();

        var clipSeconds = EstimateClipSeconds(nodes);
        foreach (var n in nodes)
        {
            // Drop clips known to be short; keep everything when that would leave nothing (a title that
            // is only a short clip still has an identity).
            var major = n.Segments
                .Where(s => !clipSeconds.TryGetValue(s, out var sec) || sec > MinorSegmentSeconds)
                .ToList();
            n.Major = major.Count > 0 ? major : n.Segments;
            n.MajorSet = [.. n.Major];
        }

        // 1. Duplicates: same content clips in the same order, and the same length. Keep a playlist over a
        //    bare clip title, then the fuller playlist (with its outro), then the longer, then the lower index.
        //    A playlist can play just part of a clip (several extras cut from one clip), so titles that list
        //    the same clips but run for different lengths are different content and are all kept.
        foreach (var group in nodes.GroupBy(n => string.Join(",", n.Major)).Where(g => g.Count() > 1))
        {
            var kept = new List<Node>();
            foreach (var n in group
                         .OrderBy(n => n.IsClip)
                         .ThenByDescending(n => n.Segments.Count)
                         .ThenByDescending(n => n.Seconds)
                         .ThenBy(n => n.Index))
            {
                if (kept.FirstOrDefault(k => SameLength(k, n, clipSeconds)) is not { } keep)
                {
                    kept.Add(n);
                    continue;
                }
                roles[n.Index] = new(TitleRoleKind.Duplicate, [keep.Index], $"Same clips as #{keep.Index}");
            }
        }

        var live = nodes.Where(n => roles[n.Index].Kind == TitleRoleKind.Distinct).ToList();

        // 2. Decoys: ≥3 feature-length titles of the same length that share clips.
        var decoys = FindDecoyGroups(live);
        foreach (var group in decoys)
        {
            var members = group.Select(n => n.Index).Order().ToList();
            foreach (var n in group)
                roles[n.Index] = new(TitleRoleKind.Decoy, members.Where(i => i != n.Index).ToList(),
                    $"{members.Count} titles of the same length built from the same clips (likely decoys)");
        }
        live = live.Where(n => roles[n.Index].Kind == TitleRoleKind.Distinct).ToList();

        // 3. Play-alls: a title whose clips are (mostly) other titles' clips strung together.
        foreach (var p in live.Where(n => n.MajorSet.Count >= 2))
        {
            var children = live
                // Children are playlists: bare clip titles (.m2ts) are pieces, not programmes, and would
                // otherwise make a multi-clip feature look like a play-all of its own parts.
                .Where(c => c != p && !c.IsClip && c.MajorSet.Count > 0 && c.MajorSet.IsProperSubsetOf(p.MajorSet))
                .ToList();
            // Keep only maximal children (a child contained in another child adds nothing).
            children = children.Where(c => !children.Any(o => o != c && c.MajorSet.IsProperSubsetOf(o.MajorSet))).ToList();
            if (children.Count < 2) continue;

            var covered = children.SelectMany(c => c.MajorSet).ToHashSet();
            if (covered.Count < PlayAllCoverage * p.MajorSet.Count) continue;

            // In play order, by each child's first clip's position in the play-all.
            var order = p.Major.Select((s, i) => (s, i)).GroupBy(x => x.s).ToDictionary(g => g.Key, g => g.First().i);
            var related = children.OrderBy(c => c.Major.Min(s => order.GetValueOrDefault(s, int.MaxValue))).Select(c => c.Index).ToList();
            roles[p.Index] = new(TitleRoleKind.PlayAll, related, $"Plays {Join(related)} back to back");
        }
        live = live.Where(n => roles[n.Index].Kind == TitleRoleKind.Distinct).ToList();

        // 4. Region variants (differ only in their lead-in clips) and alternate cuts (differ elsewhere).
        ClassifyVariants(live, clipSeconds, preferred, roles);
    }

    // Two titles listing the same content clips play the same thing when their lengths agree, allowing for
    // the short clips ignored in the comparison (one may carry an outro the other lacks) and rounding.
    // An unknown length can't tell them apart, so it doesn't.
    private static bool SameLength(Node a, Node b, Dictionary<int, int> clipSeconds)
    {
        if (a.Title.DurationSeconds is not int secondsA || b.Title.DurationSeconds is not int secondsB) return true;
        int Minor(Node n) => n.Segments.Count == n.Major.Count
            ? 0
            : n.Segments.Where(s => !n.MajorSet.Contains(s)).Sum(s => clipSeconds.GetValueOrDefault(s));
        return Math.Abs(secondsA - secondsB) <= DuplicateToleranceSeconds + Minor(a) + Minor(b);
    }

    private static void ClassifyVariants(
        List<Node> live, Dictionary<int, int> clipSeconds, IReadOnlyCollection<string> preferred,
        Dictionary<int, TitleRole> roles)
    {
        // Share of a title's content that a set of its clips makes up: by length when every clip's length
        // is known (so a shared intro + credits doesn't make two episodes look alike), else by count.
        double Share(Node n, IEnumerable<int> clips)
        {
            var list = clips.ToList();
            if (n.Seconds > 0 && list.All(clipSeconds.ContainsKey))
                return (double)list.Sum(c => clipSeconds[c]) / n.Seconds;
            return (double)list.Count / n.Major.Count;
        }

        // A region lead-in is a short intro (FBI warning, language card): only call it one when every
        // differing clip's length is known and short. Anything less certain stays an alternate cut, which
        // is kept, so a wrong guess never deselects content.
        bool ShortLeadIn(IEnumerable<int> clips)
        {
            var list = clips.ToList();
            return list.All(clipSeconds.ContainsKey) && list.Sum(c => clipSeconds[c]) <= MaxLeadInSeconds;
        }

        var candidates = live.Where(n => n.Major.Count >= 2).ToList();
        var regionLinks = new List<(Node A, Node B)>();
        var branchSiblings = new Dictionary<Node, List<Node>>();

        for (var i = 0; i < candidates.Count; i++)
        for (var j = i + 1; j < candidates.Count; j++)
        {
            var a = candidates[i];
            var b = candidates[j];
            var shared = a.MajorSet.Intersect(b.MajorSet).ToList();
            if (Math.Min(Share(a, shared), Share(b, shared)) < 0.5) continue;

            // Strip the common tail: if what's left is a short differing lead-in on both, it's a region
            // variant; otherwise the cuts differ in the body.
            var tail = 0;
            while (tail < a.Major.Count && tail < b.Major.Count
                   && a.Major[^(tail + 1)] == b.Major[^(tail + 1)]) tail++;
            var leadA = a.Major.Count - tail;
            var leadB = b.Major.Count - tail;
            if (tail > 0 && leadA <= 2 && leadB <= 2 && (leadA > 0 || leadB > 0)
                && ShortLeadIn(a.Major.Take(leadA)) && ShortLeadIn(b.Major.Take(leadB)))
            {
                regionLinks.Add((a, b));
            }
            else
            {
                (branchSiblings.TryGetValue(a, out var la) ? la : branchSiblings[a] = []).Add(b);
                (branchSiblings.TryGetValue(b, out var lb) ? lb : branchSiblings[b] = []).Add(a);
            }
        }

        // Region-variant groups (connected components): keep the preferred-language one.
        foreach (var group in Components(regionLinks))
        {
            var keep = group
                .OrderByDescending(n => LanguageScore(n.Title, preferred))
                .ThenBy(n => n.Index)
                .First();
            foreach (var n in group.Where(n => n != keep))
            {
                var lead = n.Major.Take(n.Major.Count - CommonTail(n.Major, keep.Major));
                roles[n.Index] = new(TitleRoleKind.RegionVariant, [keep.Index],
                    $"Same as #{keep.Index} except its lead-in (clip {string.Join(", ", lead)})");
            }
        }

        foreach (var (node, siblings) in branchSiblings)
        {
            if (roles[node.Index].Kind != TitleRoleKind.Distinct) continue;
            var related = siblings.Select(s => s.Index).Order().ToList();
            roles[node.Index] = new(TitleRoleKind.BranchCut, related,
                $"Alternate cut: shares most of its clips with {Join(related)}");
        }
    }

    private static int CommonTail(List<int> a, List<int> b)
    {
        var tail = 0;
        while (tail < a.Count && tail < b.Count && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        return tail;
    }

    // Prefer the variant whose authoring label or first audio track names a preferred language.
    private static int LanguageScore(LocalTitle t, IReadOnlyCollection<string> preferred)
    {
        if (preferred.Count == 0) return 0;
        var labelWords = t.Comment.Split([' ', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (labelWords.Any(w => preferred.Contains(w, StringComparer.OrdinalIgnoreCase))) return 2;
        var firstAudio = t.Tracks.FirstOrDefault(tr => tr.Type == TrackType.Audio);
        return firstAudio is not null && preferred.Contains(firstAudio.LangCode, StringComparer.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static List<List<Node>> FindDecoyGroups(List<Node> live)
    {
        var groups = new List<List<Node>>();
        var longest = live.Where(n => n.Seconds >= DecoyMinSeconds).OrderBy(n => n.Seconds).ToList();
        var cluster = new List<Node>();
        foreach (var n in longest)
        {
            if (cluster.Count > 0 && n.Seconds - cluster[0].Seconds > DecoyToleranceSeconds)
            {
                AddIfDecoys(cluster, groups);
                cluster = [];
            }
            cluster.Add(n);
        }
        AddIfDecoys(cluster, groups);
        return groups;

        static void AddIfDecoys(List<Node> cluster, List<List<Node>> groups)
        {
            // Same-length titles with disjoint clips (e.g. TV episodes) are just distinct titles.
            var members = cluster
                .Where(n => cluster.Any(o => o != n && o.MajorSet.Intersect(n.MajorSet).Count() * 2 >= n.MajorSet.Count))
                .ToList();
            if (members.Count >= 3) groups.Add(members);
        }
    }

    /// <summary>Learn clip lengths: a single-clip title gives its clip's length directly (the longest such
    /// title, since a playlist may play only part of the clip); a multi-clip title with exactly one unknown
    /// clip gives that clip's length by subtraction. Repeats until stable.</summary>
    private static Dictionary<int, int> EstimateClipSeconds(List<Node> nodes)
    {
        var known = new Dictionary<int, int>();
        foreach (var n in nodes.Where(n => n.Segments.Count == 1 && n.Title.DurationSeconds is not null))
            known[n.Segments[0]] = Math.Max(n.Seconds, known.GetValueOrDefault(n.Segments[0]));

        bool changed;
        do
        {
            changed = false;
            foreach (var n in nodes.Where(n => n.Segments.Count > 1 && n.Title.DurationSeconds is not null))
            {
                var unknown = n.Segments.Distinct().Where(s => !known.ContainsKey(s)).ToList();
                if (unknown.Count != 1 || n.Segments.Count(s => s == unknown[0]) != 1) continue;
                var rest = n.Segments.Where(s => s != unknown[0]).Sum(s => known[s]);
                known[unknown[0]] = Math.Max(0, n.Seconds - rest);
                changed = true;
            }
        } while (changed);
        return known;
    }

    /// <summary>"667,676" → [667, 676]; "1-12" → [1..12]. Unparseable → empty.</summary>
    public static List<int> ParseSegments(string map)
    {
        var result = new List<int>();
        foreach (var part in (map ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part[..dash], out var from)
                && int.TryParse(part[(dash + 1)..], out var to)
                && to >= from && to - from < 1000)
            {
                for (var s = from; s <= to; s++) result.Add(s);
            }
            else if (int.TryParse(part, out var single))
            {
                result.Add(single);
            }
            else
            {
                return [];
            }
        }
        return result;
    }

    private static IEnumerable<List<Node>> Components(List<(Node A, Node B)> links)
    {
        var adjacency = new Dictionary<Node, List<Node>>();
        foreach (var (a, b) in links)
        {
            (adjacency.TryGetValue(a, out var la) ? la : adjacency[a] = []).Add(b);
            (adjacency.TryGetValue(b, out var lb) ? lb : adjacency[b] = []).Add(a);
        }
        var seen = new HashSet<Node>();
        foreach (var start in adjacency.Keys)
        {
            if (!seen.Add(start)) continue;
            var component = new List<Node> { start };
            var stack = new Stack<Node>([start]);
            while (stack.TryPop(out var n))
                foreach (var m in adjacency[n].Where(seen.Add)) { component.Add(m); stack.Push(m); }
            yield return component;
        }
    }

    // ---- DVD: duration + size --------------------------------------------------------------------

    /// <summary>Duplicates: same length (±1s) and size (±0.1%: true duplicates play the same cells, so
    /// their sizes match almost exactly, while two different trailers can be within a percent). Play-alls: a title whose length and size
    /// match a run of ≥2 consecutive other titles (DVD play-alls chain neighbouring extras), and that has at
    /// least as many cells as they do together: a play-all plays its parts' cells, so an episode of 6 cells
    /// can't be a play-all of nine extras that happen to add up to its length (Smallville S3 D6).</summary>
    private static void ClassifyByDuration(IReadOnlyList<LocalTitle> titles, Dictionary<int, TitleRole> roles)
    {
        var ordered = titles.Where(t => t.DurationSeconds is not null && t.Size > 0).OrderBy(t => t.Index).ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            if (roles[ordered[i].Index].Kind != TitleRoleKind.Distinct) continue;
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var a = ordered[i];
                var b = ordered[j];
                if (roles[b.Index].Kind == TitleRoleKind.Distinct
                    && Math.Abs(a.DurationSeconds!.Value - b.DurationSeconds!.Value) <= 1
                    && Near(a.Size, b.Size, 0.001))
                {
                    roles[b.Index] = new(TitleRoleKind.Duplicate, [a.Index], $"Same length and size as #{a.Index}");
                }
            }
        }

        var live = ordered.Where(t => roles[t.Index].Kind == TitleRoleKind.Distinct).ToList();
        foreach (var p in live.Where(t => t.DurationSeconds >= 120))
        {
            var others = live.Where(t => t != p).ToList();
            for (var start = 0; start < others.Count && roles[p.Index].Kind == TitleRoleKind.Distinct; start++)
            {
                long seconds = 0, size = 0;
                for (var end = start; end < others.Count; end++)
                {
                    seconds += others[end].DurationSeconds!.Value;
                    size += others[end].Size;
                    var count = end - start + 1;
                    if (seconds > p.DurationSeconds + count) break;
                    if (count >= 2
                        && Math.Abs(seconds - p.DurationSeconds!.Value) <= Math.Max(2, count)
                        && Near(size, p.Size, 0.03)
                        && HasCellsFor(p, others.Skip(start).Take(count)))
                    {
                        var related = others.Skip(start).Take(count).Select(t => t.Index).ToList();
                        roles[p.Index] = new(TitleRoleKind.PlayAll, related,
                            $"Length and size match {Join(related)} back to back");
                        break;
                    }
                }
            }
        }
    }

    // Whether a would-be play-all has at least as many cells as the titles it would chain. Unknown cell
    // counts (no or unreadable segment map) don't rule it out.
    private static bool HasCellsFor(LocalTitle playAll, IEnumerable<LocalTitle> parts)
    {
        if (CellCount(playAll.SegmentMap) is not int cells) return true;
        var needed = 0;
        foreach (var part in parts)
        {
            if (CellCount(part.SegmentMap) is not int partCells) return true;
            needed += partCells;
        }
        return cells >= needed;
    }

    /// <summary>How many cells a DVD segment map lists: "1-6" is 6, "1,2,3,4" is 4, "1-6,7-12,13-18" is 18.
    /// Null when the map is empty or isn't cell numbers.</summary>
    internal static int? CellCount(string? segmentMap)
    {
        if (string.IsNullOrWhiteSpace(segmentMap)) return null;
        var count = 0;
        foreach (var piece in segmentMap.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var range = piece.Split('-');
            if (range.Length == 1 && int.TryParse(range[0], out _)) count++;
            else if (range.Length == 2 && int.TryParse(range[0], out var from) && int.TryParse(range[1], out var to) && to >= from)
                count += to - from + 1;
            else return null;
        }
        return count;
    }

    private static bool Near(long a, long b, double tolerance) =>
        Math.Abs(a - b) <= tolerance * Math.Max(a, b);

    private static string Join(IReadOnlyList<int> indices) => string.Join(", ", indices.Select(i => $"#{i}"));
}
