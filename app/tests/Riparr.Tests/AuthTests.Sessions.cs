using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Riparr.Core.Agents;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Auth;
using Riparr.Infrastructure.Configuration;
using Riparr.Web.Auth;

namespace Riparr.Tests;

// Found reviewing sign-in: the setup page's dead ends, sessions that outlived signing out, and ways around the lockout.
public sealed partial class AuthTests
{
    // ---- setup ----

    [Fact]
    public async Task AFreshInstallWithSignInTurnedOffByTheEnvironmentOpensStraightAway()
    {
        using var client = Client(App(fresh: true, authMethod: "None", env: new() { ["AUTH_METHOD"] = "None" }));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);
    }

    [Fact]
    public async Task SkippingSetupWithSignInOnAndNoAccountTurnsItOff()
    {
        // What's left after AUTH_METHOD=None, removing the account and taking the variable away again.
        var app = App(account: false, stored: new() { ["Auth:Method"] = "Forms" });
        using var client = Client(app);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);
        await PostFormAsync(client, RiparrAuth.SetupPath, "skip", []);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/", ("Accept", "text/html")))).StatusCode);
        Assert.Equal(AuthMethod.None, Current(app).Auth.Method);
    }

    [Fact]
    public async Task SkippingCantTurnOffAnAccountsSignIn()
    {
        var app = App(stored: new() { ["Auth:Method"] = "Forms" }, account: false);
        using var stranger = Client(app);
        // The setup page opened before the owner made the account, and its Skip pressed after.
        var token = await AntiforgeryTokenAsync(stranger, RiparrAuth.SetupPath);
        Assert.True(app.Services.GetRequiredService<AccountService>().Create(Owner, Password));
        await stranger.PostAsync(RiparrAuth.SetupPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["_handler"] = "skip",
        }));
        Assert.Equal(AuthMethod.Forms, Current(app).Auth.Method);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(MissingMedia)).StatusCode);
    }

    // ---- agents off ----

    [Theory]
    [InlineData(null)]
    [InlineData("Forms")]
    public async Task WithAgentsOffTheirEndpointsAnswer404WhateverTheSignIn(string? authMethod)
    {
        using var client = Client(App(authMethod: authMethod, agents: false));
        // 401 would tell the agent its token is wrong, and it would stop trying.
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsync($"{AgentProtocol.HubPath}/negotiate?negotiateVersion=1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{AgentProtocol.UploadPath}/{Guid.NewGuid()}/a.mkv"))).StatusCode);
    }

    // ---- sessions ----

    // The user each page's authorization saw: what a live connection opened then would keep.
    private sealed class SeenUser : IAuthorizationHandler
    {
        public ClaimsPrincipal? User { get; private set; }

        public Task HandleAsync(AuthorizationHandlerContext context)
        {
            if (AccountService.IsSignedIn(context.User)) User = context.User;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SigningOutEndsTheSessionInItsOpenTabsButNotOtherBrowsers()
    {
        var seen = new SeenUser();
        var app = App(authMethod: "Forms", services: s => s.AddSingleton<IAuthorizationHandler>(seen));
        var accounts = app.Services.GetRequiredService<AccountService>();
        using var mine = Client(app);
        using var other = Client(app);
        await SignInAsync(other, Password);
        await SignInAsync(mine, Password);
        await mine.GetAsync(MissingMedia);
        var openTab = seen.User!;
        Assert.True(accounts.Allows(openTab));

        var told = 0;
        app.Services.GetRequiredService<SignInSessions>().Changed += () => told++;
        var token = await AntiforgeryTokenAsync(mine, RiparrAuth.AccountPath);
        await mine.PostAsync(RiparrAuth.LogoutPath, new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));

        Assert.Equal(1, told);
        Assert.False(accounts.Allows(openTab));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(MissingMedia)).StatusCode);
    }

    [Fact]
    public async Task ACopiedCookieEndsWithTheSignOut()
    {
        var app = App(authMethod: "Forms");
        using var mine = Client(app);
        var cookie = (await SignInAsync(mine, Password)).Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("Riparr.Auth=")).Split(';')[0];
        using var copy = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Assert.Equal(HttpStatusCode.NotFound, (await copy.SendAsync(Get(MissingMedia, ("Cookie", cookie)))).StatusCode);

        var token = await AntiforgeryTokenAsync(mine, RiparrAuth.AccountPath);
        await mine.PostAsync(RiparrAuth.LogoutPath, new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await copy.SendAsync(Get(MissingMedia, ("Cookie", cookie)))).StatusCode);
    }

    [Fact]
    public async Task AnOpenTabEndsWhenItsCookieRunsOut()
    {
        var seen = new SeenUser();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var app = App(authMethod: "Forms", services: s =>
        {
            s.AddSingleton<IAuthorizationHandler>(seen);
            s.AddSingleton<TimeProvider>(clock);
        });
        var accounts = app.Services.GetRequiredService<AccountService>();
        using var client = Client(app);
        await SignInAsync(client, Password);
        await client.GetAsync(MissingMedia);

        clock.Advance(SignInSessions.Lifetime - TimeSpan.FromMinutes(5));
        Assert.True(accounts.Allows(seen.User!));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(accounts.Allows(seen.User!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingThePasswordKeepsHowLongThisBrowserStaysSignedIn(bool remember)
    {
        using var client = Client(App(authMethod: "Forms"));
        await PostFormAsync(client, RiparrAuth.LoginPath, "login", new()
        {
            ["Input.Username"] = Owner, ["Input.Password"] = Password, ["Input.Remember"] = remember ? "true" : "false",
        });
        var changed = await ChangePasswordAsync(client, Password, "battery staple");
        var cookie = changed.Headers.GetValues("Set-Cookie").Last(c => c.StartsWith("Riparr.Auth="));
        Assert.DoesNotContain("Riparr.Auth=;", cookie);
        Assert.Equal(remember, cookie.Contains("expires=", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<HttpResponseMessage> ChangePasswordAsync(HttpClient client, string current, string password) =>
        PostFormAsync(client, RiparrAuth.AccountPath, "password", new()
        {
            ["Input.Current"] = current, ["Input.Password"] = password, ["Input.Confirm"] = password,
        });

    // ---- the lockout ----

    [Fact]
    public async Task GuessesSentAllAtOnceStillStopAtTheLimit()
    {
        var throttle = new LoginThrottle(new TestClock(DateTimeOffset.UnixEpoch));
        var tries = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => throttle.Try("a"))));
        Assert.Equal(LoginThrottle.MaxFailures, tries.Count(wait => wait is null));
    }

    [Fact]
    public async Task ThePasswordPageLocksOutGuessesToo()
    {
        using var client = Client(App(authMethod: "Forms"));
        await SignInAsync(client, Password);
        // Mistyping the new password isn't a guess.
        for (var i = 0; i < LoginThrottle.MaxFailures; i++) await ChangePasswordAsync(client, Password, "short");
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            Assert.Contains("isn&#x27;t right", await (await ChangePasswordAsync(client, "wrong guess", "battery staple")).Content.ReadAsStringAsync());
        Assert.Contains("Too many wrong passwords", await (await ChangePasswordAsync(client, Password, "battery staple")).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("::ffff:192.168.1.20", "192.168.1.20")]
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:bbbb::9", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    public void TheLockoutCountsAnIpv6NetworkAsOneAddress(string address, string key) =>
        Assert.Equal(key, LoginThrottle.KeyOf(IPAddress.Parse(address)));

    [Fact]
    public void TheLockoutForgetsAddressesItNoLongerCounts()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var throttle = new LoginThrottle(clock);
        for (var i = 0; i < 100; i++) throttle.Try($"10.0.0.{i}");
        Assert.Equal(100, throttle.Tracked);
        clock.Advance(LoginThrottle.Window);
        throttle.Try("10.0.1.1");
        Assert.Equal(1, throttle.Tracked);
    }

    // ---- Plex ----

    [Theory]
    // Anyone can type someone else's address into a new Plex account: only a confirmed one says who they are.
    [InlineData("friend@example.com", "stranger", "friend@example.com", false, false)]
    [InlineData("friend@example.com", "stranger", "friend@example.com", true, true)]
    // Nor does an address used as the username.
    [InlineData("friend@example.com", "friend@example.com", null, false, false)]
    [InlineData("friend", "friend", "friend@example.com", false, true)]
    public async Task APlexEmailCountsOnlyOnceConfirmed(string allowed, string username, string? email, bool confirmed, bool letIn)
    {
        using var client = Client(App(authMethod: "Forms", stored: PlexOwner(allowed), plex: new FakePlexTv("9", username, email, confirmed)));
        await PlexRoundTripAsync(client);
        Assert.Equal(letIn ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, (await client.GetAsync(MissingMedia)).StatusCode);
    }

    // ---- the pages anyone can see ----

    [Theory]
    [InlineData("/not-found")]
    [InlineData("/Error")]
    public async Task ErrorPagesShowNothingOfTheAppToSomeoneSignedOut(string path)
    {
        using var client = Client(App(authMethod: "Forms"));
        var html = await (await client.SendAsync(Get(path, ("Accept", "text/html")))).Content.ReadAsStringAsync();
        Assert.Contains("auth-card", html);
        Assert.DoesNotContain("class=\"page\"", html);
        Assert.DoesNotContain("topbar", html);
    }
}
