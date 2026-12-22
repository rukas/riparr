using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Status;
using Riparr.Infrastructure.Auth;

namespace Riparr.Web.Auth;

/// <summary>
/// Who may call what. Every endpoint is covered by the fallback policy (the web UI's sign-in) unless it names
/// a policy of its own or is marked anonymous, so an endpoint added later is never open by accident:
/// <list type="bullet">
/// <item>The pages and the endpoints they use: <see cref="RiparrAccessRequirement"/>, open until sign-in is in
/// force (<see cref="AccountService.SignInRequired"/>), then the sign-in cookie (a password or Plex sign-in), or
/// the home network when <c>Auth:SkipForLocalAddresses</c> is on (<see cref="LocalAddressAuthenticationHandler"/>).</item>
/// <item><c>/api/v1</c> (Home Assistant): <see cref="StatusApiPolicy"/>, the <c>X-Api-Key</c>.</item>
/// <item><c>/api/contribution</c> (the browser extension): <see cref="ExtensionPolicy"/>, the <c>X-Riparr-Token</c>.</item>
/// <item><c>/agent</c>: <see cref="AgentPolicy"/>, the agent's pairing token (registered by the agent hub).</item>
/// <item>A rip's stream and a cover photo: <see cref="SignedLinkPolicy"/>, the pages' rule or a signed link
/// (<see cref="LinkSigner"/>), for VLC and Home Assistant, which can't sign in.</item>
/// </list>
/// The three keyed clients answer exactly as they did before these were schemes: 404/401 for the status API,
/// 403 for the extension, 401 for agents.
/// </summary>
public static class RiparrAuth
{
    public const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string ApiKeyScheme = "RiparrApiKey";
    public const string ExtensionScheme = "RiparrExtensionToken";
    public const string AgentScheme = "RiparrAgentToken";
    public const string SignedLinkScheme = "RiparrSignedLink";
    public const string LocalScheme = "RiparrLocalNetwork";

    public const string StatusApiPolicy = "RiparrStatusApi";
    public const string ExtensionPolicy = "RiparrExtension";
    public const string AgentPolicy = "RiparrAgent";
    public const string SignedLinkPolicy = "RiparrSignedLink";

    public const string ExtensionTokenHeader = "X-Riparr-Token";

    public const string LoginPath = "/login";
    public const string LogoutPath = "/logout";
    public const string SetupPath = "/setup";
    public const string AccountPath = "/account";

    public static IServiceCollection AddRiparrAuth(this IServiceCollection services)
    {
        services.AddSingleton<SqliteAccountStore>();
        services.AddSingleton<AccountService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LoginThrottle>();
        services.AddSingleton<SignInSessions>();
        services.AddSingleton<LinkSigner>();
        // The signed-in user in components (the top bar's Sign out, the page guard).
        services.AddCascadingAuthenticationState();

        services.AddAuthentication(CookieScheme)
            .AddCookie(CookieScheme, o =>
            {
                o.LoginPath = LoginPath;
                o.Cookie.Name = "Riparr.Auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = SignInSessions.Lifetime;
                o.SlidingExpiration = true;
                // A changed password (a new security stamp), a removed account or signing out ends the session.
                o.Events.OnValidatePrincipal = context =>
                {
                    var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
                    if (context.Principal is not { } user || !accounts.IsCurrent(user))
                    {
                        context.RejectPrincipal();
                        return context.HttpContext.SignOutAsync(CookieScheme);
                    }
                    // For the page's live connection, which outlasts the request (SignInGuard). A renewed cookie is
                    // made from the claims as they were before this.
                    if (context.Properties.ExpiresUtc is { } expires)
                        user.Identities.First().AddClaim(new Claim(AccountService.ExpiresClaim, expires.ToUnixTimeSeconds().ToString()));
                    return Task.CompletedTask;
                };
                // Fetches, media and the Blazor connection get a plain 401, not a redirect to an HTML page.
                o.Events.OnRedirectToLogin = context =>
                {
                    if (WantsPage(context.Request)) context.Response.Redirect(context.RedirectUri);
                    else PlainStatus(context.HttpContext, StatusCodes.Status401Unauthorized);
                    return Task.CompletedTask;
                };
                o.Events.OnRedirectToAccessDenied = context =>
                {
                    PlainStatus(context.HttpContext, StatusCodes.Status403Forbidden);
                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyScheme, null)
            .AddScheme<AuthenticationSchemeOptions, ExtensionTokenAuthenticationHandler>(ExtensionScheme, null)
            .AddScheme<AuthenticationSchemeOptions, SignedLinkAuthenticationHandler>(SignedLinkScheme, null)
            .AddScheme<AuthenticationSchemeOptions, LocalAddressAuthenticationHandler>(LocalScheme, null);

        services.AddSingleton<IAuthorizationHandler, RiparrAccessHandler>();
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(CookieScheme, LocalScheme)
                .AddRequirements(new RiparrAccessRequirement())
                .Build())
            .AddPolicy(StatusApiPolicy, p => p.AddAuthenticationSchemes(ApiKeyScheme).RequireAuthenticatedUser())
            .AddPolicy(ExtensionPolicy, p => p.AddAuthenticationSchemes(ExtensionScheme).RequireAuthenticatedUser())
            .AddPolicy(SignedLinkPolicy, p => p.AddAuthenticationSchemes(CookieScheme, SignedLinkScheme, LocalScheme)
                .AddRequirements(new RiparrAccessRequirement()));
        return services;
    }

    /// <summary>
    /// With <see cref="AuthOptions.SkipForLocalAddresses"/> on, every request from the home network carries the
    /// home network's identity (<see cref="LocalScheme"/>), first, as the pages' policy puts it. Every request,
    /// open endpoints included: a form's antiforgery token is tied to the user, so the sign-in page and the
    /// endpoints its forms post to must see the same one as the pages do.
    /// </summary>
    public static IApplicationBuilder UseRiparrLocalNetwork(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var local = await context.AuthenticateAsync(LocalScheme);
        if (local.Principal is { } principal)
            context.User = new ClaimsPrincipal(principal.Identities.Concat(context.User.Identities.Where(i => i.IsAuthenticated)));
        await next();
    });

    /// <summary>
    /// Sends the app's pages to the setup page while <see cref="AccountService.SetupNeeded"/>. Only pages: the
    /// API, media and static files answer as usual.
    /// </summary>
    public static IApplicationBuilder UseRiparrSetupRedirect(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (HttpMethods.IsGet(context.Request.Method)
            && context.GetEndpoint()?.Metadata.GetMetadata<ComponentTypeMetadata>() is { } page
            && page.Type.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length == 0
            && context.RequestServices.GetRequiredService<AccountService>().SetupNeeded)
        {
            context.Response.Redirect(SetupPath);
            return;
        }
        await next();
    });

    /// <summary>Sign out (a form post from the top bar or Settings), then go to the sign-in page.</summary>
    public static void MapRiparrAuthEndpoints(this WebApplication app)
    {
        app.MapPost(LogoutPath, async (HttpContext context, IAntiforgery antiforgery, AccountService accounts) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            accounts.EndSession(context.User);
            await context.SignOutAsync(CookieScheme);
            return Results.Redirect(LoginPath);
        }).DisableAntiforgery().AllowAnonymous();
        app.MapPlexSignIn();
    }

    // A browser asking for a page (a GET that accepts HTML, outside the API and media paths).
    private static bool WantsPage(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        && !request.Path.StartsWithSegments("/api")
        && !request.Path.StartsWithSegments("/_blazor")
        && request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

    /// <summary>Answer with a bare status code: not the app's Not Found / error page.</summary>
    internal static void PlainStatus(HttpContext context, int status)
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } pages) pages.Enabled = false;
        context.Response.StatusCode = status;
    }

    internal static bool SecretsMatch(string configured, string presented) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(presented));

    internal static AuthenticateResult Success(string scheme, string name, params Claim[] extra)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name), .. extra], scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), scheme));
    }
}

/// <summary>The web UI's access rule: anyone while sign-in is off, otherwise a signed-in user (or, on the
/// endpoints whose policy takes them, a signed link).</summary>
public sealed class RiparrAccessRequirement : IAuthorizationRequirement;

public sealed class RiparrAccessHandler(AccountService accounts) : AuthorizationHandler<RiparrAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, RiparrAccessRequirement requirement)
    {
        if (accounts.Allows(context.User)
            || context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType == RiparrAuth.SignedLinkScheme))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

/// <summary>
/// A signed link (<see cref="LinkSigner"/>): <c>sig</c> and <c>exp</c> in the query, checked against the
/// request's path. Only the endpoints under <see cref="RiparrAuth.SignedLinkPolicy"/> read it. It leaves the
/// challenge to the sign-in cookie: a plain 401, or the sign-in page for a browser opening a cover.
/// </summary>
public sealed class SignedLinkAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    LinkSigner links)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var signature = Request.Query[LinkSigner.SignatureParameter].ToString();
        if (signature.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        return Task.FromResult(links.Verify(Request.Path.Value ?? "", signature, Request.Query[LinkSigner.ExpiresParameter].ToString())
            ? RiparrAuth.Success(Scheme.Name, "signed-link")
            : AuthenticateResult.NoResult());
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) => Task.CompletedTask;
}

/// <summary>The status API's <c>X-Api-Key</c>. No key configured: the API is off and answers 404.</summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<RiparrOptions> riparr)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    private ApiAccess Access =>
        ApiKeyCheck.Check(riparr.CurrentValue.Api.Key, Request.Headers[ApiKeyCheck.HeaderName].ToString());

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Access == ApiAccess.Allowed
            ? RiparrAuth.Success(Scheme.Name, "status-api")
            : AuthenticateResult.NoResult());

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        RiparrAuth.PlainStatus(Context, Access == ApiAccess.Disabled ? StatusCodes.Status404NotFound : StatusCodes.Status401Unauthorized);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The browser extension's <c>X-Riparr-Token</c> (Settings → TheDiscDB). No token configured turns its endpoints
/// off; a missing, wrong or unset token all answer 403, so the answer never says which.
/// </summary>
public sealed class ExtensionTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<RiparrOptions> riparr)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var configured = riparr.CurrentValue.Contribution.CookieSyncToken;
        var presented = Request.Headers[RiparrAuth.ExtensionTokenHeader].ToString();
        return Task.FromResult(!string.IsNullOrEmpty(configured) && RiparrAuth.SecretsMatch(configured, presented)
            ? RiparrAuth.Success(Scheme.Name, "browser-extension")
            : AuthenticateResult.NoResult());
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        RiparrAuth.PlainStatus(Context, StatusCodes.Status403Forbidden);
        return Task.CompletedTask;
    }
}
