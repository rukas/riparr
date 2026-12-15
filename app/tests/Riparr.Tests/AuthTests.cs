using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Riparr.Core.Agents;
using Riparr.Web.Auth;
// Any Riparr.Web type points the test host at Program.cs (riparr-eval has a Program of its own).
using WebApp = Riparr.Web.Auth.RiparrAccessRequirement;

namespace Riparr.Tests;

// Who may call what, against the real app (Program.cs): every endpoint is either behind a policy or on a short
// list of open ones, sign-in stays off until it's turned on, and the keyed clients (Home Assistant, the browser
// extension, agents) answer exactly as before their checks became authentication schemes.
public sealed class AuthTests : IDisposable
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

    private WebApplicationFactory<WebApp> App(string? authMethod = null, string? apiKey = null, string? extensionToken = null)
    {
        var data = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var factory = new WebApplicationFactory<WebApp>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Riparr:DataPath", data);
            // No real drives, no polling: these tests are about the pipeline, not ripping.
            b.UseSetting("Riparr:Drives:Local", "false");
            b.UseSetting("Riparr:Monitor:Enabled", "false");
            b.UseSetting("Riparr:Agents:Enabled", "true");
            if (authMethod is not null) b.UseSetting("Riparr:Auth:Method", authMethod);
            if (apiKey is not null) b.UseSetting("Riparr:Api:Key", apiKey);
            if (extensionToken is not null) b.UseSetting("Riparr:Contribution:CookieSyncToken", extensionToken);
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
            else
                // No policy of its own: the fallback (the web UI's sign-in) covers it.
                Assert.All(policies, p => Assert.Null(p));
        }
    }

    // The app's static files (MapStaticAssets) and the pages an error shows. Nothing else is open.
    private static bool IsOpenByDesign(string pattern, EndpointMetadataCollection metadata) =>
        pattern is "/not-found" or "/Error"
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
}
