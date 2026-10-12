using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

public sealed class AiIdentifyServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("riparr-ai-svc-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class NoTmdb : ITmdbClient
    {
        public bool IsConfigured => false;
        public Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default) =>
            Task.FromResult(TmdbSearchResult.Success([]));
    }

    private sealed class NoFrames : IFrameExtractor
    {
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default) => Task.FromResult(false);
        public Task<SubtitleSample?> SampleSubtitlesAsync(string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default) =>
            Task.FromResult<SubtitleSample?>(null);
    }

    /// <summary>Names every title it's sent "Named on disc N", remembering what it was sent.</summary>
    private sealed class EchoIdentifier : IDiscIdentifier
    {
        public List<ReleaseEvidence> Calls { get; } = [];

        public Task<IdentificationResult> IdentifyAsync(ReleaseEvidence evidence, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            Calls.Add(evidence);
            var proposals = evidence.Titles.Select(t => new TitleProposal(
                t.DiscNumber, t.TitleIndex, "Extra", $"Named on disc {t.DiscNumber}", null, null, true, 0.9, "test")).ToList();
            return Task.FromResult(new IdentificationResult(true, null, proposals, "fake", "v2", 0, 0, 0, 1));
        }
    }

    private static ReleaseDisc Disc(int number, string hash) => new()
    {
        DiscNumber = number,
        ContentHash = hash,
        Titles = [new ReleaseTitle { Index = 0, Duration = "0:05:00", RipStatus = RipJobStatus.Completed }],
    };

    [Fact]
    public async Task A_per_disc_run_sends_and_records_only_that_disc()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dir, Ai = new AiOptions { Enabled = true } });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var sheets = new ContactSheetService(store, new NoFrames(), options, NullLogger<ContactSheetService>.Instance);
        var identifier = new EchoIdentifier();
        var service = new AiIdentifyService(store, identifier, sheets, new NoTmdb(), options, NullLogger<AiIdentifyService>.Instance);
        var release = new Release { Id = Guid.NewGuid(), MediaTitle = "The Greatest Showman", Discs = [Disc(1, "BD"), Disc(2, "DVD")] };
        release.Discs[0].Titles[0].Proposal = new AiProposal { Name = "Earlier run", CreatedAt = DateTimeOffset.UnixEpoch };
        await store.UpsertAsync(release);

        var result = await service.SuggestAsync(release.Id, discNumber: 2);

        Assert.True(result.Ok);
        var sent = Assert.Single(identifier.Calls);
        Assert.Equal([2], sent.Titles.Select(t => t.DiscNumber).Distinct());
        Assert.Equal(2, sent.DiscNames.Count); // the other disc is still named for context
        var stored = (await store.GetAsync(release.Id))!;
        Assert.Equal("Earlier run", stored.Discs[0].Titles[0].Proposal!.Name);
        Assert.Equal("Named on disc 2", stored.Discs[1].Titles[0].Proposal!.Name);
    }
}
