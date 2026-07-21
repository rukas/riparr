using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

// DiscDbRecheckService: the background "did somebody contribute this disc since we ripped it?" poll.
// Covers candidate gating, the hit path (Identified flips, ReidentifiedAt stamps, Changed fires),
// the miss no-op, throttling, and per-release exception isolation.
public class DiscDbRecheckServiceTests
{
    private sealed class FakeStore : IReleaseStore
    {
        public readonly List<Release> Releases = [];
        public Task UpsertAsync(Release release, CancellationToken ct = default)
        {
            Releases.RemoveAll(r => r.Id == release.Id);
            Releases.Add(release);
            return Task.CompletedTask;
        }
        public Task<Release?> UpdateAsync(Guid id, Action<Release> mutate, CancellationToken ct = default)
        {
            var r = Releases.FirstOrDefault(x => x.Id == id);
            if (r is not null) mutate(r);
            return Task.FromResult(r);
        }
        public Task<IReadOnlyList<Release>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Release>>([.. Releases]);
        public Task<Release?> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Releases.FirstOrDefault(r => r.Id == id));
        public Task<Release?> FindByReleaseAsync(string? upc, string? asin, CancellationToken ct = default) =>
            Task.FromResult<Release?>(null);
        public Task<Release?> FindByContentHashAsync(string contentHash, CancellationToken ct = default) =>
            Task.FromResult<Release?>(null);
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeDiscDbClient : IDiscDbClient
    {
        public readonly Dictionary<string, ReleaseResult> ByHash = [];
        public readonly List<string> HashCalls = [];
        private string? _throwFor;
        public void ThrowOn(string hash) => _throwFor = hash;

        public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default)
        {
            HashCalls.Add(contentHash);
            if (_throwFor == contentHash) throw new InvalidOperationException("boom");
            return Task.FromResult(ByHash.TryGetValue(contentHash, out var r) ? r : null);
        }
        public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
        public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
            Task.FromResult<ReleaseResult?>(null);
    }

    private sealed class FakeRipJobStore : IRipJobStore
    {
        public readonly List<RipJob> Jobs = [];
        public void Add(RipJob job) => Jobs.Add(job);
        public RipJob? Get(Guid id) => Jobs.FirstOrDefault(j => j.Id == id);
        public IReadOnlyList<RipJob> GetAll() => Jobs;
    }

    private static Release UnidentifiedRelease(string contentHash) => new()
    {
        MediaTitle = "Label Guess",
        Discs =
        [
            new ReleaseDisc
            {
                ContentHash = contentHash,
                DiscInfo = new DiscInfo
                {
                    Name = "DISC",
                    ContentHash = contentHash,
                    Titles = [new LocalTitle { Index = 0, Duration = "1:00:00", SegmentMap = "1" }],
                },
                Titles =
                [
                    new ReleaseTitle
                    {
                        Index = 0, Included = true,
                        RipStatus = RipJobStatus.Completed, OutputPath = @"C:\rips\title00.mkv",
                    },
                ],
            },
        ],
    };

    private static ReleaseResult DiscDbHit(string title = "Real Title") => new()
    {
        Source = ReleaseSource.DiscDb,
        MediaItem = new DiscDbMediaItem { Title = title, Year = 2001, Type = "Movie" },
        Release = new DiscDbRelease { FullTitle = title, Upc = "123", Discs = [] },
    };

    private static DiscDbRecheckService Service(FakeStore store, FakeDiscDbClient client, FakeRipJobStore? jobs = null) =>
        new(store, jobs ?? new FakeRipJobStore(), client,
            TestOptionsMonitor.Of(new RiparrOptions()),
            NullLogger<DiscDbRecheckService>.Instance);

    [Fact]
    public async Task HitFlipsIdentifiedStampsReidentifiedAtAndRaisesChanged()
    {
        var store = new FakeStore();
        await store.UpsertAsync(UnidentifiedRelease("HASH1"));
        var client = new FakeDiscDbClient { ByHash = { ["HASH1"] = DiscDbHit() } };
        var service = Service(store, client);
        var changedEvents = 0;
        service.Changed += () => changedEvents++;

        var changed = await service.RefreshAsync(force: true);

        Assert.True(changed);
        Assert.Equal(1, changedEvents);
        var release = store.Releases.Single();
        Assert.True(release.Identified);
        Assert.NotNull(release.ReidentifiedAt);
        Assert.Null(release.PromotedAt);
        Assert.Equal("Real Title", release.MediaTitle);
        Assert.Equal(ReleaseSource.DiscDb, release.Source);
        // Rip outcomes untouched.
        var title = release.Discs.Single().Titles.Single();
        Assert.Equal(RipJobStatus.Completed, title.RipStatus);
        Assert.Equal(@"C:\rips\title00.mkv", title.OutputPath);
    }

    [Fact]
    public async Task MissIsANoOp()
    {
        var store = new FakeStore();
        await store.UpsertAsync(UnidentifiedRelease("HASH1"));
        var client = new FakeDiscDbClient(); // no entries — every lookup misses
        var service = Service(store, client);
        var changedEvents = 0;
        service.Changed += () => changedEvents++;

        var changed = await service.RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Equal(0, changedEvents);
        Assert.Single(client.HashCalls);
        var release = store.Releases.Single();
        Assert.False(release.Identified);
        Assert.Null(release.ReidentifiedAt);
    }

    [Fact]
    public async Task GatingSkipsIdentifiedPromotedPseudoHashAndActivelyRipping()
    {
        var store = new FakeStore();
        var identified = UnidentifiedRelease("H-IDENTIFIED");
        identified.Identified = true;
        await store.UpsertAsync(identified);

        var promoted = UnidentifiedRelease("H-PROMOTED");
        promoted.PromotedAt = DateTimeOffset.UtcNow;
        await store.UpsertAsync(promoted);

        await store.UpsertAsync(UnidentifiedRelease("mkv:PSEUDO"));

        var ripping = UnidentifiedRelease("H-RIPPING");
        await store.UpsertAsync(ripping);
        var jobs = new FakeRipJobStore();
        jobs.Add(new RipJob
        {
            ReleaseId = ripping.Id, Status = RipJobStatus.Running,
            DriveIndex = 0, DiscName = "DISC", OutputDirectory = @"C:\out", Titles = [],
        });

        var client = new FakeDiscDbClient();
        var changed = await Service(store, client, jobs).RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Empty(client.HashCalls); // zero candidates ⇒ zero HTTP calls
    }

    [Fact]
    public async Task SubmittedButUnidentifiedReleaseIsStillRechecked()
    {
        // The user's own contribution being imported upstream is exactly when the hash lookup starts
        // succeeding — AllSubmitted must not exclude a release from the re-check.
        var store = new FakeStore();
        var submitted = UnidentifiedRelease("HASH1");
        submitted.Discs[0].ContributeSubmitted = true;
        await store.UpsertAsync(submitted);
        var client = new FakeDiscDbClient { ByHash = { ["HASH1"] = DiscDbHit() } };

        var changed = await Service(store, client).RefreshAsync(force: true);

        Assert.True(changed);
        Assert.True(store.Releases.Single().Identified);
    }

    [Fact]
    public async Task ThrottlesRepeatedRefreshes()
    {
        var store = new FakeStore();
        await store.UpsertAsync(UnidentifiedRelease("HASH1"));
        var client = new FakeDiscDbClient();
        var service = Service(store, client);

        await service.RefreshAsync(force: true);
        await service.RefreshAsync(); // inside the throttle window — no second lookup
        Assert.Single(client.HashCalls);

        await service.RefreshAsync(force: true);
        Assert.Equal(2, client.HashCalls.Count);
    }

    [Fact]
    public async Task DisabledSettingSkipsEverything()
    {
        var store = new FakeStore();
        await store.UpsertAsync(UnidentifiedRelease("HASH1"));
        var client = new FakeDiscDbClient { ByHash = { ["HASH1"] = DiscDbHit() } };
        var options = new RiparrOptions();
        options.DiscDb.RecheckEnabled = false;
        var service = new DiscDbRecheckService(store, new FakeRipJobStore(), client,
            TestOptionsMonitor.Of(options), NullLogger<DiscDbRecheckService>.Instance);

        var changed = await service.RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Empty(client.HashCalls);
    }

    [Fact]
    public async Task ExceptionOnOneReleaseDoesNotAbortTheBatch()
    {
        var store = new FakeStore();
        await store.UpsertAsync(UnidentifiedRelease("H-BOOM"));
        await store.UpsertAsync(UnidentifiedRelease("H-OK"));
        var client = new FakeDiscDbClient { ByHash = { ["H-OK"] = DiscDbHit() } };
        client.ThrowOn("H-BOOM");

        var changed = await Service(store, client).RefreshAsync(force: true);

        Assert.True(changed);
        Assert.True(store.Releases.Single(r => r.FindDisc("H-OK") is not null).Identified);
        Assert.False(store.Releases.Single(r => r.FindDisc("H-BOOM") is not null).Identified);
    }
}
