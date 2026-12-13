using Riparr.Core.Evidence;

namespace Riparr.Core.Splitting;

/// <summary>What's known about one chapter mark of a ripped title, as a possible episode boundary.</summary>
/// <param name="Chapter">The chapter that starts at the mark (2 or later; chapter 1 is the title's start).</param>
/// <param name="BlackSeconds">Length of the black run touching the mark (0 when none).</param>
/// <param name="SilenceSeconds">Length of the silent run touching the mark (0 when none).</param>
/// <param name="AiEnding">AI: how sure it is an episode ends just before the mark (0–1), when asked.</param>
/// <param name="AiBeginning">AI: how sure it is an episode begins at the mark (0–1), when asked.</param>
public sealed record BoundarySignal(
    int Chapter, double BlackSeconds, double SilenceSeconds, double? AiEnding = null, double? AiBeginning = null);

/// <summary>Everything the planner weighs for one title.</summary>
/// <param name="Duration">The title's length in seconds.</param>
/// <param name="ChapterStarts">Start of each chapter in seconds, chapter 1 first (from the ripped file).</param>
/// <param name="EpisodeSeconds">Typical episode length (TMDB runtimes, or the release's other episodes),
/// or null to let the boundaries decide how many episodes there are.</param>
/// <param name="EpisodeCount">How many episodes the title is known to hold, if known.</param>
/// <param name="MenuStarts">Chapters a DVD episode menu starts this title at (see
/// <see cref="EpisodeSplitPlanner.MenuEpisodeStarts"/>); taken as given when it fits.</param>
/// <param name="Signals">Measurements per chapter mark, keyed by chapter number.</param>
public sealed record SplitInput(
    double Duration,
    IReadOnlyList<double> ChapterStarts,
    double? EpisodeSeconds = null,
    int? EpisodeCount = null,
    IReadOnlyList<int>? MenuStarts = null,
    IReadOnlyDictionary<int, BoundarySignal>? Signals = null);

/// <summary>One episode of a split title: chapters <see cref="FirstChapter"/>..<see cref="LastChapter"/>.</summary>
/// <param name="LastChapterStart">Where the part's last chapter starts (its closing credits, when the disc
/// gives them a chapter).</param>
public sealed record SplitPart(int FirstChapter, int LastChapter, double Start, double End, double LastChapterStart)
{
    public double Seconds => End - Start;
}

/// <summary>A proposed split: where each episode starts, how sure, and why.</summary>
/// <param name="Source">"menu" (the disc's episode menu), "signals" (fades, silence and lengths) or "ai".</param>
public sealed record SplitPlan(IReadOnlyList<SplitPart> Parts, double Confidence, string Source, string Reason)
{
    /// <summary>The chapters the episodes start at, 1 first.</summary>
    public IReadOnlyList<int> StartChapters => Parts.Select(p => p.FirstChapter).ToList();
}

/// <summary>
/// Works out whether a title holds several episodes back to back and, if so, at which chapter marks
/// they start. Episodes on a DVD start on chapter marks, so this only ever picks among the marks (never
/// a point inside a chapter). Pure: the measurements come in through <see cref="SplitInput"/>.
/// </summary>
public static class EpisodeSplitPlanner
{
    /// <summary>Shortest and longest episode the planner will propose, in seconds.</summary>
    public const double MinEpisodeSeconds = 18 * 60, MaxEpisodeSeconds = 70 * 60;

    /// <summary>Most episodes one title is assumed to hold. Kids' and anime DVDs put eight or more
    /// half-hour episodes in one play-all title.</summary>
    public const int MaxEpisodes = 12;

    // A part may run this far from the expected episode length (TMDB runtimes are rounded and generic).
    private const double LengthTolerance = 0.12;

    /// <summary>
    /// How many episodes a title of <paramref name="titleSeconds"/> probably holds given the typical
    /// episode length, or null when it doesn't look like a whole number (2 or more) of episodes.
    /// </summary>
    public static int? LikelyEpisodeCount(double titleSeconds, double episodeSeconds)
    {
        if (episodeSeconds <= 0) return null;
        var k = (int)Math.Round(titleSeconds / episodeSeconds);
        if (k is < 2 or > MaxEpisodes) return null;
        return Math.Abs(titleSeconds - k * episodeSeconds) <= LengthTolerance * k * episodeSeconds ? k : null;
    }

    /// <summary>
    /// Whether a title is worth checking for several episodes, before it's ripped: long enough for two
    /// episodes of the release's typical length (or, with no length known, for two of the shortest).
    /// </summary>
    public static bool IsCandidate(double titleSeconds, double? episodeSeconds) =>
        episodeSeconds is double ep
            ? LikelyEpisodeCount(titleSeconds, ep) is not null
            : titleSeconds >= 2 * MinEpisodeSeconds + 4 * 60 && titleSeconds <= MaxEpisodes * MaxEpisodeSeconds;

    /// <summary>
    /// The typical episode length of a release, from the lengths of its episode-sized titles (the median,
    /// so a long finale doesn't skew it), or null when it has fewer than two.
    /// </summary>
    public static double? TypicalEpisodeSeconds(IEnumerable<double> titleSeconds)
    {
        var episodes = titleSeconds.Where(s => s is >= MinEpisodeSeconds and <= MaxEpisodeSeconds).Order().ToList();
        if (episodes.Count < 2) return null;
        return episodes.Count % 2 == 1
            ? episodes[episodes.Count / 2]
            : (episodes[episodes.Count / 2 - 1] + episodes[episodes.Count / 2]) / 2;
    }

    /// <summary>
    /// The chapters a DVD's episode menu starts <paramref name="dvdTitle"/> at, or null when no menu
    /// looks like one. An episode menu has a few buttons into the title at spread-out chapters; a scene
    /// selection menu (one button per chapter, a page of consecutive chapters) is not one.
    /// </summary>
    public static IReadOnlyList<int>? MenuEpisodeStarts(DvdHints hints, int dvdTitle, int chapterCount)
    {
        IReadOnlyList<int>? best = null;
        foreach (var menu in hints.Menus)
        {
            var chapters = menu.Buttons
                .Where(b => b.Action.Kind == DvdActionKind.PlayTitle && b.Action.Title == dvdTitle)
                .Select(b => b.Action.Chapter ?? 1)
                .Where(c => c >= 1 && c <= chapterCount)
                .Distinct()
                .Order()
                .ToList();
            if (chapters.Count(c => c > 1) < 1) continue;
            // Consecutive chapters are a scene-selection page, whatever else the menu has.
            var later = chapters.Where(c => c > 1).ToList();
            if (later.Count >= 2 && later[^1] - later[0] + 1 == later.Count) continue;
            if (chapters.Zip(chapters.Skip(1)).Any(p => p.Second - p.First < 2)) continue;
            var starts = chapters[0] == 1 ? chapters : [1, .. chapters];
            if (starts.Count is < 2 or > MaxEpisodes) continue;
            if (best is null || starts.Count > best.Count) best = starts;
        }
        return best;
    }

    /// <summary>
    /// The best split of the title, or null when it doesn't look like several episodes. A menu answer that
    /// gives plausible episode lengths wins outright; otherwise every set of chapter marks is scored by
    /// how well its parts match the episode length plus how much each chosen mark looks like an episode
    /// change.
    /// </summary>
    public static SplitPlan? Plan(SplitInput input)
    {
        var starts = CleanStarts(input.ChapterStarts, input.Duration);
        if (starts.Count < 2 || input.Duration < 2 * MinEpisodeSeconds) return null;

        if (input.MenuStarts is { Count: >= 2 } menu && FromStarts(menu, starts, input.Duration) is { } menuParts
            && menuParts.All(p => p.Seconds is >= MinEpisodeSeconds and <= MaxEpisodeSeconds))
        {
            return new SplitPlan(menuParts, 0.95, "menu",
                $"The disc's episode menu starts {menuParts.Count} episodes at chapters {Join(menu)}.");
        }

        var marks = MarkScores(starts, input.Duration, input.Signals);
        Candidate? best = null;
        foreach (var k in Counts(input, starts.Count))
        {
            var expected = input.EpisodeSeconds ?? input.Duration / k;
            if (Best(starts, input.Duration, k, expected, marks) is { } c
                && (best is null || c.Score > best.Score))
                best = c;
        }
        if (best is null) return null;

        var parts = FromStarts(best.Starts, starts, input.Duration)!;
        var signals = best.Starts.Skip(1)
            .Select(c => input.Signals?.GetValueOrDefault(c))
            .ToList();
        var measured = signals.All(s => s is not null);
        var strength = measured ? best.Starts.Skip(1).Average(c => marks.GetValueOrDefault(c)) : 0;
        var fit = 1 - parts.Max(p => Math.Abs(p.Seconds - best.Expected) / best.Expected);

        // Without the episode length or any measurement, a guess at a number of equal parts says little.
        if (!measured && input.EpisodeSeconds is null && input.EpisodeCount is null) return null;
        // An unknown count needs the marks to back it up: lengths alone fit 2, 3 or 4 parts equally well.
        if (input.EpisodeSeconds is null && input.EpisodeCount is null && strength < 0.5) return null;

        var usedAi = signals.Any(s => s?.AiEnding is not null);
        var confidence = Math.Clamp(measured ? 0.45 * fit + 0.55 * strength : 0.6 * fit, 0, 0.9);
        return new SplitPlan(parts, Math.Round(confidence, 2), usedAi ? "ai" : "signals",
            Reason(parts, best, signals, input.EpisodeSeconds is not null));
    }

    /// <summary>
    /// The chapter marks worth showing the AI, most promising first: the marks the best split uses for every
    /// plausible episode count, and the marks either side of each (a short closing or preview chapter puts
    /// the real change one mark away). Asking only about one count's marks lets that count win by default:
    /// a title of eight episodes, asked only about every other change, comes back as four.
    /// </summary>
    public static IReadOnlyList<int> MarksWorthAsking(SplitInput input, int max)
    {
        var starts = CleanStarts(input.ChapterStarts, input.Duration);
        if (starts.Count < 2 || max <= 0) return [];
        var marks = MarkScores(starts, input.Duration, input.Signals);
        var votes = new Dictionary<int, int>();
        foreach (var k in Counts(input, starts.Count))
        {
            var expected = input.EpisodeSeconds ?? input.Duration / k;
            if (Best(starts, input.Duration, k, expected, marks) is not { } c) continue;
            foreach (var chapter in c.Starts.Skip(1))
                foreach (var near in (int[])[chapter, chapter - 1, chapter + 1])
                    if (near >= 2 && near <= starts.Count)
                        votes[near] = votes.GetValueOrDefault(near) + (near == chapter ? 2 : 1);
        }
        return votes
            .OrderByDescending(v => v.Value)
            .ThenByDescending(v => marks.GetValueOrDefault(v.Key))
            .ThenBy(v => v.Key)
            .Take(max)
            .Select(v => v.Key)
            .Order()
            .ToList();
    }

    // The episode counts worth trying: the known count, the one the episode length gives, or every count
    // whose parts would be episode length.
    private static IReadOnlyList<int> Counts(SplitInput input, int chapterCount) =>
        (input.EpisodeCount is int known
            ? [known]
            : input.EpisodeSeconds is double ep && LikelyEpisodeCount(input.Duration, ep) is int likely
                ? [likely]
                : Enumerable.Range(2, MaxEpisodes - 1)
                    .Where(k => input.Duration / k is >= MinEpisodeSeconds and <= MaxEpisodeSeconds)
                    .ToList())
        .Where(k => k >= 2 && k <= chapterCount)
        .ToList();

    private sealed record Candidate(IReadOnlyList<int> Starts, double Score, double Expected);

    /// <summary>A credits chapter runs at most this long.</summary>
    private const double CreditsChapterSeconds = 150;

    /// <summary>Black this long at a mark is end credits rolling over black, not a change of episode.</summary>
    private const double CreditsBlackSeconds = 8;

    /// <summary>
    /// 0–1 per chapter mark: how much it looks like an episode change. Act breaks fade to black and dip
    /// the sound too, so the fades are judged against the title's own marks (an episode change is longer
    /// and quieter than its act breaks), plus one cue from the chapter layout: DVDs often give the end
    /// credits a short chapter of their own, so a mark right after a chapter as short as the title's last
    /// one starts a new episode. The AI's answer, when asked, outweighs all of that.
    /// </summary>
    public static IReadOnlyDictionary<int, double> MarkScores(
        IReadOnlyList<double> starts, double duration, IReadOnlyDictionary<int, BoundarySignal>? signals)
    {
        var n = starts.Count;
        var lastLength = duration - starts[^1];
        var measured = signals?.Values.Where(s => s.Chapter >= 2 && s.Chapter <= n).ToList() ?? [];
        var medianSilence = Median(measured.Select(s => s.SilenceSeconds).Where(s => s > 0));
        var medianBlack = Median(measured.Select(s => s.BlackSeconds).Where(s => s > 0 && s < CreditsBlackSeconds));

        var scores = new Dictionary<int, double>();
        for (var c = 2; c <= n; c++)
        {
            var previous = starts[c - 1] - starts[c - 2];
            var credits = previous <= CreditsChapterSeconds && lastLength <= CreditsChapterSeconds
                          && Math.Abs(previous - lastLength) <= Math.Max(20, 0.35 * lastLength) ? 1.0
                : previous <= CreditsChapterSeconds ? 0.4
                : 0;

            if (signals?.GetValueOrDefault(c) is not { } s)
            {
                scores[c] = 0.4 * credits;
                continue;
            }

            var silence = Relative(s.SilenceSeconds, medianSilence, 2);
            var black = s.BlackSeconds >= CreditsBlackSeconds ? -1 : Relative(s.BlackSeconds, medianBlack, 1.5);
            var local = Math.Clamp(0.4 * credits + 0.35 * silence + 0.25 * black, 0, 1);
            // An episode change is an ending AND a beginning: a title sequence after a cold open, or
            // credits starting a chapter early, show only one, so the weaker answer counts for half.
            scores[c] = s.AiEnding is double end && s.AiBeginning is double begin
                ? 0.3 * local + 0.7 * (0.5 * (end + begin) / 2 + 0.5 * Math.Min(end, begin))
                : local;
        }
        return scores;
    }

    // How far above the title's usual value a measurement is: 0 at or below it, 1 at (1 + span)× it.
    private static double Relative(double value, double? usual, double span) =>
        usual is double u && u > 0 ? Math.Clamp((value / u - 1) / span, 0, 1) : Math.Clamp(value / 2, 0, 1);

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0) return null;
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    // Dynamic programming over the chapter marks: best[j, c] = best score of splitting chapters 1..c-1
    // into j parts. A part shorter than half or longer than twice the expected length is never chosen.
    private static Candidate? Best(
        IReadOnlyList<double> starts, double duration, int k, double expected, IReadOnlyDictionary<int, double> marks)
    {
        var n = starts.Count; // chapters 1..n; "chapter n+1" stands for the title's end
        double At(int chapter) => chapter > n ? duration : starts[chapter - 1];
        double PartScore(int first, int next)
        {
            var length = At(next) - At(first);
            if (length < expected * 0.5 || length > expected * 2) return double.NegativeInfinity;
            var deviation = (length - expected) / expected;
            return -4 * deviation * deviation;
        }
        double MarkScore(int chapter) => 1.5 * marks.GetValueOrDefault(chapter);

        var best = new double[k + 1, n + 2];
        var from = new int[k + 1, n + 2];
        for (var j = 0; j <= k; j++)
            for (var c = 0; c <= n + 1; c++)
                best[j, c] = double.NegativeInfinity;
        best[0, 1] = 0;

        for (var j = 1; j <= k; j++)
        {
            // The last part must end at the title's end; earlier ones end before a mark.
            for (var next = 2; next <= n + 1; next++)
            {
                if (j == k && next != n + 1) continue;
                for (var first = 1; first < next; first++)
                {
                    if (double.IsNegativeInfinity(best[j - 1, first])) continue;
                    var score = best[j - 1, first] + PartScore(first, next) + (next <= n ? MarkScore(next) : 0);
                    if (score > best[j, next])
                    {
                        best[j, next] = score;
                        from[j, next] = first;
                    }
                }
            }
        }
        if (double.IsNegativeInfinity(best[k, n + 1])) return null;

        var chosen = new List<int>();
        for (int j = k, at = n + 1; j >= 1; j--)
        {
            at = from[j, at];
            chosen.Add(at);
        }
        chosen.Reverse();
        // Normalise by the part count so 2 and 4 parts compare fairly when the count is unknown.
        return new Candidate(chosen, best[k, n + 1] / k, expected);
    }

    /// <summary>The parts a title splits into when episodes start at <paramref name="startChapters"/> (1
    /// first), from its cleaned chapter starts; null when a chapter doesn't exist.</summary>
    public static IReadOnlyList<SplitPart>? FromStarts(IReadOnlyList<int> startChapters, IReadOnlyList<double> starts, double duration)
    {
        var chapters = startChapters.Distinct().Order().ToList();
        if (chapters.Count == 0 || chapters[0] != 1 || chapters[^1] > starts.Count) return null;
        var parts = new List<SplitPart>();
        for (var i = 0; i < chapters.Count; i++)
        {
            var first = chapters[i];
            var last = i + 1 < chapters.Count ? chapters[i + 1] - 1 : starts.Count;
            var start = i == 0 ? 0 : starts[first - 1];
            var end = i + 1 < chapters.Count ? starts[chapters[i + 1] - 1] : duration;
            parts.Add(new SplitPart(first, last, start, end, last == first ? start : starts[last - 1]));
        }
        return parts;
    }

    /// <summary>Chapter starts in order, without the zero-length marks MakeMKV leaves at the very end of a
    /// title, or duplicates within a second of each other.</summary>
    public static IReadOnlyList<double> CleanStarts(IReadOnlyList<double> starts, double duration)
    {
        var clean = new List<double>();
        foreach (var s in starts.Order())
        {
            if (s >= duration - 1) break;
            if (clean.Count > 0 && s - clean[^1] < 1) continue;
            clean.Add(s);
        }
        return clean;
    }

    // Why the chosen marks look like episode changes, in a sentence or two. The chapters and part lengths
    // are shown next to it, so they aren't repeated; marks that look alike share a sentence, so eight
    // episodes with the same cues read "Every break comes right after a 30-second closing chapter, and the
    // AI saw one episode end and the next begin." rather than the same clause seven times.
    private static string Reason(IReadOnlyList<SplitPart> parts, Candidate best, List<BoundarySignal?> signals, bool lengthKnown)
    {
        var cues = parts.Skip(1).Zip(signals).Select(x =>
        {
            var (part, s) = x;
            var previous = parts.First(p => p.LastChapter == part.FirstChapter - 1);
            var closing = part.Start - previous.LastChapterStart;
            return new MarkCues(
                part.FirstChapter,
                closing is > 0 and <= CreditsChapterSeconds ? (int)Math.Round(closing) : null,
                s?.AiEnding is double e && s.AiBeginning is double b ? (e >= 0.5, b >= 0.5) : null,
                s is { } f && ((f.BlackSeconds is >= 2 and < CreditsBlackSeconds) || f.SilenceSeconds >= 2) ? f : null);
        }).ToList();

        var groups = cues.GroupBy(c => (c.Closing is not null, c.Ai, c.Fade is not null)).ToList();
        var sentences = groups.Select(g => Sentence([.. g], whole: groups.Count == 1));
        var length = lengthKnown ? $" Episodes of this show run about {Math.Round(best.Expected / 60)} minutes." : "";
        return string.Join(" ", sentences) + length;
    }

    private sealed record MarkCues(int Chapter, int? Closing, (bool Ending, bool Beginning)? Ai, BoundarySignal? Fade);

    private static string Sentence(IReadOnlyList<MarkCues> marks, bool whole)
    {
        var one = marks.Count == 1;
        var plural = !whole && !one;
        var subject = whole ? (one ? "the break" : "every break")
            : one ? $"chapter {marks[0].Chapter}"
            : $"chapters {string.Join(", ", marks.SkipLast(1).Select(m => m.Chapter))} and {marks[^1].Chapter}";

        string? fade = marks[0].Fade is null ? null
            : one ? $"{marks[0].Fade!.BlackSeconds:0.#} s of black and {marks[0].Fade!.SilenceSeconds:0.#} s of silence"
            : "a long fade to black and silence";

        string? predicate = null;
        if (marks[0].Closing is not null)
        {
            // Lengths a second or two apart are the same chapter rounded differently.
            var (shortest, longest) = (marks.Min(m => m.Closing!.Value), marks.Max(m => m.Closing!.Value));
            var closing = longest - shortest <= 2
                ? $"a {shortest}-second closing chapter"
                : $"a short closing chapter ({shortest}–{longest} s)";
            predicate = $"{(plural ? "come" : "comes")} right after {closing}{(fade is null ? "" : $", with {fade}")}";
        }
        else if (fade is not null)
            predicate = $"{(plural ? "have" : "has")} {fade}";

        string? ai = marks[0].Ai switch
        {
            (true, true) => "the AI saw one episode end and the next begin",
            (true, false) => "the AI saw an episode end but no new one start",
            (false, true) => "the AI saw a new episode start but no ending",
            (false, false) => "the AI saw no change of episode",
            null => null,
        };

        var sentence = predicate is not null
            ? $"{subject} {predicate}{(ai is null ? "" : marks[0].Ai is (false, false) ? $", but {ai}" : $", and {ai}")}"
            : ai is not null ? $"at {subject}, {ai}"
            : $"{subject} {(plural ? "fit" : "fits")} the episode lengths";
        return char.ToUpperInvariant(sentence[0]) + sentence[1..] + ".";
    }

    private static string Join(IEnumerable<int> chapters) => string.Join(", ", chapters);

    /// <summary>"43:58" or "1:02:05".</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }
}
