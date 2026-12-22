using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Auth;
using Riparr.Web.Auth;
using Riparr.Web.Services;
using WebApp = Riparr.Web.Auth.RiparrAccessRequirement;

namespace Riparr.Tests;

// Phase 4: the home network without sign-in, reverse proxies, and Sign in with Plex.
public sealed partial class AuthTests
{
    // ---- the home network, and reverse proxies ----

    private const string RemoteHeader = "X-Test-Remote-Ip";

    private sealed class TestRemoteAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(RemoteHeader, out var ip))
                    context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private static HttpRequestMessage Page(string remote, params (string Name, string Value)[] headers) =>
        Get("/", [("Accept", "text/html"), (RemoteHeader, remote), .. headers]);

    private static Dictionary<string, string> SkipLocal => new() { ["Auth:SkipForLocalAddresses"] = "true" };

    [Fact]
    public async Task TheHomeNetworkCanSkipSignIn()
    {
        using var client = Client(App(authMethod: "Forms", stored: SkipLocal));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Page("192.168.1.20"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Page("::1"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Get(MissingMedia, (RemoteHeader, "10.0.0.5")))).StatusCode);
        // Anywhere else still signs in (100.64/10 is a VPN's or carrier's range, not the home network).
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("8.8.8.8"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("100.64.0.9"))).StatusCode);
    }

    [Fact]
    public async Task WithoutTheSettingTheHomeNetworkSignsInToo()
    {
        using var client = Client(App(authMethod: "Forms"));
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("192.168.1.20"))).StatusCode);
    }

    [Fact]
    public async Task TheHomeNetworkNeverOpensTheKeyedApis()
    {
        using var client = Client(App(authMethod: "Forms", apiKey: ApiKey, stored: SkipLocal));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Get("/api/v1/status", (RemoteHeader, "192.168.1.20")))).StatusCode);
    }

    [Fact]
    public async Task AnUntrustedProxyIsNeverTheHomeNetwork()
    {
        using var client = Client(App(authMethod: "Forms", stored: SkipLocal));
        // A proxy on the LAN passing on someone from anywhere.
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("192.168.1.2", ("X-Forwarded-For", "8.8.8.8")))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("192.168.1.2", ("X-Real-IP", "8.8.8.8")))).StatusCode);
    }

    [Fact]
    public async Task ATrustedProxyGivesTheVisitorsRealAddress()
    {
        var stored = SkipLocal;
        stored["Auth:TrustedProxies"] = "172.18.0.0/16, not-an-address";
        using var client = Client(App(authMethod: "Forms", stored: stored));
        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Page("172.18.0.4", ("X-Forwarded-For", "192.168.1.30"), ("X-Real-IP", "192.168.1.30")))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("172.18.0.4", ("X-Forwarded-For", "8.8.8.8")))).StatusCode);
        // A spoofed first hop the trusted proxy passed on: the chain stops at the untrusted address.
        Assert.Equal(HttpStatusCode.Redirect,
            (await client.SendAsync(Page("172.18.0.4", ("X-Forwarded-For", "192.168.1.30, 8.8.8.8")))).StatusCode);
        // Not the trusted proxy.
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Page("172.19.0.4", ("X-Forwarded-For", "192.168.1.30")))).StatusCode);
    }

    [Fact]
    public async Task ATrustedProxySaysWhetherTheVisitorUsedHttps()
    {
        using var client = Client(App(authMethod: "Forms", stored: new() { ["Auth:TrustedProxies"] = "10.1.1.1" }));
        // The sign-in redirect is built from the request: https once the proxy says so.
        var response = await client.SendAsync(Page("10.1.1.1", ("X-Forwarded-For", "8.8.8.8"), ("X-Forwarded-Proto", "https")));
        Assert.Equal("https", response.Headers.Location!.Scheme);
        var direct = await client.SendAsync(Page("10.1.1.2", ("X-Forwarded-For", "8.8.8.8"), ("X-Forwarded-Proto", "https")));
        Assert.Equal("http", direct.Headers.Location!.Scheme);
    }

    [Fact]
    public async Task TheLockoutCountsTheVisitorNotTheProxy()
    {
        var app = App(authMethod: "Forms", stored: new() { ["Auth:TrustedProxies"] = "10.1.1.1" });
        using var client = Client(app);
        var throttle = app.Services.GetRequiredService<LoginThrottle>();
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, RiparrAuth.LoginPath);
            request.Headers.Add(RemoteHeader, "10.1.1.1");
            request.Headers.Add("X-Forwarded-For", "8.8.8.8");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = await AntiforgeryTokenAsync(client, RiparrAuth.LoginPath),
                ["_handler"] = "login", ["Input.Username"] = Owner, ["Input.Password"] = "wrong",
            });
            await client.SendAsync(request);
        }
        Assert.NotNull(throttle.RetryAfter("8.8.8.8"));
        Assert.Null(throttle.RetryAfter("10.1.1.1"));
    }

    // A form's token is tied to who the page saw: from the home network, the pages, the sign-in page and the
    // endpoints their forms post to all have to see the same user.
    private static async Task<string> TokenFromAsync(HttpClient client, string page, string remote)
    {
        var html = await (await client.SendAsync(Get(page, ("Accept", "text/html"), (RemoteHeader, remote)))).Content.ReadAsStringAsync();
        var match = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, $"No antiforgery token on {page}");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static HttpRequestMessage PostFrom(string remote, string path, Dictionary<string, string> fields)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add(RemoteHeader, remote);
        return request;
    }

    [Fact]
    public async Task SigningOutWorksFromTheHomeNetwork()
    {
        using var client = Client(App(authMethod: "Forms", stored: SkipLocal));
        await SignInAsync(client, Password);
        // The top bar's Sign out, on a page seen from the home network.
        var token = await TokenFromAsync(client, "/", "192.168.1.20");
        var response = await client.SendAsync(PostFrom("192.168.1.20", RiparrAuth.LogoutPath, new() { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(RiparrAuth.LoginPath, Target(response).PathAndQuery);
    }

    [Fact]
    public async Task PlexFormsWorkFromTheHomeNetwork()
    {
        var stored = PlexOwner();
        stored["Auth:SkipForLocalAddresses"] = "true";
        using var client = Client(App(authMethod: "Forms", stored: stored, plex: new FakePlexTv("7", "owner-on-plex")));
        var token = await TokenFromAsync(client, RiparrAuth.LoginPath, "192.168.1.20");
        var start = await client.SendAsync(PostFrom("192.168.1.20", PlexSignIn.StartPath, new() { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.StartsWith("https://app.plex.tv/", start.Headers.Location!.ToString());

        // Linking (Settings' button), let in from the home network without signing in: the same user, so the same
        // token.
        var link = await client.SendAsync(PostFrom("192.168.1.20", PlexSignIn.StartPath,
            new() { ["__RequestVerificationToken"] = token, ["mode"] = "link" }));
        Assert.StartsWith("https://app.plex.tv/", link.Headers.Location!.ToString());
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.20.30.40", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("100.64.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("2001:4860::8888", false)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void LocalAddresses(string address, bool local) => Assert.Equal(local, NetworkAccess.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public void AProxyListOfNothingTrustsNothing()
    {
        Assert.Null(NetworkAccess.ForwardedOptions(""));
        Assert.Null(NetworkAccess.ForwardedOptions("nonsense, 300.1.1.1"));
        var options = NetworkAccess.ForwardedOptions("10.0.0.1; 172.18.0.0/16")!;
        Assert.Single(options.KnownProxies);
        Assert.Single(options.KnownIPNetworks);
    }

    // ---- sign in with Plex ----

    /// <summary>plex.tv for the tests: a PIN that's approved at once, and the account it belongs to.</summary>
    private sealed class FakePlexTv(string id, string username, string? email = null, bool confirmed = true) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var emailJson = email is null ? "null" : $"\"{email}\"";
            string? json = path switch
            {
                "/api/v2/pins" => "{\"id\":42,\"code\":\"pin-code\"}",
                "/api/v2/pins/42" => "{\"id\":42,\"authToken\":\"plex-token\"}",
                "/api/v2/user" when request.Headers.TryGetValues("X-Plex-Token", out var t) && t.Single() == "plex-token" =>
                    $"{{\"id\":{id},\"username\":\"{username}\",\"email\":{emailJson},\"confirmed\":{(confirmed ? "true" : "false")}}}",
                _ => null,
            };
            return Task.FromResult(json is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private static Dictionary<string, string> PlexOwner(string allowed = "") => new()
    {
        ["Auth:Plex:Enabled"] = "true",
        ["Auth:Plex:OwnerId"] = "7",
        ["Auth:Plex:OwnerName"] = "owner-on-plex",
        ["Auth:Plex:AllowedUsers"] = allowed,
    };

    private static RiparrOptions Current(WebApplicationFactory<WebApp> app) =>
        app.Services.GetRequiredService<IOptionsMonitor<RiparrOptions>>().CurrentValue;

    private static async Task<HttpResponseMessage> StartPlexAsync(HttpClient client, string? mode = null, string page = RiparrAuth.LoginPath)
    {
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await AntiforgeryTokenAsync(client, page),
            ["ReturnUrl"] = "/",
        };
        if (mode is not null) fields["mode"] = mode;
        return await client.PostAsync(PlexSignIn.StartPath, new FormUrlEncodedContent(fields));
    }

    /// <summary>The round trip: the button, Plex's own page (skipped: the fake approves at once), and back.</summary>
    private static async Task<HttpResponseMessage> PlexRoundTripAsync(HttpClient client, string? mode = null, string page = RiparrAuth.LoginPath)
    {
        var start = await StartPlexAsync(client, mode, page);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var plexPage = start.Headers.Location!.ToString();
        Assert.StartsWith("https://app.plex.tv/auth#?", plexPage);
        Assert.Contains("forwardUrl=" + Uri.EscapeDataString("http://localhost" + PlexSignIn.DonePath), plexPage);
        return await client.GetAsync(PlexSignIn.DonePath);
    }

    [Fact]
    public async Task ThePlexOwnerSignsIn()
    {
        using var client = Client(App(authMethod: "Forms", stored: PlexOwner(), plex: new FakePlexTv("7", "owner-on-plex")));
        Assert.Contains("Sign in with Plex", await (await client.GetAsync(RiparrAuth.LoginPath)).Content.ReadAsStringAsync());

        var done = await PlexRoundTripAsync(client);
        Assert.Equal("/", Target(done).PathAndQuery);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task APlexAccountNotLetInIsTurnedAway()
    {
        using var client = Client(App(authMethod: "Forms", stored: PlexOwner(), plex: new FakePlexTv("8", "stranger")));
        var done = await PlexRoundTripAsync(client);
        Assert.Equal(RiparrAuth.LoginPath + "?plex=" + PlexSignIn.Denied, Target(done).PathAndQuery);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
        Assert.Contains("isn&#x27;t allowed in", await (await client.GetAsync(Target(done).PathAndQuery)).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("Friend")]
    [InlineData("someone, friend@example.com")]
    public async Task APlexAccountOnTheListSignsInUntilTakenOff(string allowed)
    {
        var app = App(authMethod: "Forms", stored: PlexOwner(allowed), plex: new FakePlexTv("9", "friend", "friend@example.com"));
        using var client = Client(app);
        await PlexRoundTripAsync(client);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MissingMedia)).StatusCode);

        using (var scope = app.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<SettingsWriter>().Set("Auth:Plex:AllowedUsers", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task WithoutALinkedOwnerThereIsNoPlexButton()
    {
        using var client = Client(App(authMethod: "Forms", plex: new FakePlexTv("7", "owner-on-plex")));
        Assert.DoesNotContain("Sign in with Plex", await (await client.GetAsync(RiparrAuth.LoginPath)).Content.ReadAsStringAsync());
        var start = await StartPlexAsync(client);
        Assert.Equal(RiparrAuth.LoginPath + "?plex=" + PlexSignIn.Unavailable, Target(start).PathAndQuery);
    }

    [Fact]
    public async Task TheOwnerLinksTheirPlexAccount()
    {
        var app = App(authMethod: "Forms", plex: new FakePlexTv("7", "owner-on-plex"));
        using var client = Client(app);
        await SignInAsync(client, Password);
        var done = await PlexRoundTripAsync(client, mode: "link", page: RiparrAuth.AccountPath);
        Assert.Equal("/", Target(done).PathAndQuery);

        var plex = Current(app).Auth.Plex;
        Assert.True(plex.Enabled);
        Assert.Equal("7", plex.OwnerId);
        Assert.Equal("owner-on-plex", plex.OwnerName);
    }

    [Fact]
    public async Task NobodySignedOutCanLinkAPlexAccount()
    {
        var app = App(authMethod: "Forms", plex: new FakePlexTv("666", "intruder"));
        using var client = Client(app);
        var start = await StartPlexAsync(client, mode: "link");
        Assert.Equal(RiparrAuth.LoginPath + "?plex=" + PlexSignIn.Unavailable, Target(start).PathAndQuery);
        Assert.Equal("", Current(app).Auth.Plex.OwnerId);
    }

    [Fact]
    public async Task APlexSignInEndsWithAPasswordChange()
    {
        var app = App(authMethod: "Forms", stored: PlexOwner(), plex: new FakePlexTv("7", "owner-on-plex"));
        using var client = Client(app);
        await PlexRoundTripAsync(client);
        app.Services.GetRequiredService<SqliteAccountStore>().SetPasswordHash(AccountService.Hash("battery staple"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task TheReturnFromPlexWithoutAStartedSignInGoesBackToSignIn()
    {
        using var client = Client(App(authMethod: "Forms", stored: PlexOwner(), plex: new FakePlexTv("7", "owner-on-plex")));
        var done = await client.GetAsync(PlexSignIn.DonePath);
        Assert.Equal(RiparrAuth.LoginPath + "?plex=" + PlexSignIn.Failed, Target(done).PathAndQuery);
    }
}
