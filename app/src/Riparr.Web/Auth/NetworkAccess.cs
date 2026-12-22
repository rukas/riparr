using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;

namespace Riparr.Web.Auth;

/// <summary>
/// Where a request came from: the client's real address behind a trusted reverse proxy
/// (<see cref="AuthOptions.TrustedProxies"/>), and whether that address is on the home network
/// (<see cref="AuthOptions.SkipForLocalAddresses"/>).
/// </summary>
public static class NetworkAccess
{
    private static readonly string[] ForwardingHeaders = ["X-Forwarded-For", "Forwarded", "X-Real-IP"];

    // Set (to the proxy's address) when a trusted proxy's X-Forwarded-For gave the client's address.
    private const string ForwardedItem = "riparr:forwarded-by";

    /// <summary>
    /// Read <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> from the proxies in
    /// <see cref="AuthOptions.TrustedProxies"/> (and nobody else). Changing the list takes effect without a
    /// restart.
    /// </summary>
    public static IApplicationBuilder UseRiparrForwardedHeaders(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptionsMonitor<RiparrOptions>>();
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(NetworkAccess));
        (string Value, ForwardedHeadersMiddleware? Middleware) current = ("", null);
        return app.Use((context, next) =>
        {
            var configured = options.CurrentValue.Auth.TrustedProxies ?? "";
            if (configured != current.Value)
            {
                var forwarded = ForwardedOptions(configured, logger);
                current = (configured, forwarded is null
                    ? null
                    : new ForwardedHeadersMiddleware(_ => Task.CompletedTask, context.RequestServices.GetRequiredService<ILoggerFactory>(),
                        Options.Create(forwarded)));
            }
            if (current.Middleware is { } middleware)
            {
                var direct = context.Connection.RemoteIpAddress;
                middleware.ApplyForwarders(context);
                if (!Equals(direct, context.Connection.RemoteIpAddress)) context.Items[ForwardedItem] = direct;
            }
            return next(context);
        });
    }

    /// <summary>The address a page's request came from, as Riparr saw it, and whether that's the home network.</summary>
    public const string AddressClaim = "riparr:address", AddressIsLocalClaim = "riparr:address-local";

    /// <summary>
    /// Notes on the user where the request came from (<see cref="AddressClaim"/>), for Settings to show: a page's
    /// live connection keeps its user but not its request. An identity of its own that signs nobody in. After
    /// authorization, which replaces the user.
    /// </summary>
    public static IApplicationBuilder UseRiparrClientAddress(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (context.Connection.RemoteIpAddress is { } address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            context.User.AddIdentity(new ClaimsIdentity([
                new Claim(AddressClaim, address.ToString()),
                new Claim(AddressIsLocalClaim, IsLocalRequest(context) ? "true" : "false"),
            ]));
        }
        return next(context);
    });

    /// <summary>The forwarded-headers settings for a proxy list, or null when it names none.</summary>
    public static ForwardedHeadersOptions? ForwardedOptions(string configured, ILogger? logger = null)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            // A chain of trusted proxies (say Cloudflare, then nginx) is walked back to the first untrusted address.
            ForwardLimit = null,
        };
        // The defaults trust loopback: only what's listed is trusted here.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var entry in configured.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Contains('/') && System.Net.IPNetwork.TryParse(entry, out var network)) options.KnownIPNetworks.Add(network);
            else if (IPAddress.TryParse(entry, out var address)) options.KnownProxies.Add(address);
            else logger?.LogWarning("Trusted proxies: {Entry} isn't an address or network (like 172.18.0.0/16); ignored", entry);
        }
        return options.KnownProxies.Count + options.KnownIPNetworks.Count == 0 ? null : options;
    }

    /// <summary>Loopback, private (10/8, 172.16/12, 192.168/16), link-local, and IPv6 unique-local addresses.</summary>
    public static bool IsLocal(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
        return address.AddressFamily == AddressFamily.InterNetworkV6
            && (address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal);
    }

    /// <summary>
    /// The request came from the home network: straight, or through a trusted proxy that said so. One that
    /// carries forwarding headers Riparr didn't act on came through a proxy it doesn't trust, so its real
    /// origin is unknown: not local.
    /// </summary>
    public static bool IsLocalRequest(HttpContext context)
    {
        if (!IsLocal(context.Connection.RemoteIpAddress)) return false;
        var headers = context.Request.Headers;
        if (context.Items.ContainsKey(ForwardedItem))
            // A trusted proxy's chain may still hold entries it didn't vouch for (a spoofed first hop).
            return !headers.ContainsKey("X-Forwarded-For") && !headers.ContainsKey("Forwarded");
        return !ForwardingHeaders.Any(headers.ContainsKey);
    }
}

/// <summary>
/// <see cref="AuthOptions.SkipForLocalAddresses"/>: a request from the home network is let in as "local", without a
/// cookie. Read by the pages' policy and the signed-link policy only, so it never opens the keyed APIs. It leaves the
/// challenge to the sign-in cookie.
/// </summary>
public sealed class LocalAddressAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<RiparrOptions> riparr)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    public const string Name = "local-network";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(riparr.CurrentValue.Auth.SkipForLocalAddresses && NetworkAccess.IsLocalRequest(Context)
            ? RiparrAuth.Success(Scheme.Name, Name)
            : AuthenticateResult.NoResult());

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) => Task.CompletedTask;
}
