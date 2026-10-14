using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Identify;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Eval;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Releases;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Riparr.Tests;

public sealed class SubtitleAndSpeechTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "riparr-subs-" + Guid.NewGuid().ToString("N"));

    public SubtitleAndSpeechTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---- Subtitle sampler (pure) ----------------------------------------------------------------

    [Fact]
    public void Picks_a_full_preferred_language_track_over_forced_and_foreign_ones()
    {
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264"},
              {"index":2,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle","tags":{"language":"fra"},"disposition":{"forced":0}},
              {"index":3,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle","tags":{"language":"eng"},"disposition":{"forced":1}},
              {"index":4,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle","tags":{"language":"eng"},"disposition":{"forced":0}}
            ]}
            """;

        var streams = SubtitleSampler.ParseStreams(json);
        var chosen = SubtitleSampler.Choose(streams, ["eng"]);

        Assert.Equal(3, streams.Count);
        Assert.Equal(new SubtitleStream(2, "hdmv_pgs_subtitle", "eng", false), chosen);
        Assert.False(chosen!.IsText);
    }

    [Fact]
    public void Cues_skip_clear_screen_packets_and_flashes_and_are_spread_across_the_title()
    {
        const string csv = """
            1.001000,3.670000,22839
            4.671000,0.021000,30
            8.675000,0.300000,36181
            10.219000,3.628000,35578
            """;
        Assert.Equal([new SubtitleCue(1.001, 3.67), new SubtitleCue(10.219, 3.628)], SubtitleSampler.ParseCues(csv));

        var many = Enumerable.Range(0, 60).Select(i => new SubtitleCue(i * 10, 2)).ToList();
        var picks = SubtitleSampler.PickCues(many);
        Assert.Equal(6, picks.Count);
        Assert.Equal([50, 150, 250, 350, 450, 550], picks.Select(p => p.Start));
    }

    [Fact]
    public void Sheet_args_render_each_cue_over_its_frame_and_stack_them()
    {
        var args = SubtitleSampler.SheetArgs("in.mkv", 1, [new SubtitleCue(0.5, 2), new SubtitleCue(100, 4)], "out.jpg");

        Assert.Equal(["-ss", "0", "-i", "in.mkv", "-ss", "99", "-i", "in.mkv"], args.Skip(4).Take(8));
        var filter = args[args.ToList().IndexOf("-filter_complex") + 1];
        Assert.Contains("[0:v:0][0:s:1]overlay,trim=start=1.5,", filter);
        Assert.Contains("[1:v:0][1:s:1]overlay,trim=start=2,", filter);
        Assert.EndsWith("vstack=inputs=2[out]", filter);
    }

    [Fact]
    public void Srt_sample_keeps_dialogue_only()
    {
        const string srt = "1\n00:00:01,000 --> 00:00:02,000\n<i>Hello there.</i>\n\n2\n00:00:03,000 --> 00:00:04,000\n{\\an8}General Kenobi!\n";

        Assert.Equal("Hello there.\nGeneral Kenobi!", SubtitleSampler.SampleSrt(srt));
    }

    [Fact]
    public async Task Real_ffmpeg_reads_text_subtitles()
    {
        var extractor = new FfmpegFrameExtractor(TestOptionsMonitor.Of(new RiparrOptions()), NullLogger<FfmpegFrameExtractor>.Instance);
        if (await extractor.GetVersionAsync() is null) return; // no ffmpeg on this machine

        var srt = Path.Combine(_dir, "subs.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:01,000 --> 00:00:03,000\nWe ride at dawn.\n\n2\n00:00:05,000 --> 00:00:07,000\nBring snacks.\n");
        var video = Path.Combine(_dir, "with-subs.mkv");
        var gen = Process.Start(new ProcessStartInfo("ffmpeg",
            ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=10:size=320x240:rate=10", "-i", srt,
             "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:s", "srt", "-metadata:s:s:0", "language=eng", "-y", video])
        { RedirectStandardError = true, UseShellExecute = false })!;
        await gen.WaitForExitAsync();
        Assert.Equal(0, gen.ExitCode);

        var sample = await extractor.SampleSubtitlesAsync(video, Path.Combine(_dir, "subs.jpg"), ["eng"]);

        Assert.NotNull(sample);
        Assert.False(sample.ImageWritten);
        Assert.Equal("We ride at dawn.\nBring snacks.", sample.Text);
    }

    // ---- Sheet service: dialogue for episodic releases -----------------------------------------

    private sealed class FakeFrames(SubtitleSample? sample) : IFrameExtractor
    {
        public int SubtitleCalls { get; private set; }
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>("ffmpeg test");
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, [0xFF, 0xD8]);
            return Task.FromResult(true);
        }
        public Task<SubtitleSample?> SampleSubtitlesAsync(string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default)
        {
            SubtitleCalls++;
            return Task.FromResult(sample);
        }
    }

    private sealed class FakeSpeech : ISpeechTranscriber
    {
        public bool Enabled => true;
        public Task<string?> TranscribeAsync(string videoPath, double durationSeconds, CancellationToken ct = default) =>
            Task.FromResult<string?>($"spoken words at {durationSeconds:0}s");
    }

    private Release Episodes(string? mediaType = "Series")
    {
        var disc = new ReleaseDisc { DiscNumber = 1, ContentHash = "HASH" };
        foreach (var (index, duration) in new[] { (0, "0:22:10"), (1, "0:23:05"), (2, "0:00:45") })
        {
            var path = Path.Combine(_dir, $"t{index}.mkv");
            File.WriteAllBytes(path, [1]);
            disc.Titles.Add(new ReleaseTitle { Index = index, Duration = duration, RipStatus = RipJobStatus.Completed, OutputPath = path });
        }
        return new Release { Id = Guid.NewGuid(), MediaTitle = "Show", MediaType = mediaType, Discs = [disc] };
    }

    [Fact]
    public async Task Episodic_titles_get_dialogue_from_speech_when_they_have_no_subtitles()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dir, Ai = new AiOptions { Enabled = true } });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var frames = new FakeFrames(sample: null);
        var service = new ContactSheetService(store, frames, options, NullLogger<ContactSheetService>.Instance, new FakeSpeech());
        var release = Episodes();
        await store.UpsertAsync(release);

        await service.GenerateAsync(release.Id);

        Assert.Equal(2, frames.SubtitleCalls); // the 45-second title is too short to bother
        Assert.Equal("spoken words at 1330s", await File.ReadAllTextAsync(service.DialoguePath(release.Id, 1, 0)));
        var titles = (await store.GetAsync(release.Id))!.Discs[0].Titles;
        Assert.True(titles[0].SubtitlesSampled);
        Assert.False(titles[2].SubtitlesSampled);
    }

    [Theory]
    [InlineData(false, true)]  // AI off: dialogue is only for AI, so none is gathered
    [InlineData(true, false)]  // feature switched off
    public async Task Dialogue_samples_follow_their_switches(bool aiEnabled, bool dialogueFeature)
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions
        {
            DataPath = _dir,
            Ai = new AiOptions { Enabled = aiEnabled },
            Features = new FeaturesOptions { DialogueSamples = dialogueFeature },
        });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var frames = new FakeFrames(sample: null);
        var service = new ContactSheetService(store, frames, options, NullLogger<ContactSheetService>.Instance, new FakeSpeech());
        var release = Episodes();
        await store.UpsertAsync(release);

        await service.GenerateAsync(release.Id);

        Assert.Equal(0, frames.SubtitleCalls);
        Assert.True(File.Exists(service.SheetPath(release.Id, 1, 0))); // contact sheets still made
    }

    [Fact]
    public void A_movie_with_one_long_title_is_not_episodic()
    {
        var release = Episodes(mediaType: "Movie");
        release.Discs[0].Titles[1].Duration = "1:45:00";

        Assert.False(ContactSheetService.IsEpisodic(release));
        Assert.True(ContactSheetService.IsEpisodic(Episodes()));
    }

    [Fact]
    public void A_release_typed_as_a_movie_is_never_episodic()
    {
        // The Greatest Showman: a 36-minute gallery and a 32-minute play-all look like episodes by length.
        var movie = Episodes(mediaType: "Movie");
        var untyped = Episodes(mediaType: null);

        Assert.False(ContactSheetService.IsEpisodic(movie));
        Assert.True(ContactSheetService.IsEpisodic(untyped));
    }

    [Fact]
    public void Speech_transcript_keeps_spoken_lines_only()
    {
        const string raw = "(upbeat music)\n- Unless you feel like you're getting too old.\n♪ Play that funky music ♪\n[laughs]\n- My back!\n";

        Assert.Equal("Unless you feel like you're getting too old.\nMy back!", WhisperSpeechTranscriber.DialogueOnly(raw));
    }

    [Theory]
    [InlineData("base.en", true)]
    [InlineData("small.en", true)]
    [InlineData("", false)]
    [InlineData("huge", false)]
    public void Speech_model_names_map_to_whisper_models(string name, bool known) =>
        Assert.Equal(known, WhisperSpeechTranscriber.ModelType(name) is not null);

    // ---- Identifier: subtitles + episodes ---------------------------------------------------------

    private sealed class RecordingChat : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            lock (Requests) Requests.Add(list);
            var stageA = list.Last().Contents.OfType<DataContent>().Any();
            var text = stageA
                ? """{"kind":"episode","on_screen_text":"","description":"Two people talk.","suggested_name":"","dialogue":"We ride at dawn.","confidence":0.8}"""
                : """{"proposals":[{"key":"d1t00","type":"Episode","name":"The Ride","season":1,"episode":2,"keep":true,"confidence":0.9,"reason":"Dialogue matches."}]}""";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Episode_titles_send_their_subtitle_strip_and_match_against_tmdb_episodes()
    {
        var chat = new RecordingChat();
        var options = TestOptionsMonitor.Of(new RiparrOptions { Ai = new AiOptions { Enabled = true, ApiKey = "k", RequestsPerMinute = 6000 } });
        var identifier = new OpenAiCompatibleIdentifier(options, NullLogger<OpenAiCompatibleIdentifier>.Instance, _ => chat);
        var title = new TitleEvidence(1, 0, "0:22:10", 1330, "1 GB", 5, "00001.mpls", null, null, null, ["eng"], [1], [2]);
        var evidence = new ReleaseEvidence("Show", 2020, "Series", ["Disc 1"], [title], [], [],
            ["S01E01 \"Pilot\" (23 min): It begins.", "S01E02 \"The Ride\" (23 min): They ride at dawn."]);

        var result = await identifier.IdentifyAsync(evidence);

        Assert.Equal(2, chat.Requests[0].Last().Contents.OfType<DataContent>().Count()); // sheet + subtitle strip
        var discInput = chat.Requests.Last().Last().Text;
        Assert.Contains("We ride at dawn.", discInput);
        Assert.Contains("S01E02", discInput);
        Assert.Equal((1, 2), (result.Proposals[0].Season, result.Proposals[0].Episode));
        Assert.Equal("We ride at dawn.", Assert.Single(result.Observations!).Dialogue);
        Assert.Equal((2, 2L), (evidence.Payload.Images, evidence.Payload.Bytes)); // a 1-byte sheet + a 1-byte strip
    }

    // ---- Eval tool -------------------------------------------------------------------------------

    [Fact]
    public void Eval_maps_riparr_and_makemkv_rip_names_to_title_indices()
    {
        foreach (var name in new[] { "title07 (0_02_14, 1 seg).mkv", "The Movie_t12.mkv", "notes.mkv" })
            File.WriteAllBytes(Path.Combine(_dir, name), [1]);

        var map = RunCommand.MapRips(_dir, disc: null);

        Assert.Equal([7, 12], map.Keys.Order());
    }

    [Fact]
    public void Eval_scores_types_by_family_and_expects_uncatalogued_titles_dropped()
    {
        TitleProposal P(int i, string type, string name, bool keep) => new(1, i, type, name, null, null, keep, 0.9, "");
        var comparison = RunCommand.Compare(
            [P(0, "MainMovie", "The Film", true), P(1, "Featurette", "Making Of", true), P(2, "Other", "Menu", false)],
            [new TruthTitle(0, "MainMovie", "The Film"), new TruthTitle(1, "Extra", "The Making of the Film")],
            []);

        Assert.Equal((3, 2, 2, 3), (comparison.Proposals, comparison.Compared, comparison.TypeMatches, comparison.KeepMatches));
        Assert.Equal(1.0, RunCommand.NameSimilarity("The Film", "the film!"));
        Assert.InRange(comparison.Rows[1].NameSimilarity!.Value, 0.3, 0.6);
    }
}
