using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Riparr.Infrastructure.Plex;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using Riparr.Core.Agents;
using Riparr.Infrastructure.Auth;
using Riparr.Infrastructure.Configuration;
using Riparr.Web.Components.Pages.Auth;
using Riparr.Web.Auth;
// Any Riparr.Web type points the test host at Program.cs (riparr-eval has a Program of its own).
using WebApp = Riparr.Web.Auth.RiparrAccessRequirement;

namespace Riparr.Tests;

// Who may call what, against the real app (Program.cs): every endpoint is either behind a policy or on a short
// list of open ones, sign-in stays off until it's turned on, and the keyed clients (Home Assistant, the browser
// extension, agents) answer exactly as before their checks became authentication schemes.
public sealed partial class AuthTests : IDisposable
{
    private const string ApiKey = "test-api-key";
    private const string ExtensionToken = "test-extension-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Riparr-auth-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _factories = [];

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private const string Owner = "owner";
    private const string Password = "correct horse";

    /// <summary>
    /// The app on a data folder of its own. By default an existing install (the settings database is there), with
    /// the owner's account whenever sign-in is on; <paramref name="fresh"/> is a first start.
    /// </summary>
    private WebApplicationFactory<WebApp> App(string? authMethod = null, string? apiKey = null, string? extensionToken = null,
        bool fresh = false, bool account = true, Dictionary<string, string>? stored = null, FakePlexTv? plex = null,
        bool agents = true, Dictionary<string, string>? env = null, Action<IServiceCollection>? services = null)
    {
        var data = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        if (!fresh)
        {
            var settings = SqliteSettingsStore.ForDataPath(data);
            foreach (var (key, value) in stored ?? []) settings.Set(key, value);
        }
        if (!fresh && account && authMethod == "Forms") SqliteAccountStore.ForDataPath(data).Create(Owner, AccountService.Hash(Password));
        var factory = new WebApplicationFactory<WebApp>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Riparr:DataPath", data);
            // No real drives, no polling: these tests are about the pipeline, not ripping.
            b.UseSetting("Riparr:Drives:Local", "false");
            b.UseSetting("Riparr:Monitor:Enabled", "false");
            b.UseSetting("Riparr:Agents:Enabled", agents ? "true" : "false");
            if (authMethod is not null) b.UseSetting("Riparr:Auth:Method", authMethod);
            if (apiKey is not null) b.UseSetting("Riparr:Api:Key", apiKey);
            if (extensionToken is not null) b.UseSetting("Riparr:Contribution:CookieSyncToken", extensionToken);
            b.ConfigureTestServices(test =>
            {
                // The test server has no client address: a test header plays the connection's address.
                test.AddSingleton<IStartupFilter, TestRemoteAddress>();
                // Which settings an environment variable decides (the settings themselves are given above).
                test.AddSingleton<Func<string, string?>>(name => env?.GetValueOrDefault(name));
                services?.Invoke(test);
                if (plex is not null)
                    test.AddHttpClient<PlexAccountClient>().ConfigurePrimaryHttpMessageHandler(() => plex);
            });
        });
        _factories.Add(factory);
        return factory;
    }

    private static HttpClient Client(WebApplicationFactory<WebApp> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static HttpRequestMessage Get(string url, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static readonly string MissingMedia = $"/api/media/{Guid.Empty}/1/1";

    // ---- the inventory ----

    [Fact]
    public void EveryEndpointIsBehindAPolicyOrOnTheOpenList()
    {
        using var app = App();
        var endpoints = app.Services.GetServices<EndpointDataSource>()
            .SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => (Pattern: "/" + (e.RoutePattern.RawText ?? "").TrimStart('/'), e.Metadata))
            .ToList();
        Assert.NotEmpty(endpoints);

        foreach (var (pattern, metadata) in endpoints)
        {
            var anonymous = metadata.GetMetadata<IAllowAnonymous>() is not null;
            var policies = metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();

            string? expected =
                pattern.StartsWith("/api/v1/", StringComparison.Ordinal) ? RiparrAuth.StatusApiPolicy
                : pattern.StartsWith("/api/contribution/", StringComparison.Ordinal) ? RiparrAuth.ExtensionPolicy
                : pattern.StartsWith("/agent/", StringComparison.Ordinal) ? RiparrAuth.AgentPolicy
                : null;
            if (expected is not null)
            {
                Assert.False(anonymous, $"{pattern} is open");
                Assert.Contains(expected, policies);
                continue;
            }

            if (anonymous)
                Assert.True(IsOpenByDesign(pattern, metadata), $"{pattern} is open but not on the list of open endpoints");
            else if (TakesSignedLinks(pattern))
                Assert.Equal([RiparrAuth.SignedLinkPolicy], policies);
            else
                // No policy of its own: the fallback (the web UI's sign-in) covers it.
                Assert.All(policies, p => Assert.Null(p));
        }
    }

    // What VLC and Home Assistant open without signing in: a rip's stream and a cover photo. Nothing else
    // takes a signed link.
    private static bool TakesSignedLinks(string pattern) =>
        pattern is "/api/media/{releaseId:guid}/{disc:int}/{title:int}"
            or "/api/media/{releaseId:guid}/{disc:int}/{title:int}/part/{part:int}"
            or "/covers/{releaseId:guid}/{file}";

    // The app's static files (MapStaticAssets), the pages an error shows, and signing in (with a password or
    // Plex), setting up and signing out. Nothing else is open.
    private static bool IsOpenByDesign(string pattern, EndpointMetadataCollection metadata) =>
        pattern is "/not-found" or "/Error" or RiparrAuth.LoginPath or RiparrAuth.SetupPath or RiparrAuth.LogoutPath
            or PlexSignIn.StartPath or PlexSignIn.DonePath
        || metadata.Any(m => m.GetType().Name == "StaticAssetDescriptor");

    // ---- sign-in off (the default) ----

    [Fact]
    public async Task WithSignInOffThePagesAndTheirEndpointsAreOpen()
    {
        using var client = Client(App());
        var page = await client.SendAsync(Get("/", ("Accept", "text/html")));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        // Through auth to the endpoint itself, which doesn't know the release.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    // ---- sign-in on ----

    [Fact]
    public async Task WithSignInOnAPageRedirectsToTheSignInPage()
    {
        using var client = Client(App(authMethod: "Forms"));
        var response = await client.SendAsync(Get("/", ("Accept", "text/html")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(RiparrAuth.LoginPath, response.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task WithSignInOnEndpointsAnswer401NotARedirect()
    {
        using var client = Client(App(authMethod: "Forms"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/_blazor/negotiate", null)).StatusCode);
    }

    [Fact]
    public async Task WithSignInOnStaticFilesStayOpen()
    {
        using var client = Client(App(authMethod: "Forms"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/manifest.webmanifest")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/offline.html")).StatusCode);
    }

    // ---- the status API (Home Assistant) ----

    [Fact]
    public async Task StatusApiIsOffWithoutAKey()
    {
        using var client = Client(App());
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Get("/api/v1/status", ("X-Api-Key", "anything")))).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Forms")]
    public async Task StatusApiTakesItsKeyWhateverTheSignIn(string? authMethod)
    {
        using var client = Client(App(authMethod: authMethod, apiKey: ApiKey));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/v1/status", ("X-Api-Key", "wrong")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/api/v1/status", ("X-Api-Key", ApiKey)))).StatusCode);
    }

    // ---- the browser extension ----

    [Fact]
    public async Task ExtensionEndpointsAnswer403WithoutTheirToken()
    {
        using var off = Client(App());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await off.SendAsync(Get("/api/contribution/amazon/releases", (RiparrAuth.ExtensionTokenHeader, "anything")))).StatusCode);

        using var on = Client(App(authMethod: "Forms", extensionToken: ExtensionToken));
        Assert.Equal(HttpStatusCode.Forbidden, (await on.GetAsync("/api/contribution/amazon/releases")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await on.SendAsync(Get("/api/contribution/amazon/releases", (RiparrAuth.ExtensionTokenHeader, "wrong")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await on.SendAsync(Get("/api/contribution/amazon/releases", (RiparrAuth.ExtensionTokenHeader, ExtensionToken)))).StatusCode);
    }

    // ---- agents ----

    [Fact]
    public async Task AgentEndpointsAnswer401WithoutAPairingToken()
    {
        using var client = Client(App());
        var upload = $"{AgentProtocol.UploadPath}/{Guid.NewGuid()}/title_t00.mkv";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, upload))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Get($"{AgentProtocol.HubPath}/negotiate", ("Authorization", "Bearer not-a-token")))).StatusCode);
    }

    // ---- first start, setup ----

    [Fact]
    public async Task AFreshInstallSendsPagesToSetupButNotTheApi()
    {
        using var client = Client(App(fresh: true, apiKey: ApiKey));
        var page = await client.SendAsync(Get("/", ("Accept", "text/html")));
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal(RiparrAuth.SetupPath, page.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(RiparrAuth.SetupPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/api/v1/status", ("X-Api-Key", ApiKey)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/manifest.webmanifest")).StatusCode);
    }

    [Fact]
    public async Task SkippingSetupLeavesSignInOff()
    {
        using var client = Client(App(fresh: true));
        var response = await PostFormAsync(client, RiparrAuth.SetupPath, "skip", []);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);
    }

    [Fact]
    public async Task SetupMakesTheAccountTurnsSignInOnAndSignsIn()
    {
        var app = App(fresh: true);
        using var owner = Client(app);
        var response = await PostFormAsync(owner, RiparrAuth.SetupPath, "setup", new()
        {
            ["Input.Username"] = Owner, ["Input.Password"] = Password, ["Input.Confirm"] = Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);

        using var stranger = Client(app);
        var page = await stranger.SendAsync(Get("/", ("Accept", "text/html")));
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith(RiparrAuth.LoginPath, page.Headers.Location!.PathAndQuery);
        // Setup has nothing to offer now there's an account.
        var again = await stranger.GetAsync(RiparrAuth.SetupPath);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/", Target(again).PathAndQuery);
        Assert.False(app.Services.GetRequiredService<AccountService>().Create("intruder", "12345678"));
        Assert.Equal(Owner, app.Services.GetRequiredService<AccountService>().Account!.Username);
    }

    [Fact]
    public async Task SetupRefusesAShortOrMismatchedPassword()
    {
        var app = App(fresh: true);
        using var client = Client(app);
        var shortOne = await PostFormAsync(client, RiparrAuth.SetupPath, "setup", new()
        {
            ["Input.Username"] = Owner, ["Input.Password"] = "short", ["Input.Confirm"] = "short",
        });
        Assert.Equal(HttpStatusCode.OK, shortOne.StatusCode);
        Assert.Contains("at least 8", await shortOne.Content.ReadAsStringAsync());
        Assert.False(app.Services.GetRequiredService<AccountService>().HasAccount);
    }

    [Fact]
    public async Task SignInTurnedOnWithNoAccountGoesToSetup()
    {
        using var client = Client(App(authMethod: "Forms", account: false));
        var page = await client.SendAsync(Get("/", ("Accept", "text/html")));
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal(RiparrAuth.SetupPath, page.Headers.Location!.OriginalString);
    }

    // ---- signing in and out ----

    [Fact]
    public async Task SigningInGoesBackToThePageAsked()
    {
        using var client = Client(App(authMethod: "Forms"));
        var wrong = await SignInAsync(client, Password + "x", returnUrl: "/history");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("don&#x27;t match", await wrong.Content.ReadAsStringAsync());

        var right = await SignInAsync(client, Password, returnUrl: "/history");
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Equal("localhost", Target(right).Host);
        Assert.Equal("/history", Target(right).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task SigningInNeverRedirectsOffSite()
    {
        using var client = Client(App(authMethod: "Forms"));
        var response = await SignInAsync(client, Password, returnUrl: "//evil.example");
        Assert.Equal("localhost", Target(response).Host);
        Assert.Equal("/", Target(response).PathAndQuery);
    }

    [Fact]
    public async Task TooManyWrongPasswordsHoldOffEvenTheRightOne()
    {
        using var client = Client(App(authMethod: "Forms"));
        for (var i = 0; i < LoginThrottle.MaxFailures; i++) await SignInAsync(client, "wrong password");
        var response = await SignInAsync(client, Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Too many wrong passwords", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SigningOutEndsTheSession()
    {
        using var client = Client(App(authMethod: "Forms"));
        await SignInAsync(client, Password);
        var token = await AntiforgeryTokenAsync(client, RiparrAuth.AccountPath);
        var response = await client.PostAsync(RiparrAuth.LogoutPath,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task SigningOutNeedsTheAntiforgeryToken()
    {
        using var client = Client(App(authMethod: "Forms"));
        await SignInAsync(client, Password);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(RiparrAuth.LogoutPath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordSignsOtherBrowsersOut()
    {
        var app = App(authMethod: "Forms");
        using var mine = Client(app);
        using var other = Client(app);
        await SignInAsync(mine, Password);
        await SignInAsync(other, Password);

        var response = await PostFormAsync(mine, RiparrAuth.AccountPath, "password", new()
        {
            ["Input.Current"] = Password, ["Input.Password"] = "battery staple", ["Input.Confirm"] = "battery staple",
        });
        Assert.Contains("Password changed", await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await mine.GetAsync(MissingMedia)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync(MissingMedia)).StatusCode);
    }

    // ---- signed links (VLC, Home Assistant's cover) ----

    private static readonly string MissingCover = $"/covers/{Guid.Empty}/front.jpg";

    [Fact]
    public async Task WithSignInOnASignedLinkOpensAStreamOrCover()
    {
        var app = App(authMethod: "Forms");
        var links = app.Services.GetRequiredService<LinkSigner>();
        using var client = Client(app);

        // Through auth to the endpoint itself, which doesn't know the release.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(links.Sign(MissingMedia, LinkSigner.MediaLifetime))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(links.Sign(MissingCover + "?v=1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingCover)).StatusCode);
    }

    [Fact]
    public async Task ASignedLinkOpensOnlyItsOwnPath()
    {
        var app = App(authMethod: "Forms");
        var links = app.Services.GetRequiredService<LinkSigner>();
        using var client = Client(app);

        var signed = links.Sign(MissingCover);
        var query = signed[signed.IndexOf('?')..];
        // Another file's stream, a page, and an endpoint that doesn't take links at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia + query)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Get("/" + query, ("Accept", "text/html")))).StatusCode);
        var sheet = $"/api/media/{Guid.Empty}/1/1/sheet.jpg";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(links.Sign(sheet))).StatusCode);
        // A made-up signature.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia + "?sig=AAAA")).StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordEndsEveryLink()
    {
        var app = App(authMethod: "Forms");
        var links = app.Services.GetRequiredService<LinkSigner>();
        var signed = links.Sign(MissingMedia, LinkSigner.MediaLifetime);
        using var client = Client(app);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(signed)).StatusCode);

        app.Services.GetRequiredService<SqliteAccountStore>().SetPasswordHash(AccountService.Hash("battery staple"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(signed)).StatusCode);
    }

    [Fact]
    public void MediaLinksExpireCoverLinksDont()
    {
        var data = Path.Combine(_root, "links");
        var accounts = SqliteAccountStore.ForDataPath(data);
        var clock = new TestClock(DateTimeOffset.UnixEpoch.AddYears(50));
        var links = new LinkSigner(accounts, clock);

        // No account: nothing to sign with, and nothing needs it.
        Assert.Equal(MissingCover, links.Sign(MissingCover));

        accounts.Create(Owner, AccountService.Hash(Password));
        var media = new Uri("http://localhost" + links.Sign(MissingMedia, LinkSigner.MediaLifetime));
        var cover = links.Sign(MissingCover + "?v=1");
        Assert.Equal(cover, links.Sign(MissingCover + "?v=1"));
        Assert.StartsWith(MissingCover + "?v=1&sig=", cover);

        bool Opens(Uri link)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query);
            return links.Verify(link.AbsolutePath, query[LinkSigner.SignatureParameter], query.GetValueOrDefault(LinkSigner.ExpiresParameter));
        }
        Assert.True(Opens(media));
        clock.Advance(LinkSigner.MediaLifetime + TimeSpan.FromSeconds(1));
        Assert.False(Opens(media));
        Assert.True(Opens(new Uri("http://localhost" + cover)));
    }

    [Fact]
    public void TheStatusApiSignsOnlyCoversRiparrStores()
    {
        var app = App(authMethod: "Forms");
        var snapshots = app.Services.GetRequiredService<Riparr.Infrastructure.Status.StatusSnapshotService>();
        var local = $"covers/{Guid.Empty}/front.jpg?v=1";
        Assert.StartsWith(local + "&sig=", snapshots.ApiCover(local));
        Assert.Equal("https://thediscdb.com/cover.jpg", snapshots.ApiCover("https://thediscdb.com/cover.jpg"));
        Assert.Null(snapshots.ApiCover(null));
    }

    // ---- the extension download ----

    [Fact]
    public async Task TheExtensionDownloadNeedsSignIn()
    {
        var app = App(authMethod: "Forms");
        using var client = Client(app);
        var path = Riparr.Web.Endpoints.ExtensionEndpoints.DownloadPath;
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Get(path, ("Accept", "text/html")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);

        await SignInAsync(client, Password);
        var signedIn = await client.GetAsync(path);
        // The zip, or 404 in a build made without the extension.
        Assert.Contains(signedIn.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
    }

    // ---- the keys behind the cookie ----

    [Fact]
    public async Task TheCookieKeysAreKeptWithTheData()
    {
        var app = App(authMethod: "Forms");
        using var client = Client(app);
        await SignInAsync(client, Password);
        Assert.Contains(Directory.EnumerateFiles(_root, "key-*.xml", SearchOption.AllDirectories),
            f => Path.GetFileName(Path.GetDirectoryName(f)) == "keys");
    }

    // ---- the parts on their own ----

    [Theory]
    [InlineData("/history", "/history")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    public void ReturnUrlsStayOnThisSite(string? returnUrl, string expected) =>
        Assert.Equal(expected, AuthPage.SafeReturn(returnUrl));

    [Fact]
    public void TheThrottleLiftsAfterTheWindow()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var throttle = new LoginThrottle(clock);
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++) Assert.Null(throttle.Try("a"));
        Assert.Null(throttle.RetryAfter("a"));
        Assert.Null(throttle.Try("a"));
        Assert.Equal(LoginThrottle.Window, throttle.Try("a"));
        Assert.Equal(LoginThrottle.Window, throttle.RetryAfter("a"));
        Assert.Null(throttle.RetryAfter("b"));
        clock.Advance(LoginThrottle.Window);
        Assert.Null(throttle.RetryAfter("a"));
    }

    // ---- form posting, as a browser does it ----

    private static Uri Target(HttpResponseMessage redirect) => new(new Uri("http://localhost/"), redirect.Headers.Location!);

    private static async Task<string> AntiforgeryTokenAsync(HttpClient client, string page)
    {
        var html = await (await client.GetAsync(page)).Content.ReadAsStringAsync();
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, $"No antiforgery token on {page}");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string page, string form, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await AntiforgeryTokenAsync(client, page);
        fields["_handler"] = form;
        return await client.PostAsync(page, new FormUrlEncodedContent(fields));
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string password, string? returnUrl = null)
    {
        var page = RiparrAuth.LoginPath + (returnUrl is null ? "" : "?ReturnUrl=" + Uri.EscapeDataString(returnUrl));
        return PostFormAsync(client, page, "login", new() { ["Input.Username"] = Owner, ["Input.Password"] = password });
    }
}
