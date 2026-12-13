using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Evidence;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Core.Splitting;
using Riparr.Infrastructure.Evidence;

namespace Riparr.Tests;

// EpisodeSplitService.DetectAsync with `only`: the split editor's "Find the episodes" checks just the title
// the user picked, even one the release-wide check would pass over.
public sealed class EpisodeSplitDetectTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("riparr-split-detect-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // The Smallville two-episode title from EpisodeSplitPlannerTests: episode 2 starts at chapter 7.
    private static readonly double[] Starts =
        [0.067, 483.483, 1228.227, 1828.160, 2240.572, 2661.659, 2703.834, 3043.773, 3820.883, 4522.250, 4887.615, 5312.873];

    private static readonly double[] Black = [3.904, 2.235, 2.503, 1.768, 20.621, 4.538, 1.535, 2.036, 2.436, 2.202, 11.945];
    private static readonly double[] Silence = [1.246, 1.247, 1.110, 1.456, 2.050, 4.115, 1.248, 1.724, 1.711, 1.248, 1.752];

    private sealed class FakeTools : IEpisodeSplitTools
    {
        public readonly List<string> Read = [];

        public Task<IReadOnlyList<double>?> ReadChapterStartsAsync(string videoPath, CancellationToken ct = default)
        {
            Read.Add(Path.GetFileName(videoPath));
            return Task.FromResult<IReadOnlyList<double>?>(Starts);
        }

        public Task<BoundarySignal?> MeasureMarkAsync(string videoPath, int chapter, double at, CancellationToken ct = default) =>
            Task.FromResult<BoundarySignal?>(new BoundarySignal(chapter, Black[chapter - 2], Silence[chapter - 2]));

        public Task<bool> CreateBoundarySheetAsync(string videoPath, double at, double duration, string outputPath, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<bool> CutAsync(string videoPath, double start, double? end, double duration, IReadOnlyList<double> chapterStarts,
            string outputPath, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoTmdb : ITmdbClient
    {
        public bool IsConfigured => false;
        public Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default) =>
            Task.FromResult(TmdbSearchResult.Fail("off"));
    }

    private sealed class NoFrames : IFrameExtractor
    {
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class Store : IReleaseStore
    {
        public Release? Release;
        public Task UpsertAsync(Release release, CancellationToken ct = default) { Release = release; return Task.CompletedTask; }
        public Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default)
        {
            if (Release?.Id == id) mutate(Release);
            return Task.FromResult(Release?.Id == id ? Release : null);
        }
        public Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Release>>(Release is null ? [] : [Release]);
        public Task<Release?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Release?.Id == id ? Release : null);
        public Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default) => Task.FromResult<Release?>(null);
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private (EpisodeSplitService Service, FakeTools Tools, Store Store) Make(Release release)
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dir });
        var store = new Store { Release = release };
        var tools = new FakeTools();
        var sheets = new ContactSheetService(store, new NoFrames(), options, NullLogger<ContactSheetService>.Instance);
        var service = new EpisodeSplitService(store, tools, sheets, new NoTmdb(), options, NullLogger<EpisodeSplitService>.Instance);
        return (service, tools, store);
    }

    private ReleaseTitle Ripped(int index, string duration)
    {
        var path = Path.Combine(_dir, $"title{index:00}.mkv");
        File.WriteAllBytes(path, [0]);
        return new ReleaseTitle { Index = index, Duration = duration, RipStatus = RipJobStatus.Completed, OutputPath = path, Chapters = 12 };
    }

    private static Release Series(params ReleaseTitle[] titles) => new()
    {
        MediaTitle = "Smallville",
        MediaType = "Series",
        Discs =
        [
            new ReleaseDisc
            {
                DiscNumber = 1,
                ContentHash = "HASH",
                DiscInfo = new DiscInfo
                {
                    Name = "DISC",
                    ContentHash = "HASH",
                    Titles = [.. titles.Select(t => new LocalTitle { Index = t.Index, Duration = t.Duration, SegmentMap = $"{t.Index + 1}" })],
                },
                Titles = [.. titles],
            },
        ],
    };

    [Fact]
    public async Task Only_checks_the_chosen_title()
    {
        var release = Series(Ripped(0, "1:29:13"), Ripped(1, "1:29:13"));
        var (service, tools, store) = Make(release);

        var found = await service.DetectAsync(release.Id, recheck: true, only: (1, 1));

        Assert.Equal(1, found);
        Assert.Equal(["title01.mkv"], tools.Read);
        var titles = store.Release!.Discs[0].Titles;
        Assert.Null(titles[0].ChapterStarts);
        Assert.Equal([1, 7], titles[1].SplitProposal!.StartChapters);
    }

    [Fact]
    public async Task A_chosen_title_is_checked_even_when_its_length_isnt_a_whole_number_of_episodes()
    {
        // The release's other titles make episodes look 35 minutes long, so an 89-minute title is 2.5 of
        // them: the release-wide check passes over it, the user's pick doesn't.
        var release = Series(Ripped(0, "0:35:00"), Ripped(1, "0:35:00"), Ripped(2, "1:29:13"));
        var (service, tools, store) = Make(release);

        await service.DetectAsync(release.Id, recheck: true);
        Assert.Empty(tools.Read);

        await service.DetectAsync(release.Id, recheck: true, only: (1, 2));
        Assert.Equal(["title02.mkv"], tools.Read);
        Assert.NotNull(store.Release!.Discs[0].Titles[2].ChapterStarts);
    }

    [Fact]
    public async Task A_release_wide_check_marks_every_title_it_looked_at_even_ones_it_passed_over()
    {
        var release = Series(Ripped(0, "0:22:00"), Ripped(1, "1:29:13"));
        var (service, tools, store) = Make(release);

        await service.DetectAsync(release.Id);

        Assert.Equal(["title01.mkv"], tools.Read);
        Assert.All(store.Release!.Discs[0].Titles, t => Assert.True(t.SplitChecked));
        Assert.False(DiscPrep.NeedsSplitCheck(store.Release.Discs[0]));
    }

    [Fact]
    public async Task Checking_one_chosen_title_doesnt_mark_the_others()
    {
        var release = Series(Ripped(0, "1:29:13"), Ripped(1, "1:29:13"));
        var (service, _, store) = Make(release);

        await service.DetectAsync(release.Id, recheck: true, only: (1, 1));

        Assert.False(store.Release!.Discs[0].Titles[0].SplitChecked);
        Assert.True(DiscPrep.NeedsSplitCheck(store.Release.Discs[0]));
    }
}
