using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Web.Services;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Receives the TheDiscDB session cookie pushed by the browser extension (which can read the HttpOnly
/// <c>.AspNetCore.Identity.Application</c> cookie that page JS can't) and persists it via
/// <see cref="SettingsService"/> — the same live-reload path the /settings page uses, so the new cookie
/// takes effect without a restart. Guarded by a shared-secret token so a random site the user visits
/// can't POST to their (non-public) Riparr and overwrite the cookie.
/// </summary>
public static class ContributionEndpoints
{
    /// <summary>Body of the cookie-push request.</summary>
    public sealed record CookiePayload(string Cookie);

    public static void MapContributionEndpoints(this WebApplication app)
    {
        // Keep API failures as plain status codes (not the Blazor Not Found / error HTML), matching
        // MediaEndpoints. DisableAntiforgery: this is a token-guarded API, not a browser form post.
        var group = app.MapGroup("/api/contribution")
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .DisableAntiforgery();

        group.MapPost("/cookie",
            (CookiePayload payload, HttpRequest request, IOptionsMonitor<RiparrOptions> options,
                SettingsService settings, CancellationToken ct) =>
                PushCookieAsync(payload, request, options, settings, ct));
    }

    private static async Task<IResult> PushCookieAsync(
        CookiePayload payload,
        HttpRequest request,
        IOptionsMonitor<RiparrOptions> options,
        SettingsService settings,
        CancellationToken ct)
    {
        var configuredToken = options.CurrentValue.Contribution.CookieSyncToken;

        // Empty configured token disables the endpoint entirely (opt-in), and a mismatch is rejected
        // the same way — never reveal which case it was.
        var presentedToken = request.Headers["X-Riparr-Token"].ToString();
        if (string.IsNullOrEmpty(configuredToken) || !TokensMatch(configuredToken, presentedToken))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (string.IsNullOrWhiteSpace(payload.Cookie))
            return Results.BadRequest("Cookie value is empty.");

        var edited = settings.CurrentCopy();
        edited.Contribution.AuthCookie = payload.Cookie.Trim();
        edited.Contribution.CookieLastSyncedAt = DateTimeOffset.UtcNow;
        await settings.SaveAsync(edited, ct);

        return Results.Ok();
    }

    // Constant-time compare so the endpoint doesn't leak the token length/prefix via timing.
    private static bool TokensMatch(string configured, string presented) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(presented));
}
