using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Contribution;

namespace Riparr.Infrastructure.DiscDb;

/// <summary>
/// Uploads a raw MakeMKV log to TheDiscDB's anonymous contribution endpoints. This is the only part
/// of the contribution flow the app can do without a logged-in session — the user creates the
/// contribution and disc in their browser, then pastes the logs URL (or ids) back so the app can POST
/// the log it already holds in memory (replacing the copy/paste curl command the site otherwise shows).
/// The server validates + parses the log and recomputes the disc hash, so we just send the raw text.
/// </summary>
public sealed class DiscDbContributionClient(HttpClient http, IOptionsMonitor<RiparrOptions> options)
    : IDiscDbContributionClient
{
    private string BaseUrl => options.CurrentValue.Contribution.BaseUrl;

    public async Task<LogUploadResult> UploadLogsAsync(ContributionLogTarget target, string rawLog, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(rawLog, Encoding.UTF8, "text/plain");
            using var response = await http.PostAsync(target.LogsUrl(BaseUrl), content, ct);
            if (response.IsSuccessStatusCode) return new LogUploadResult(true, null);

            var body = await response.Content.ReadAsStringAsync(ct);
            return new LogUploadResult(false, ExtractError(body, response.StatusCode));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LogUploadResult(false, ex.Message);
        }
    }

    public async Task<LogUploadResult> ClearLogErrorAsync(ContributionLogTarget target, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.DeleteAsync(target.LogsErrorUrl(BaseUrl), ct);
            return response.IsSuccessStatusCode
                ? new LogUploadResult(true, null)
                : new LogUploadResult(false, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LogUploadResult(false, ex.Message);
        }
    }

    // The endpoint returns an RFC7807 ProblemDetails on failure; its "detail" wraps the real errors
    // after an "Errors:" marker. Pull out just those lines for a clean message, mirroring the site.
    private static string ExtractError(string responseBody, HttpStatusCode status)
    {
        var fallback = $"Upload failed (HTTP {(int)status}).";
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } text)
            {
                var idx = text.IndexOf("Errors:", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return text;

                var lines = text[(idx + "Errors:".Length)..]
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.TrimStart('-', ' '))
                    .Where(l => l.Length > 0);
                var joined = string.Join(" ", lines);
                return joined.Length > 0 ? joined : fallback;
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through to the generic message.
        }

        return fallback;
    }
}
