using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Releases;
using Riparr.Web.Services;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Receives the TheDiscDB session cookie pushed by the browser extension (which can read the HttpOnly
/// <c>.AspNetCore.Identity.Application</c> cookie that page JS can't) and persists it via
/// <see cref="SettingsWriter"/> - the same live-reload path the /settings page uses, so the new cookie
/// takes effect without a restart. Guarded by a shared-secret token so a random site the user visits
/// can't POST to their (non-public) Riparr and overwrite the cookie.
/// <para>The same extension, on an Amazon product page, sends a listing's ASIN, release date and chosen front
/// and back images to a release (<c>/amazon/releases</c>), behind the same token.</para>
/// </summary>
public static partial class ContributionEndpoints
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
                SettingsWriter settings) =>
                PushCookie(payload, request, options, settings));

        group.MapGet("/amazon/releases", ListReleasesAsync);
        group.MapGet("/amazon/releases/{id:guid}", GetReleaseAsync);
        group.MapPost("/amazon/releases/{id:guid}", ApplyListingAsync);
    }

    private static IResult PushCookie(
        CookiePayload payload,
        HttpRequest request,
        IOptionsMonitor<RiparrOptions> options,
        SettingsWriter settings)
    {
        if (!Authorized(request, options)) return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (string.IsNullOrWhiteSpace(payload.Cookie))
            return Results.BadRequest("Cookie value is empty.");

        settings.SetMany(new Dictionary<string, string?>
        {
            ["Contribution:AuthCookie"] = payload.Cookie.Trim(),
            ["Contribution:CookieLastSyncedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        });

        return Results.Ok();
    }

    // Empty configured token disables the endpoints entirely (opt-in), and a mismatch is rejected
    // the same way - never reveal which case it was.
    private static bool Authorized(HttpRequest request, IOptionsMonitor<RiparrOptions> options)
    {
        var configuredToken = options.CurrentValue.Contribution.CookieSyncToken;
        var presentedToken = request.Headers["X-Riparr-Token"].ToString();
        return !string.IsNullOrEmpty(configuredToken) && TokensMatch(configuredToken, presentedToken);
    }

    // Constant-time compare so the endpoint doesn't leak the token length/prefix via timing.
    private static bool TokensMatch(string configured, string presented) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(presented));
}
