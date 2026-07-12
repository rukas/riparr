using Riparr.Core.Abstractions;
using Riparr.Core.Contribution;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Services;

namespace Riparr.Tests;

public class ContributionImportCheckerTests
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

    private sealed class FakeClient : IDiscDbContributionClient
    {
        public ContributionStatusesResult StatusResult = new(true, null, new Dictionary<string, string>());
        public int StatusCalls;
        public Task<ContributionStatusesResult> GetMyContributionStatusesAsync(CancellationToken ct = default)
        {
            StatusCalls++;
            return Task.FromResult(StatusResult);
        }
        public Task<ContributionSubmitResult> SubmitContributionAsync(ContributionPlan plan, string rawLog,
            string? existingContributionId = null, string? existingDiscId = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<BoxsetCreateResult> CreateBoxsetAsync(BoxsetPlan plan, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ExternalMetadataResult> GetExternalMetadataAsync(string externalId, string? mediaType = "movie", CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<LogUploadResult> UploadLogsAsync(ContributionLogTarget target, string rawLog, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<LogUploadResult> ClearLogErrorAsync(ContributionLogTarget target, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static Release SubmittedRelease(string contributionId, string? status = null) => new()
    {
        MediaTitle = "Some Movie",
        Discs =
        [
            new ReleaseDisc { ContentHash = "hash-" + contributionId, ContributeSubmitted = true, ContributionId = contributionId, ContributionStatus = status },
        ],
    };

    [Fact]
    public async Task MarksDiscImportedWhenServerReportsImported()
    {
        var store = new FakeStore();
        await store.UpsertAsync(SubmittedRelease("abc", "PENDING"));
        var client = new FakeClient
        {
            StatusResult = new(true, null, new Dictionary<string, string> { ["abc"] = "IMPORTED" }),
        };

        var changed = await new ContributionImportChecker(store, client).RefreshAsync(force: true);

        Assert.True(changed);
        var disc = store.Releases.Single().Discs.Single();
        Assert.Equal("IMPORTED", disc.ContributionStatus);
        Assert.True(disc.ContributionImported);
        Assert.True(store.Releases.Single().AllImported);
    }

    [Fact]
    public async Task NoChangeWhenStatusUnchangedOrUnknownId()
    {
        var store = new FakeStore();
        await store.UpsertAsync(SubmittedRelease("same", "PENDING"));
        await store.UpsertAsync(SubmittedRelease("missing"));
        var client = new FakeClient
        {
            StatusResult = new(true, null, new Dictionary<string, string> { ["same"] = "PENDING" }),
        };

        var changed = await new ContributionImportChecker(store, client).RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Null(store.Releases.Single(r => r.Discs[0].ContributionId == "missing").Discs[0].ContributionStatus);
    }

    [Fact]
    public async Task SkipsPollWhenNothingNeedsChecking()
    {
        var store = new FakeStore();
        await store.UpsertAsync(SubmittedRelease("done", "IMPORTED")); // terminal — never re-checked
        await store.UpsertAsync(new Release { Discs = [new ReleaseDisc { ContentHash = "h" }] }); // not submitted
        var client = new FakeClient();

        var changed = await new ContributionImportChecker(store, client).RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Equal(0, client.StatusCalls);
    }

    [Fact]
    public async Task FailedPollLeavesStatusesUntouched()
    {
        var store = new FakeStore();
        await store.UpsertAsync(SubmittedRelease("abc", "PENDING"));
        var client = new FakeClient { StatusResult = new(false, "cookie expired", null, CookieExpired: true) };

        var changed = await new ContributionImportChecker(store, client).RefreshAsync(force: true);

        Assert.False(changed);
        Assert.Equal("PENDING", store.Releases.Single().Discs.Single().ContributionStatus);
    }

    [Fact]
    public async Task ThrottlesRepeatedRefreshes()
    {
        var store = new FakeStore();
        await store.UpsertAsync(SubmittedRelease("abc"));
        var client = new FakeClient
        {
            StatusResult = new(true, null, new Dictionary<string, string> { ["abc"] = "PENDING" }),
        };
        var checker = new ContributionImportChecker(store, client);

        await checker.RefreshAsync(force: true);
        await checker.RefreshAsync(); // inside the throttle window — no second call
        Assert.Equal(1, client.StatusCalls);

        await checker.RefreshAsync(force: true);
        Assert.Equal(2, client.StatusCalls);
    }
}
