using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Plex;
using Riparr.Web.Components.Pages.Auth;
using Riparr.Web.Services;

namespace Riparr.Web.Auth;

/// <summary>
/// "Sign in with Plex" without any script: a form post starts plex.tv's PIN sign-in and sends the browser to
/// Plex's own page, which sends it back to <see cref="DonePath"/> once the person has signed in there. Riparr
/// then asks plex.tv whose account it was. The same round trip, started from Settings, links the owner's
/// Plex account (<see cref="Mode.Link"/>).
/// </summary>
public static class PlexSignIn
{
    public const string StartPath = "/login/plex";
    public const string DonePath = "/login/plex/done";

    /// <summary>On the sign-in page after a Plex sign-in that didn't work: <c>?plex=</c> one of these.</summary>
    public const string Denied = "denied", Failed = "failed", Unavailable = "off";

    private const string PinCookie = "Riparr.PlexPin";
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(15);

    public enum Mode { SignIn, Link }

    public static void MapPlexSignIn(this WebApplication app)
    {
        app.MapPost(StartPath, StartAsync).DisableAntiforgery().AllowAnonymous()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.SkipStatusCodePagesAttribute());
        app.MapGet(DonePath, DoneAsync).AllowAnonymous()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.SkipStatusCodePagesAttribute());
    }

    private static async Task<IResult> StartAsync(
        HttpContext context, IAntiforgery antiforgery, AccountService accounts, PlexAccountClient plex,
        IOptionsMonitor<RiparrOptions> options, SettingsWriter settings, IDataProtectionProvider protection)
    {
        if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync();
        var mode = form["mode"] == "link" ? Mode.Link : Mode.SignIn;
        var returnUrl = AuthPage.SafeReturn(form["ReturnUrl"]);

        if (mode == Mode.Link ? !await MayLinkAsync(context, accounts) : !accounts.PlexSignInAvailable)
            return Results.Redirect(Problem(Unavailable, returnUrl));

        var clientId = options.CurrentValue.Plex.ClientId;
        if (clientId is not { Length: > 0 })
        {
            clientId = Guid.NewGuid().ToString("N");
            settings.Set("Plex:ClientId", clientId);
        }
        if (await plex.CreatePinAsync(clientId, context.RequestAborted) is not { } pin)
            return Results.Redirect(mode == Mode.Link ? returnUrl : Problem(Failed, returnUrl));

        context.Response.Cookies.Append(PinCookie,
            Protector(protection).Protect($"{pin.Id}|{mode}|{returnUrl}", PinLifetime),
            new CookieOptions
            {
                HttpOnly = true,
                // Plex sends the browser back with a top-level GET, which Lax cookies go with.
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                MaxAge = PinLifetime,
                Path = DonePath,
            });
        var done = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{DonePath}";
        return Results.Redirect(PlexAccountClient.AuthUrl(clientId, pin.Code, done));
    }

    private static async Task<IResult> DoneAsync(
        HttpContext context, AccountService accounts, PlexAccountClient plex, IOptionsMonitor<RiparrOptions> options,
        SettingsWriter settings, IDataProtectionProvider protection, ILoggerFactory loggers)
    {
        var log = loggers.CreateLogger(typeof(PlexSignIn));
        var cookie = context.Request.Cookies[PinCookie];
        context.Response.Cookies.Delete(PinCookie, new CookieOptions { Path = DonePath });
        string[] parts;
        try
        {
            parts = cookie is null ? [] : Protector(protection).Unprotect(cookie).Split('|', 3);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            parts = [];
        }
        if (parts.Length != 3 || !long.TryParse(parts[0], out var pinId) || !Enum.TryParse<Mode>(parts[1], out var mode))
            return Results.Redirect(Problem(Failed, "/"));
        var returnUrl = AuthPage.SafeReturn(parts[2]);

        // Plex sends the browser back as soon as the person signs in; the token can lag a moment behind.
        var clientId = options.CurrentValue.Plex.ClientId;
        string? token = null;
        for (var attempt = 0; token is null && attempt < 5; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(1), context.RequestAborted);
            token = await plex.CheckPinAsync(clientId, pinId, context.RequestAborted);
        }
        if (token is null || await plex.GetUserAsync(clientId, token, context.RequestAborted) is not { } user)
            return Results.Redirect(mode == Mode.Link ? returnUrl : Problem(Failed, returnUrl));

        if (mode == Mode.Link)
        {
            if (!await MayLinkAsync(context, accounts)) return Results.Redirect(Problem(Unavailable, returnUrl));
            settings.SetMany([
                new("Auth:Plex:OwnerId", user.Id),
                new("Auth:Plex:OwnerName", user.Username),
                new("Auth:Plex:Enabled", "true"),
            ]);
            log.LogInformation("Sign in with Plex: linked the owner's Plex account {Username}", user.Username);
            return Results.Redirect(returnUrl);
        }

        if (!accounts.PlexAllows(user) || accounts.Account is not { } account)
        {
            log.LogWarning("Sign in with Plex: {Username} isn't allowed in", user.Username);
            return Results.Redirect(Problem(Denied, returnUrl));
        }
        await context.SignInAsync(RiparrAuth.CookieScheme, AccountService.Principal(account, user),
            new AuthenticationProperties { IsPersistent = true });
        return Results.Redirect(returnUrl);
    }

    // Linking the owner's Plex account is for whoever may change settings: the password account (not a Plex
    // sign-in), or anyone while sign-in isn't in force.
    private static async Task<bool> MayLinkAsync(HttpContext context, AccountService accounts)
    {
        if (!accounts.HasAccount) return false;
        if (!accounts.SignInRequired) return true;
        var user = context.User;
        if (accounts.IsCurrent(user) && user.FindFirst(AccountService.PlexIdClaim) is null) return true;
        var local = await context.AuthenticateAsync(RiparrAuth.LocalScheme);
        return local.Principal is { } p && accounts.IsLocal(p);
    }

    private static string Problem(string problem, string returnUrl) =>
        $"{RiparrAuth.LoginPath}?plex={problem}" + (returnUrl == "/" ? "" : $"&ReturnUrl={Uri.EscapeDataString(returnUrl)}");

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider protection) =>
        protection.CreateProtector("Riparr.PlexSignIn").ToTimeLimitedDataProtector();
}
