using System.Net.Http.Headers;
using System.Text.Json;

namespace Riparr.Infrastructure.Plex;

/// <summary>A sign-in started with plex.tv: its id (for polling) and the code the sign-in page is opened with.</summary>
public sealed record PlexPin(long Id, string Code);

/// <summary>One way to reach a server, as plex.tv lists it.</summary>
public sealed record PlexConnection(string Uri, string Address, int Port, string Protocol, bool Local, bool Relay);

/// <summary>
/// The Plex account a token belongs to. <see cref="ConfirmedEmail"/> is null until its owner has confirmed the
/// address: before that, anyone could have typed it.
/// </summary>
public sealed record PlexUser(string Id, string Username, string? ConfirmedEmail);

/// <summary>A Plex Media Server the signed-in account can use, with the token for it.</summary>
public sealed record PlexServer(string Name, string ClientIdentifier, bool Owned, string? AccessToken, IReadOnlyList<PlexConnection> Connections);

/// <summary>
/// "Sign in with Plex", the way Overseerr and Tautulli do it: plex.tv's PIN flow. Riparr asks plex.tv for a PIN,
/// the user approves it on Plex's own sign-in page (Riparr never sees the password), and Riparr collects the
/// token by polling the PIN. The token then lists the account's servers and the addresses each can be reached on.
/// See Plex's "Authenticating with Plex" developer guide.
/// </summary>
public sealed class PlexAccountClient(HttpClient http)
{
    private const string PlexTv = "https://plex.tv";

    /// <summary>The Plex sign-in page for a PIN. With <paramref name="forwardUrl"/>, Plex sends the browser
    /// there once the user has signed in.</summary>
    public static string AuthUrl(string clientId, string code, string? forwardUrl = null) =>
        "https://app.plex.tv/auth#?" + string.Join("&", new[]
        {
            $"clientID={Uri.EscapeDataString(clientId)}",
            $"code={Uri.EscapeDataString(code)}",
            $"{Uri.EscapeDataString("context[device][product]")}=Riparr",
            forwardUrl is null ? null : $"forwardUrl={Uri.EscapeDataString(forwardUrl)}",
        }.OfType<string>());

    /// <summary>The account a token belongs to; null when plex.tv can't be reached or refuses the token.</summary>
    public async Task<PlexUser?> GetUserAsync(string clientId, string token, CancellationToken ct = default)
    {
        try
        {
            using var req = Request(HttpMethod.Get, "/api/v2/user", clientId);
            req.Headers.Add("X-Plex-Token", token);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await ReadAsync(resp, ct);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var i) && i.TryGetInt64(out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return id is not null && Str(root, "username") is { Length: > 0 } username
                ? new PlexUser(id, username, Bool(root, "confirmed") ? Str(root, "email") : null)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Start a sign-in; null when plex.tv can't be reached.</summary>
    public async Task<PlexPin?> CreatePinAsync(string clientId, CancellationToken ct = default)
    {
        try
        {
            using var req = Request(HttpMethod.Post, "/api/v2/pins?strong=true", clientId);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await ReadAsync(resp, ct);
            var root = doc.RootElement;
            return root.TryGetProperty("id", out var id) && id.TryGetInt64(out var pinId)
                && root.TryGetProperty("code", out var code) && code.GetString() is { Length: > 0 } c
                ? new PlexPin(pinId, c)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The token once the user has approved the PIN; null while still waiting (or on a hiccup -
    /// the caller just asks again).</summary>
    public async Task<string?> CheckPinAsync(string clientId, long pinId, CancellationToken ct = default)
    {
        try
        {
            using var req = Request(HttpMethod.Get, $"/api/v2/pins/{pinId}", clientId);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await ReadAsync(resp, ct);
            return doc.RootElement.TryGetProperty("authToken", out var token) && token.ValueKind == JsonValueKind.String
                && token.GetString() is { Length: > 0 } t
                ? t
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The Plex Media Servers the account can use, owned ones first; null when plex.tv can't be reached.</summary>
    public async Task<IReadOnlyList<PlexServer>?> GetServersAsync(string clientId, string token, CancellationToken ct = default)
    {
        try
        {
            using var req = Request(HttpMethod.Get, "/api/v2/resources?includeHttps=1&includeRelay=0", clientId);
            req.Headers.Add("X-Plex-Token", token);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = await ReadAsync(resp, ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var servers = new List<PlexServer>();
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (Str(r, "provides") is not { } provides || !provides.Split(',').Contains("server")) continue;
                var connections = r.TryGetProperty("connections", out var cs) && cs.ValueKind == JsonValueKind.Array
                    ? cs.EnumerateArray().Select(c => new PlexConnection(
                            Str(c, "uri") ?? "",
                            Str(c, "address") ?? "",
                            c.TryGetProperty("port", out var p) && p.TryGetInt32(out var port) ? port : 32400,
                            Str(c, "protocol") ?? "http",
                            Bool(c, "local"),
                            Bool(c, "relay")))
                        .ToList()
                    : [];
                servers.Add(new PlexServer(
                    Str(r, "name") ?? "Plex Media Server",
                    Str(r, "clientIdentifier") ?? "",
                    Bool(r, "owned"),
                    Str(r, "accessToken"),
                    connections));
            }
            return servers.OrderByDescending(s => s.Owned).ThenBy(s => s.Name).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The addresses worth trying for a server, in order: its LAN address over plain HTTP (no
    /// certificate to worry about), its LAN address as Plex's own https name, then any direct remote address.
    /// Relays are left out - they're slow and capped.</summary>
    public static IReadOnlyList<string> Candidates(PlexServer server) =>
        server.Connections.Where(c => c.Local && !c.Relay && c.Address.Length > 0).Select(c => $"http://{c.Address}:{c.Port}")
            .Concat(server.Connections.Where(c => c.Local && !c.Relay).Select(c => c.Uri))
            .Concat(server.Connections.Where(c => !c.Local && !c.Relay).Select(c => c.Uri))
            .Where(u => u.Length > 0)
            .Distinct()
            .ToList();

    /// <summary>The first address Riparr can actually read the library through, or null.</summary>
    public async Task<string?> FindWorkingAddressAsync(PlexServer server, string token, CancellationToken ct = default)
    {
        foreach (var candidate in Candidates(server))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{candidate.TrimEnd('/')}/library/sections");
                req.Headers.Add("X-Plex-Token", token);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var resp = await http.SendAsync(req, timeout.Token);
                if (resp.IsSuccessStatusCode) return candidate;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                if (ct.IsCancellationRequested) throw;
            }
        }
        return null;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string clientId)
    {
        var req = new HttpRequestMessage(method, PlexTv + path);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("X-Plex-Product", "Riparr");
        req.Headers.Add("X-Plex-Client-Identifier", clientId);
        req.Headers.Add("X-Plex-Device-Name", "Riparr");
        return req;
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
