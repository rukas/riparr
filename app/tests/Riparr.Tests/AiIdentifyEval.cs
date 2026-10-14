using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Identify;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Releases;
using Xunit.Abstractions;

namespace Riparr.Tests;

/// <summary>
/// Dev-only evaluation against the real AI provider. No-ops unless RIPARR_EVAL_DATA points at a Riparr
/// data folder (its releases DB + evidence store, e.g. a test instance that ripped the reference discs).
/// Prints every proposal next to the title's authoring label and length, plus token use, so prompt
/// changes can be compared run to run. Spends real tokens.
///
///   $env:RIPARR_EVAL_DATA = 'C:\...\hintsdata'
///   $env:RIPARR_EVAL_RELEASE = 'Greatest'        # optional: substring of the release name
///   $env:RIPARR_EVAL_MODEL = 'gemini-3.8-flash'  # optional
///   dotnet test app/tests/Riparr.Tests --filter FullyQualifiedName~AiIdentifyEval --logger "console;verbosity=detailed"
/// </summary>
public sealed class AiIdentifyEval(ITestOutputHelper output)
{
    private sealed class NoTmdb : ITmdbClient
    {
        public bool IsConfigured => false;
        public Task<TmdbSearchResult> SearchAsync(string query, string? mediaType = null, CancellationToken ct = default) =>
            Task.FromResult(TmdbSearchResult.Success([]));
    }

    [Fact]
    public async Task Evaluate_release_against_the_real_provider()
    {
        var data = Environment.GetEnvironmentVariable("RIPARR_EVAL_DATA");
        if (string.IsNullOrWhiteSpace(data))
        {
            output.WriteLine("SKIPPED: set RIPARR_EVAL_DATA to a Riparr data folder.");
            return;
        }

        var key = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                  ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User) : null);
        var options = TestOptionsMonitor.Of(new RiparrOptions
        {
            DataPath = data,
            Ai = new AiOptions
            {
                Enabled = true,
                ApiKey = key,
                Model = Environment.GetEnvironmentVariable("RIPARR_EVAL_MODEL"),
                RequestsPerMinute = 60,
            },
        });
        var store = new SqliteReleaseStore(options, NullLogger<SqliteReleaseStore>.Instance);
        var sheets = new ContactSheetService(store, new FfmpegFrameExtractor(options, NullLogger<FfmpegFrameExtractor>.Instance),
            options, NullLogger<ContactSheetService>.Instance);
        var identifier = new OpenAiCompatibleIdentifier(options, NullLogger<OpenAiCompatibleIdentifier>.Instance);
        var service = new AiIdentifyService(store, identifier, sheets, new NoTmdb(), options, NullLogger<AiIdentifyService>.Instance);

        var filter = Environment.GetEnvironmentVariable("RIPARR_EVAL_RELEASE");
        var releases = (await store.GetAllAsync())
            .Where(r => filter is null || r.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var release in releases)
        {
            await sheets.GenerateAsync(release.Id);
            var evidence = (await service.BuildEvidenceAsync(release.Id))!;
            output.WriteLine($"== {release.DisplayName}: {evidence.Titles.Count} titles, {evidence.Payload.Images} sheets");

            var result = await identifier.IdentifyAsync(evidence);
            output.WriteLine($"   {(result.Ok ? "ok" : result.Error)} — {result.Requests} requests, {result.InputTokens:N0} in / {result.OutputTokens:N0} out / {result.TotalTokens:N0} total ({result.Model})");
            foreach (var t in evidence.Titles)
            {
                var p = result.Proposals.FirstOrDefault(x => x.DiscNumber == t.DiscNumber && x.TitleIndex == t.TitleIndex);
                output.WriteLine($"   {t.Key} {t.Duration,8} {t.AuthoringLabel ?? t.MenuHint ?? "",-24} {t.Role?.Kind.ToString() ?? "",-9} → " +
                                 (p is null ? "(none)" : $"{p.Type,-12} {p.Name,-40} keep={p.Keep,-5} {p.Confidence:0.00}  {p.Reason}"));
            }
        }
    }
}
