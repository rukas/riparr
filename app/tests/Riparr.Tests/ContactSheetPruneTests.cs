using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Models;
using Riparr.Core.Releases;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Releases;

namespace Riparr.Tests;

public sealed class ContactSheetPruneTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("riparr-prune-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class NoFrames : IFrameExtractor
    {
        public Task<string?> GetVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> CreateContactSheetAsync(string videoPath, string outputPath, CancellationToken ct = default) => Task.FromResult(false);
        public Task<SubtitleSample?> SampleSubtitlesAsync(string videoPath, string imagePath, IReadOnlyCollection<string> preferredLanguages, CancellationToken ct = default) =>
            Task.FromResult<SubtitleSample?>(null);
    }

    [Fact]
    public async Task Pruning_a_promoted_release_also_clears_its_sheet_flags()
    {
        var options = TestOptionsMonitor.Of(new RiparrOptions { DataPath = _dir });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var sheets = new ContactSheetService(store, new NoFrames(), options, NullLogger<ContactSheetService>.Instance);
        var promoted = new Release
        {
            MediaTitle = "Dennis the Menace Strikes Again",
            PromotedAt = DateTimeOffset.UtcNow,
            Discs =
            [
                new ReleaseDisc
                {
                    Titles = [new ReleaseTitle { Index = 0, RipStatus = RipJobStatus.Completed, HasContactSheet = true, SubtitlesSampled = true }],
                },
            ],
        };
        await store.UpsertAsync(promoted);
        var sheet = sheets.SheetPath(promoted.Id, 1, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(sheet)!);
        await File.WriteAllTextAsync(sheet, "jpg");

        Assert.Equal(1, await sheets.PruneAsync());

        Assert.False(File.Exists(sheet));
        var title = (await store.GetAsync(promoted.Id))!.Discs[0].Titles[0];
        Assert.Equal((false, false), (title.HasContactSheet, title.SubtitlesSampled));
    }
}
