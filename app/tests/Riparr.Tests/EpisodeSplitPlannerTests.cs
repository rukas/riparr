using Riparr.Core.Evidence;
using Riparr.Core.Splitting;

namespace Riparr.Tests;

public class EpisodeSplitPlannerTests
{
    // Smallville S01E02 + S01E03 (DVD rips) joined into one title, with their own chapter marks: what a
    // "two episodes in one title" disc looks like. Episode 2 ends at 45:03.8 (chapter 7); chapter 6 is its
    // 42-second end-credits chapter, and chapter 12 is episode 3's.
    private const double Duration = 5353.647;

    private static readonly double[] Starts =
        [0.067, 483.483, 1228.227, 1828.160, 2240.572, 2661.659, 2703.834, 3043.773, 3820.883, 4522.250, 4887.615, 5312.873];

    // Measured with ffmpeg blackdetect (pix_th 0.10) and silencedetect (-45 dB) around each mark: every
    // act break fades for ~2 s with ~1.2 s of silence; the episode change is quieter and longer, and the
    // credits roll over black (chapters 6 and 12).
    private static readonly Dictionary<int, BoundarySignal> Measured = new()
    {
        [2] = new(2, 3.904, 1.246),
        [3] = new(3, 2.235, 1.247),
        [4] = new(4, 2.503, 1.110),
        [5] = new(5, 1.768, 1.456),
        [6] = new(6, 20.621, 2.050),
        [7] = new(7, 4.538, 4.115),
        [8] = new(8, 1.535, 1.248),
        [9] = new(9, 2.036, 1.724),
        [10] = new(10, 2.436, 1.711),
        [11] = new(11, 2.202, 1.248),
        [12] = new(12, 11.945, 1.752),
    };

    [Fact]
    public void Real_two_episode_title_splits_after_the_credits_chapter_with_no_episode_length()
    {
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, Signals: Measured));

        Assert.NotNull(plan);
        Assert.Equal([1, 7], plan!.StartChapters);
        Assert.Equal("signals", plan.Source);
        Assert.Equal(2703.834, plan.Parts[1].Start, 3);
        Assert.Equal(Duration, plan.Parts[1].End, 3);
        Assert.True(plan.Confidence >= 0.7, $"confidence {plan.Confidence}");
        Assert.Equal("The break comes right after a 42-second closing chapter, with 4.5 s of black and 4.1 s of silence.", plan.Reason);
    }

    [Fact]
    public void Real_two_episode_title_splits_the_same_with_TMDB_runtimes()
    {
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, EpisodeSeconds: 44 * 60, Signals: Measured));

        Assert.Equal([1, 7], plan!.StartChapters);
        Assert.EndsWith(" Episodes of this show run about 44 minutes.", plan.Reason);
    }

    [Fact]
    public void Chapter_layout_alone_finds_the_boundary_when_the_episode_length_is_known()
    {
        // No fades measured: the short closing chapter before chapter 7, matching the title's last chapter,
        // beats chapter 6 even though chapter 6 splits the length more evenly.
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, EpisodeSeconds: 44 * 60));

        Assert.Equal([1, 7], plan!.StartChapters);
    }

    [Fact]
    public void Lengths_alone_with_no_episode_length_are_not_a_proposal()
    {
        Assert.Null(EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts)));
    }

    [Fact]
    public void A_menu_answer_wins_when_its_parts_are_episode_length()
    {
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, MenuStarts: [1, 7], Signals: Measured));

        Assert.Equal("menu", plan!.Source);
        Assert.Equal([1, 7], plan.StartChapters);
        Assert.Equal(0.95, plan.Confidence);
    }

    [Fact]
    public void A_menu_answer_with_impossible_lengths_is_ignored()
    {
        // Chapters 1 and 2 would make a 8-minute "episode": not an episode menu after all.
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, MenuStarts: [1, 2], Signals: Measured));

        Assert.Equal("signals", plan!.Source);
        Assert.Equal([1, 7], plan.StartChapters);
    }

    [Fact]
    public void A_single_episode_is_never_split()
    {
        double[] starts = [0, 483.483, 1228.227, 1828.160, 2240.572, 2661.659];
        Assert.Null(EpisodeSplitPlanner.Plan(new SplitInput(2703.767, starts, EpisodeSeconds: 44 * 60)));
        Assert.Null(EpisodeSplitPlanner.Plan(new SplitInput(2703.767, starts)));
    }

    [Fact]
    public void A_movie_with_even_act_break_fades_and_no_episode_length_is_not_split()
    {
        // 95 minutes, a chapter every ~8 minutes, every mark the same short fade: nothing stands out.
        var starts = Enumerable.Range(0, 12).Select(i => i * 475.0).ToArray();
        var signals = Enumerable.Range(2, 11).ToDictionary(c => c, c => new BoundarySignal(c, 1.0, 0.8));

        Assert.Null(EpisodeSplitPlanner.Plan(new SplitInput(5700, starts, Signals: signals)));
    }

    [Fact]
    public void Four_episodes_follow_the_strongest_marks()
    {
        // Four 22-minute episodes, three chapters each, the episode changes quieter than the act breaks.
        var starts = new List<double>();
        var signals = new Dictionary<int, BoundarySignal>();
        for (var e = 0; e < 4; e++)
            foreach (var offset in new[] { 0.0, 420, 900 })
                starts.Add(e * 1320 + offset);
        for (var c = 2; c <= starts.Count; c++)
            signals[c] = (c - 1) % 3 == 0 ? new BoundarySignal(c, 3, 4) : new BoundarySignal(c, 1.5, 1.0);

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(4 * 1320, starts, Signals: signals));

        Assert.Equal([1, 4, 7, 10], plan!.StartChapters);
        Assert.All(plan.Parts, p => Assert.Equal(1320, p.Seconds, 1));
    }

    [Fact]
    public void AI_answers_outweigh_the_fades()
    {
        // The fades favour chapter 9, but the AI saw an ending and a new start only at chapter 7.
        var signals = Measured.ToDictionary(kv => kv.Key, kv => kv.Value with { AiEnding = 0.05, AiBeginning = 0.05 });
        signals[9] = new BoundarySignal(9, 5, 5, 0.1, 0.1);
        signals[7] = signals[7] with { AiEnding = 0.95, AiBeginning = 0.9 };

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, EpisodeSeconds: 44 * 60, Signals: signals));

        Assert.Equal([1, 7], plan!.StartChapters);
        Assert.Equal("ai", plan.Source);
        Assert.Contains("the AI saw one episode end and the next begin", plan.Reason);
    }

    [Fact]
    public void Real_three_episode_Blu_ray_title_with_no_episode_length_splits_after_each_closing_chapter()
    {
        // The Office S1E01-E03 (Blu-ray remuxes) joined: each episode has a 55 s cold-open chapter and a 32 s
        // closing chapter. The mark where the credits start (4, 9, 14) is quieter for longer than the real
        // boundary, so the chapter layout has to decide; the count (3, not 2) isn't given.
        double[] starts = [0, 54.721, 590.965, 1372.746, 1405.153, 1459.874, 1883.339, 2131.587, 2704.534, 2736.232, 2790.953, 3050.963, 3568.939, 4050.92];
        var signals = new Dictionary<int, BoundarySignal>
        {
            [2] = new(2, 0.96, 0), [3] = new(3, 1.00, 1.90), [4] = new(4, 4.96, 7.98), [5] = new(5, 3.63, 2.12),
            [6] = new(6, 0.33, 0), [7] = new(7, 1.13, 1.55), [8] = new(8, 1.09, 1.29), [9] = new(9, 3.17, 8.34),
            [10] = new(10, 3.63, 2.11), [11] = new(11, 0.13, 0), [12] = new(12, 1.17, 1.06), [13] = new(13, 0, 1.15),
            [14] = new(14, 3.05, 8.00),
        };

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(4082.9, starts, Signals: signals));

        Assert.Equal([1, 5, 10], plan!.StartChapters);
        Assert.True(plan.Confidence >= 0.7, $"confidence {plan.Confidence}");
    }

    [Fact]
    public void A_mark_the_AI_sees_only_one_side_of_does_not_win()
    {
        // Gemini on the real title: chapter 8 is the title sequence after episode 3's cold open (a beginning,
        // no ending), chapter 6 the start of episode 2's credits (an ending, no beginning).
        var signals = Measured.ToDictionary(kv => kv.Key, kv => kv.Value with { AiEnding = 0.0, AiBeginning = 0.0 });
        signals[6] = signals[6] with { AiEnding = 0.8, AiBeginning = 0.05 };
        signals[7] = signals[7] with { AiEnding = 1.0, AiBeginning = 0.95 };
        signals[8] = signals[8] with { AiEnding = 0.05, AiBeginning = 0.95 };
        signals[12] = signals[12] with { AiEnding = 0.9, AiBeginning = 0.0 };

        var scores = EpisodeSplitPlanner.MarkScores(EpisodeSplitPlanner.CleanStarts(Starts, Duration), Duration, signals);
        var plan = EpisodeSplitPlanner.Plan(new SplitInput(Duration, Starts, Signals: signals));

        Assert.True(scores[7] > 0.8, $"chapter 7 {scores[7]}");
        Assert.True(scores[8] < 0.4 && scores[6] < 0.4, $"chapter 6 {scores[6]}, chapter 8 {scores[8]}");
        Assert.Equal([1, 7], plan!.StartChapters);
    }

    // Pokémon (1997) DVD: one 2:51:34 play-all title of eight ~21½-minute episodes, 40 chapters (read off
    // the naming grid). Every episode change is a cluster of 30-second chapters (5–6, 10–11, 15–16, 20–21,
    // 24–26, 30–31, 35–36).
    private const double PokemonDuration = 10294;

    private static readonly double[] PokemonStarts =
    [
        0, 125, 734, 1181, 1261, 1291, 1393, 2065, 2485, 2549, 2579, 2655, 3278, 3711, 3840, 3870, 3954, 4602,
        5054, 5127, 5158, 5260, 5846, 6387, 6418, 6449, 6550, 7135, 7667, 7709, 7740, 7898, 8525, 8950, 9000,
        9031, 9122, 9769, 10220, 10292,
    ];

    [Fact]
    public void Eight_episode_play_all_title_is_a_candidate_and_splits_into_eight()
    {
        Assert.True(EpisodeSplitPlanner.IsCandidate(PokemonDuration, 22 * 60));

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(PokemonDuration, PokemonStarts, EpisodeSeconds: 22 * 60));

        Assert.NotNull(plan);
        Assert.Equal(8, plan!.Parts.Count);
        int[][] clusters = [[5, 6], [10, 11], [15, 16], [20, 21], [24, 25, 26], [30, 31], [35, 36]];
        foreach (var (start, cluster) in plan.StartChapters.Skip(1).Zip(clusters))
            Assert.Contains(start, cluster);
    }

    [Fact]
    public void Eight_episode_play_all_title_splits_with_no_episode_length_when_the_marks_back_it()
    {
        // Each episode change is quiet and dark for longer than the act breaks; the AI isn't needed.
        var changes = new[] { 6, 11, 16, 21, 25, 31, 36 };
        var signals = Enumerable.Range(2, PokemonStarts.Length - 1).ToDictionary(c => c,
            c => changes.Contains(c) ? new BoundarySignal(c, 3.5, 3.0) : new BoundarySignal(c, 1.2, 0.8));

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(PokemonDuration, PokemonStarts, Signals: signals));

        Assert.Equal([1, .. changes], plan!.StartChapters);
    }

    // What the real check saw on this disc: every mark fades and goes quiet for about a second, so only
    // the AI tells the episode changes apart. Each episode starts right after a 30-second chapter.
    private static readonly int[] PokemonEpisodeStarts = [1, 6, 11, 16, 21, 26, 31, 36];

    private static Dictionary<int, BoundarySignal> PokemonFlatSignals() =>
        Enumerable.Range(2, PokemonStarts.Length - 1).ToDictionary(c => c, c => new BoundarySignal(c, 1.1, 1.1));

    [Fact]
    public void Every_episode_change_of_an_eight_episode_title_is_worth_asking_the_AI_about()
    {
        var ask = EpisodeSplitPlanner.MarksWorthAsking(new SplitInput(PokemonDuration, PokemonStarts, Signals: PokemonFlatSignals()), 24);

        Assert.True(ask.Count <= 24, $"{ask.Count} marks");
        foreach (var start in PokemonEpisodeStarts.Skip(1))
            Assert.Contains(start, ask);
    }

    [Fact]
    public void AI_answers_on_every_episode_change_split_eight_episodes_not_four()
    {
        var input = new SplitInput(PokemonDuration, PokemonStarts, Signals: PokemonFlatSignals());
        var signals = PokemonFlatSignals();
        foreach (var c in EpisodeSplitPlanner.MarksWorthAsking(input, 24))
            signals[c] = PokemonEpisodeStarts.Contains(c) ? signals[c] with { AiEnding = 0.9, AiBeginning = 0.9 }
                : PokemonEpisodeStarts.Contains(c + 1) ? signals[c] with { AiEnding = 0.7, AiBeginning = 0.1 }
                : signals[c] with { AiEnding = 0.05, AiBeginning = 0.05 };

        var plan = EpisodeSplitPlanner.Plan(input with { Signals = signals });

        Assert.Equal(PokemonEpisodeStarts, plan!.StartChapters);
        Assert.Equal("ai", plan.Source);
        Assert.Equal("Every break comes right after a 30-second closing chapter, and the AI saw one episode end and the next begin.",
            plan.Reason);
    }

    [Fact]
    public void AI_answers_on_only_every_other_change_give_four_episodes()
    {
        // What happened before the AI was shown every plausible change: it confirmed 11, 21 and 31 and never
        // saw the others, so four 43-minute parts won.
        var signals = PokemonFlatSignals();
        foreach (var c in new[] { 11, 21, 31 })
            signals[c] = signals[c] with { AiEnding = 0.9, AiBeginning = 0.9 };

        var plan = EpisodeSplitPlanner.Plan(new SplitInput(PokemonDuration, PokemonStarts, Signals: signals));

        Assert.Equal([1, 11, 21, 31], plan!.StartChapters);
    }

    [Theory]
    [InlineData(10294, 1320, 8)]
    [InlineData(13 * 1320, 1320, null)] // more than a title is assumed to hold
    [InlineData(5353, 2640, 2)]
    [InlineData(2640, 2640, null)]
    [InlineData(4 * 1320, 1320, 4)]
    [InlineData(3 * 2640 + 1320, 2640, null)] // 3.5 episodes: not a whole number
    public void Likely_episode_count(double title, double episode, int? expected) =>
        Assert.Equal(expected, EpisodeSplitPlanner.LikelyEpisodeCount(title, episode));

    [Fact]
    public void Typical_episode_length_is_the_median_of_episode_sized_titles()
    {
        Assert.Equal(2600, EpisodeSplitPlanner.TypicalEpisodeSeconds([2580, 2600, 2640, 120, 5400 * 2]));
        Assert.Null(EpisodeSplitPlanner.TypicalEpisodeSeconds([2580, 120]));
    }

    [Fact]
    public void Chapter_cleanup_drops_end_marks_and_near_duplicates()
    {
        // MakeMKV leaves zero-length chapters at a title's very end.
        var clean = EpisodeSplitPlanner.CleanStarts([0.066, 483.48, 483.9, 2703.734, 2703.767], 2703.767);
        Assert.Equal([0.066, 483.48], clean);
    }

    // ---- DVD menus ----

    private static DvdButton Jump(int number, int title, int? chapter) =>
        new(1, number, 0, 0, 10, 10, new DvdAction(DvdActionKind.PlayTitle, title, chapter));

    [Fact]
    public void An_episode_menu_gives_the_episode_starts()
    {
        var hints = new DvdHints([], [
            new DvdMenu("VTSM 1", 3, null, [Jump(1, 1, null), Jump(2, 1, 7), Jump(3, 1, 13), Jump(4, 1, 19)]),
        ]);

        Assert.Equal([1, 7, 13, 19], EpisodeSplitPlanner.MenuEpisodeStarts(hints, 1, 24));
    }

    [Fact]
    public void Scene_selection_pages_are_not_episode_menus()
    {
        var hints = new DvdHints([], [
            new DvdMenu("VTSM 1", 4, "chapter", [Jump(1, 1, 1), Jump(2, 1, 2), Jump(3, 1, 3), Jump(4, 1, 4)]),
            new DvdMenu("VTSM 1", 5, null, [Jump(1, 1, 5), Jump(2, 1, 6), Jump(3, 1, 7), Jump(4, 1, 8)]),
        ]);

        Assert.Null(EpisodeSplitPlanner.MenuEpisodeStarts(hints, 1, 24));
    }

    [Fact]
    public void Menus_for_other_titles_are_ignored()
    {
        var hints = new DvdHints([], [new DvdMenu("VTSM 1", 3, null, [Jump(1, 2, null), Jump(2, 2, 7)])]);

        Assert.Null(EpisodeSplitPlanner.MenuEpisodeStarts(hints, 1, 24));
        Assert.Equal([1, 7], EpisodeSplitPlanner.MenuEpisodeStarts(hints, 2, 12));
    }
}

public class SplitBoundaryJudgeTests
{
    [Fact]
    public void Answers_are_read_from_fenced_json_and_clamped()
    {
        var answer = Riparr.Infrastructure.Identify.OpenAiSplitBoundaryJudge.Parse(
            "```json\n{\"ending\": 1.4, \"beginning\": 0.9, \"reason\": \" Credits, then a new scene. \"}\n```");

        Assert.Equal(new Riparr.Core.Abstractions.BoundaryAnswer(1, 0.9, "Credits, then a new scene."), answer);
        Assert.Null(Riparr.Infrastructure.Identify.OpenAiSplitBoundaryJudge.Parse("not json"));
    }

    [Fact]
    public void The_prompt_is_embedded() =>
        Assert.Contains("act breaks", Riparr.Infrastructure.Identify.OpenAiSplitBoundaryJudge.Prompt);
}
