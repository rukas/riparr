using Riparr.Core.Contribution;

namespace Riparr.Core.Abstractions;

/// <summary>
/// Talks to TheDiscDB's contribution flow. The disc-log endpoints are anonymous; the create/add
/// mutations (<see cref="SubmitContributionAsync"/>) go through the authenticated GraphQL API, replaying
/// the user's captured session cookie (an API key can't own a contribution). When no cookie is
/// configured the app falls back to the guided hand-off and only the log upload is automated.
/// </summary>
public interface IDiscDbContributionClient
{
    /// <summary>
    /// Create the contribution + disc + titles for one disc via the authenticated GraphQL API, then
    /// upload its raw MakeMKV log. Idempotent/resumable: pass the ids already created for this disc
    /// (<paramref name="existingContributionId"/>/<paramref name="existingDiscId"/>) to resume after a
    /// mid-flow failure instead of creating duplicates. The returned ids should be persisted as soon as
    /// they're known.
    /// </summary>
    Task<ContributionSubmitResult> SubmitContributionAsync(
        ContributionPlan plan,
        string rawLog,
        string? existingContributionId = null,
        string? existingDiscId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Read the review status of every contribution owned by the session user (paged
    /// <c>myContributions</c> query), keyed by encoded contribution id. Used to detect when a submitted
    /// contribution has been imported into the public catalogue. Requires the session cookie.
    /// </summary>
    Task<ContributionStatusesResult> GetMyContributionStatusesAsync(CancellationToken ct = default);

    /// <summary>
    /// Create a boxset draft via the authenticated GraphQL API (<c>createBoxset</c>). The returned
    /// id is passed as <see cref="ContributionPlan.BoxsetId"/> on each member movie's contribution
    /// and should be persisted for resume, like the contribution ids.
    /// </summary>
    Task<BoxsetCreateResult> CreateBoxsetAsync(BoxsetPlan plan, CancellationToken ct = default);

    /// <summary>
    /// Look up a title's metadata by external id via TheDiscDB's <c>externalData</c> mutation (its
    /// own TMDB proxy - no TMDB API key needed). Used to auto-fill a movie's year from its TMDB id.
    /// </summary>
    Task<ExternalMetadataResult> GetExternalMetadataAsync(
        string externalId, string? mediaType = "movie", CancellationToken ct = default);

    /// <summary>POST a raw <c>makemkvcon --robot info</c> log to the target disc (text/plain).</summary>
    Task<LogUploadResult> UploadLogsAsync(ContributionLogTarget target, string rawLog, CancellationToken ct = default);

    /// <summary>Clear a prior log-upload error on the target disc so the user can retry.</summary>
    Task<LogUploadResult> ClearLogErrorAsync(ContributionLogTarget target, CancellationToken ct = default);
}

/// <summary>Outcome of a log upload (or error-reset) call.</summary>
public sealed record LogUploadResult(bool Success, string? Error);

/// <summary>
/// Outcome of an automated contribution submit. <see cref="ContributionId"/>/<see cref="DiscId"/> are
/// populated as soon as each is created (even on a later-step failure) so the caller can persist them
/// and resume. <see cref="CookieExpired"/> is set when the server rejected the session cookie (302/401)
/// so the UI can prompt for a fresh one rather than showing a generic error.
/// </summary>
/// <summary>Outcome of a contribution-status poll: encoded contribution id → review status
/// (CONSTANT_CASE, e.g. "PENDING"/"IMPORTED"). <see cref="Statuses"/> is null on failure.</summary>
public sealed record ContributionStatusesResult(
    bool Success,
    string? Error,
    IReadOnlyDictionary<string, string>? Statuses,
    bool CookieExpired = false);

public sealed record ContributionSubmitResult(
    bool Success,
    string? Error,
    string? ContributionId = null,
    string? DiscId = null,
    bool CookieExpired = false);

/// <summary>Outcome of a <c>createBoxset</c> call; <see cref="BoxsetId"/> is the encoded id.</summary>
public sealed record BoxsetCreateResult(
    bool Success,
    string? Error,
    string? BoxsetId = null,
    bool CookieExpired = false);

/// <summary>Outcome of an <c>externalData</c> (TMDB proxy) lookup.</summary>
public sealed record ExternalMetadataResult(
    bool Success,
    string? Error,
    string? Title = null,
    int? Year = null,
    string? ImageUrl = null,
    bool CookieExpired = false);
