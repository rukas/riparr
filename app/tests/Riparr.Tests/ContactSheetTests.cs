using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

public sealed class ContactSheetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "riparr-sheets-" + Guid.NewGuid().ToString("N"));

    public ContactSheetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---- Planning (pure) -----------------------------------------------------------------------

    [Fact]
    public void Frame_times_spread_over_the_title_and_end_near_the_end_card()
    {
        var times = ContactSheet.FrameTimes(600);

        Assert.Equal(9, times.Length);
        Assert.Equal(595, times[^1]);
        Assert.True(times.SkipLast(1).Zip(times.Skip(1)).All(p => p.First < p.Second));
        Assert.True(times[0] > 0 && times[7] < 595);
    }

    [Fact]
    public void Short_titles_still_get_nine_ordered_frames_inside_the_title()
    {
        var times = ContactSheet.FrameTimes(12);

        Assert.Equal(9, times.Length);
        Assert.All(times, t => Assert.InRange(t, 0, 12));
        Assert.Equal(11, times[^1]);
    }

    [Fact]
    public void Parses_the_last_cropdetect_suggestion()
    {
        const string stderr = """
            [Parsed_cropdetect_0 @ 0x1] x1:0 x2:719 y1:60 y2:419 w:720 h:352 x:0 y:64 pts:1 t:0.04 limit:0.09 crop=720:352:0:64
            [Parsed_cropdetect_0 @ 0x1] x1:0 x2:719 y1:60 y2:419 w:720 h:360 x:0 y:60 pts:2 t:0.08 limit:0.09 crop=720:360:0:60
            """;

        Assert.Equal(new Crop(720, 360, 0, 60), ContactSheet.ParseCrop(stderr));
        Assert.Null(ContactSheet.ParseCrop("no suggestions here"));
    }

    [Fact]
    public void Chooses_the_least_aggressive_crop_and_ignores_slivers()
    {
        // A dark scene suggests a tight crop; the widest probe is the real letterbox.
        Crop?[] probes = [new(720, 200, 0, 140), new(720, 360, 0, 60), null];
        Assert.Equal(new Crop(720, 360, 0, 60), ContactSheet.ChooseCrop(probes, 720, 480));

        // Shaving a few lines isn't worth a crop.
        Assert.Null(ContactSheet.ChooseCrop([new Crop(720, 472, 0, 4)], 720, 480));
    }

    [Fact]
    public void Sheet_args_seek_each_input_and_crop_before_scaling()
    {
        var args = ContactSheet.SheetArgs("in.mkv", 600, "out.jpg", new Crop(720, 360, 0, 60));

        Assert.Equal(9, args.Count(a => a == "-i"));
        Assert.Equal("out.jpg", args[^1]);
        var filter = args[args.ToList().IndexOf("-filter_complex") + 1];
        Assert.Contains("crop=720:360:0:60,scale=320:", filter);
        Assert.EndsWith("tile=3x3:padding=4:color=black[out]", filter);
    }

    // ---- Service -------------------------------------------------------------------------------

    private sealed class FakeFrames : IFrameExtractor
    {
        public List<string> Made { get; } = [];
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>("ffmpeg version test");
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default)
        {
            Made.Add(videoPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, [0xFF, 0xD8]);
            return Task.FromResult(true);
        }
    }

    private (ContactSheetService Service, SqliteReleaseStore Store, FakeFrames Frames) Build()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dir });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var frames = new FakeFrames();
        return (new ContactSheetService(store, frames, options, NullLogger<ContactSheetService>.Instance), store, frames);
    }

    private Release ReleaseWithRips(params (int Index, RipJobStatus Status, bool FileExists)[] titles)
    {
        var disc = new ReleaseDisc { DiscNumber = 1, ContentHash = "HASH" };
        foreach (var (index, status, exists) in titles)
        {
            var path = Path.Combine(_dir, $"title{index:00}.mkv");
            if (exists) File.WriteAllBytes(path, [1]);
            disc.Titles.Add(new ReleaseTitle { Index = index, RipStatus = status, OutputPath = path });
        }
        return new Release { Id = Guid.NewGuid(), MediaTitle = "Test", Discs = [disc] };
    }

    [Fact]
    public async Task Makes_sheets_for_completed_rips_on_disk_and_flags_them()
    {
        var (service, store, frames) = Build();
        var release = ReleaseWithRips((0, RipJobStatus.Completed, true), (1, RipJobStatus.Failed, true), (2, RipJobStatus.Completed, false));
        await store.UpsertAsync(release);

        var made = await service.GenerateAsync(release.Id);

        Assert.Equal(1, made);
        Assert.Single(frames.Made);
        Assert.True(File.Exists(service.SheetPath(release.Id, 1, 0)));
        var titles = (await store.GetAsync(release.Id))!.Discs[0].Titles;
        Assert.True(titles.Single(t => t.Index == 0).HasContactSheet);
        Assert.False(titles.Single(t => t.Index == 1).HasContactSheet);

        // A second run has nothing left to do.
        Assert.Equal(0, await service.GenerateAsync(release.Id));
        Assert.Single(frames.Made);
    }

    [Fact]
    public async Task Prune_removes_evidence_of_promoted_and_deleted_releases_only()
    {
        var (service, store, _) = Build();
        var kept = ReleaseWithRips((0, RipJobStatus.Completed, true));
        var promoted = ReleaseWithRips((0, RipJobStatus.Completed, true));
        promoted.PromotedAt = DateTimeOffset.UtcNow;
        await store.UpsertAsync(kept);
        await store.UpsertAsync(promoted);
        await service.GenerateAsync(kept.Id);
        await service.GenerateAsync(promoted.Id);
        var orphan = service.ReleaseDirectory(Guid.NewGuid());
        Directory.CreateDirectory(orphan);

        var removed = await service.PruneAsync();

        Assert.Equal(2, removed);
        Assert.True(Directory.Exists(service.ReleaseDirectory(kept.Id)));
        Assert.False(Directory.Exists(service.ReleaseDirectory(promoted.Id)));
        Assert.False(Directory.Exists(orphan));
    }

    // ---- Real ffmpeg (skips where it isn't installed) ------------------------------------------

    [Fact]
    public async Task Real_ffmpeg_crops_a_letterboxed_video_into_a_3x3_sheet()
    {
        var extractor = new FfmpegFrameExtractor(TestOptionsMonitor.Of(new RiparrOptions()), NullLogger<FfmpegFrameExtractor>.Instance);
        if (await extractor.GetVersionAsync() is null) return; // no ffmpeg on this machine

        // 16:9 picture letterboxed into a 4:3 frame: 640x360 test pattern padded to 640x480.
        var video = Path.Combine(_dir, "letterboxed.mkv");
        var gen = Process.Start(new ProcessStartInfo("ffmpeg",
            ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=30:size=640x360:rate=25",
             "-vf", "pad=640:480:0:60:black", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", video])
        { RedirectStandardError = true, UseShellExecute = false })!;
        await gen.WaitForExitAsync();
        Assert.Equal(0, gen.ExitCode);

        var sheet = Path.Combine(_dir, "sheet.jpg");
        Assert.True(await extractor.CreateContactSheetAsync(video, sheet));

        var probe = Process.Start(new ProcessStartInfo("ffprobe",
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", sheet])
        { RedirectStandardOutput = true, UseShellExecute = false })!;
        var size = (await probe.StandardOutput.ReadToEndAsync()).Trim();
        // 3 tiles of 320 + 4px padding; cropped to 16:9 each tile is 180 high (uncropped 4:3 would be 240).
        Assert.Equal("968,548", size);
    }
}
