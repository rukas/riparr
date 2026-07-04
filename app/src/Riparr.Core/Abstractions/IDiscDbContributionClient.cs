using Riparr.Core.Contribution;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Talks to the one part of TheDiscDB's contribution flow that doesn't require an authenticated
/// session: the anonymous disc-log endpoints. Everything else (creating the contribution, adding a
/// disc, identifying titles) needs a logged-in browser and is handled by the user on thediscdb.com.
/// </summary>
public interface IDiscDbContributionClient
{
    /// <summary>POST a raw <c>makemkvcon --robot info</c> log to the target disc (text/plain).</summary>
    Task<LogUploadResult> UploadLogsAsync(ContributionLogTarget target, string rawLog, CancellationToken ct = default);

    /// <summary>Clear a prior log-upload error on the target disc so the user can retry.</summary>
    Task<LogUploadResult> ClearLogErrorAsync(ContributionLogTarget target, CancellationToken ct = default);
}

/// <summary>Outcome of a log upload (or error-reset) call.</summary>
public sealed record LogUploadResult(bool Success, string? Error);
