using System.Net;
using Riparr.Infrastructure.Plex;

namespace Riparr.Tests;

// "Sign in with Plex": the plex.tv PIN flow, the server list, and picking an address that works.
public class PlexAccountClientTests
{
    private const string Resources = """
    [
      { "name": "Unraid", "provides": "server", "owned": true, "accessToken": "server-token", "clientIdentifier": "abc",
        "connections": [
          { "protocol": "https", "address": "203.0.113.7", "port": 32400, "uri": "https://203-0-113-7.abc.plex.direct:32400", "local": false, "relay": false },
          { "protocol": "https", "address": "192.168.1.125", "port": 32400, "uri": "https://192-168-1-125.abc.plex.direct:32400", "local": true, "relay": false },
          { "protocol": "https", "address": "10.0.0.1", "port": 8443, "uri": "https://relay.plex.direct:8443", "local": false, "relay": true }
        ] },
      { "name": "Friend's Plex", "provides": "server", "owned": false, "accessToken": "shared-token", "clientIdentifier": "def", "connections": [] },
      { "name": "My Phone", "provides": "client,player", "owned": true, "connections": [] }
    ]
    """;

    [Fact]
    public async Task Creates_a_pin_and_collects_the_token_once_approved()
    {
        var handler = new Handler();
        handler.Reply("/api/v2/pins", """{ "id": 42, "code": "abcd1234", "authToken": null }""");
        var client = new PlexAccountClient(new HttpClient(handler));

        var pin = await client.CreatePinAsync("riparr-1");

        Assert.Equal(new PlexPin(42, "abcd1234"), pin);
        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("riparr-1", request.Headers.GetValues("X-Plex-Client-Identifier").Single());
        Assert.Equal("Riparr", request.Headers.GetValues("X-Plex-Product").Single());

        handler.Reply("/api/v2/pins/42", """{ "id": 42, "code": "abcd1234", "authToken": null }""");
        Assert.Null(await client.CheckPinAsync("riparr-1", 42));
        handler.Reply("/api/v2/pins/42", """{ "id": 42, "code": "abcd1234", "authToken": "user-token" }""");
        Assert.Equal("user-token", await client.CheckPinAsync("riparr-1", 42));
    }

    [Fact]
    public void The_sign_in_page_carries_the_client_and_code() =>
        Assert.Equal("https://app.plex.tv/auth#?clientID=riparr-1&code=abcd1234&context%5Bdevice%5D%5Bproduct%5D=Riparr",
            PlexAccountClient.AuthUrl("riparr-1", "abcd1234"));

    [Fact]
    public async Task Lists_servers_owned_first_and_skips_players()
    {
        var handler = new Handler();
        handler.Reply("/api/v2/resources", Resources);
        var client = new PlexAccountClient(new HttpClient(handler));

        var servers = await client.GetServersAsync("riparr-1", "user-token");

        Assert.NotNull(servers);
        Assert.Equal(["Unraid", "Friend's Plex"], servers.Select(s => s.Name));
        Assert.True(servers[0].Owned);
        Assert.Equal("server-token", servers[0].AccessToken);
        Assert.Equal("user-token", handler.Requests.Single().Headers.GetValues("X-Plex-Token").Single());
    }

    [Fact]
    public async Task Tries_the_lan_address_first_and_never_a_relay()
    {
        var handler = new Handler();
        handler.Reply("/api/v2/resources", Resources);
        var client = new PlexAccountClient(new HttpClient(handler));
        var server = (await client.GetServersAsync("riparr-1", "t"))![0];

        Assert.Equal(
            ["http://192.168.1.125:32400", "https://192-168-1-125.abc.plex.direct:32400", "https://203-0-113-7.abc.plex.direct:32400"],
            PlexAccountClient.Candidates(server));
    }

    [Fact]
    public async Task Picks_the_first_address_that_answers()
    {
        var handler = new Handler();
        handler.Reply("/api/v2/resources", Resources);
        var client = new PlexAccountClient(new HttpClient(handler));
        var server = (await client.GetServersAsync("riparr-1", "t"))![0];
        // Plain http is refused (a server set to "secure connections: required"); the plex.direct name works.
        handler.Fail("192.168.1.125");
        handler.Reply("/library/sections", """{ "MediaContainer": {} }""");

        var address = await client.FindWorkingAddressAsync(server, "server-token");

        Assert.Equal("https://192-168-1-125.abc.plex.direct:32400", address);
        Assert.Equal("server-token", handler.Requests.Last().Headers.GetValues("X-Plex-Token").Single());
    }

    [Fact]
    public async Task An_unreachable_plex_tv_is_null_not_an_exception()
    {
        var handler = new Handler { Throw = true };
        var client = new PlexAccountClient(new HttpClient(handler));

        Assert.Null(await client.CreatePinAsync("riparr-1"));
        Assert.Null(await client.CheckPinAsync("riparr-1", 1));
        Assert.Null(await client.GetServersAsync("riparr-1", "t"));
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _replies = [];
        private readonly HashSet<string> _failHosts = [];
        public List<HttpRequestMessage> Requests { get; } = [];
        public bool Throw { get; set; }

        public void Reply(string path, string json) => _replies[path] = json;
        public void Fail(string host) => _failHosts.Add(host);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Throw || _failHosts.Contains(request.RequestUri!.Host)) throw new HttpRequestException("refused");
            return Task.FromResult(_replies.TryGetValue(request.RequestUri.AbsolutePath, out var json)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
