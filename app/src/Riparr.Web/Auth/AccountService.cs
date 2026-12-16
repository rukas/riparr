using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Infrastructure.Auth;
using Riparr.Infrastructure.Plex;

namespace Riparr.Web.Auth;

/// <summary>
/// The sign-in account: whether sign-in is in force, checking a password, and the claims a cookie carries. The
/// cookie holds the account's security stamp, so changing the password signs every other browser out.
/// </summary>
public sealed class AccountService(SqliteAccountStore store, IOptionsMonitor<RiparrOptions> options)
{
    public const int MinPasswordLength = 8;
    public const string StampClaim = "riparr:stamp";
    public const string PlexIdClaim = "riparr:plex-id";
    public const string PlexEmailClaim = "riparr:plex-email";

    private static readonly PasswordHasher<RiparrAccount> Hasher = new();

    public RiparrAccount? Account => store.Get();

    public bool HasAccount => store.Get() is not null;

    /// <summary>Sign-in is on and there's an account to sign in to.</summary>
    public bool SignInRequired => options.CurrentValue.Auth.Method == AuthMethod.Forms && HasAccount;

    /// <summary>
    /// The pages should go to the setup page: a new install that hasn't set up or skipped sign-in, or sign-in
    /// turned on (say by <c>AUTH_METHOD</c>) with no account yet.
    /// </summary>
    public bool SetupNeeded
    {
        get
        {
            var auth = options.CurrentValue.Auth;
            return !HasAccount && (auth.SetupPending || auth.Method == AuthMethod.Forms);
        }
    }

    /// <summary>What a person may use: everything while sign-in isn't in force, otherwise a current cookie, or a
    /// request from the home network when <see cref="AuthOptions.SkipForLocalAddresses"/> is on.</summary>
    public bool Allows(ClaimsPrincipal user) => !SignInRequired || IsCurrent(user) || IsLocal(user);

    /// <summary>Let in as being on the home network (and that's still allowed).</summary>
    public bool IsLocal(ClaimsPrincipal user) =>
        options.CurrentValue.Auth.SkipForLocalAddresses
        && user.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType == RiparrAuth.LocalScheme);

    /// <summary>
    /// A signed-in principal whose stamp matches the account's (the password hasn't changed since): the account
    /// itself, or a Plex account that may still sign in.
    /// </summary>
    public bool IsCurrent(ClaimsPrincipal user)
    {
        if (CookieIdentity(user) is not { } identity || store.Get() is not { } account) return false;
        if (!string.Equals(identity.FindFirst(StampClaim)?.Value, account.SecurityStamp, StringComparison.Ordinal)) return false;
        return identity.FindFirst(PlexIdClaim)?.Value is { } plexId
            ? PlexAllows(new PlexUser(plexId, identity.Name ?? "", identity.FindFirst(PlexEmailClaim)?.Value))
            : string.Equals(identity.Name, account.Username, StringComparison.Ordinal);
    }

    /// <summary>Signed in with the sign-in cookie (not just let in from the home network).</summary>
    public static bool IsSignedIn(ClaimsPrincipal user) => CookieIdentity(user) is not null;

    private static ClaimsIdentity? CookieIdentity(ClaimsPrincipal user) =>
        user.Identities.FirstOrDefault(i => i.IsAuthenticated && i.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme);

    /// <summary>Sign in with Plex is on and has an owner to sign in as.</summary>
    public bool PlexSignInAvailable =>
        options.CurrentValue.Auth.Plex is { Enabled: true, OwnerId.Length: > 0 } && HasAccount;

    /// <summary>The Plex account may sign in: the linked owner, or one on the allowed list (by username or email).</summary>
    public bool PlexAllows(PlexUser plexUser)
    {
        if (!PlexSignInAvailable) return false;
        var plex = options.CurrentValue.Auth.Plex;
        if (string.Equals(plexUser.Id, plex.OwnerId, StringComparison.Ordinal)) return true;
        return AllowedPlexUsers(plex.AllowedUsers).Any(allowed =>
            string.Equals(allowed, plexUser.Username, StringComparison.OrdinalIgnoreCase)
            || (plexUser.Email is { Length: > 0 } email && string.Equals(allowed, email, StringComparison.OrdinalIgnoreCase)));
    }

    public static IReadOnlyList<string> AllowedPlexUsers(string? list) =>
        (list ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string? CheckNewPassword(string? password, string? confirm)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            return $"Use at least {MinPasswordLength} characters.";
        if (password != confirm) return "The passwords don't match.";
        return null;
    }

    public static string? CheckUsername(string? username) =>
        string.IsNullOrWhiteSpace(username) ? "Choose a username." : username.Trim().Length > 64 ? "That's a long username: 64 characters at most." : null;

    /// <summary>Hash a password for the account (tests and the account store's callers).</summary>
    public static string Hash(string password) => Hasher.HashPassword(null!, password);

    /// <summary>Create the account. False if one already exists.</summary>
    public bool Create(string username, string password) => store.Create(username.Trim(), Hash(password));

    /// <summary>The account, if the username and password are right.</summary>
    public RiparrAccount? Verify(string? username, string? password)
    {
        if (store.Get() is not { } account || username is null || password is null) return null;
        // Check the password even for a wrong username, so the time taken doesn't say which was wrong.
        var result = Hasher.VerifyHashedPassword(account, account.PasswordHash, password);
        if (!string.Equals(username.Trim(), account.Username, StringComparison.OrdinalIgnoreCase)) return null;
        if (result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded) store.SetPasswordHash(Hash(password), newStamp: false);
        return store.Get();
    }

    /// <summary>Change the password, which signs every browser out. Null on success, else the problem.</summary>
    public string? ChangePassword(string? current, string? password, string? confirm)
    {
        if (store.Get() is not { } account) return "There's no account yet.";
        if (current is null || Hasher.VerifyHashedPassword(account, account.PasswordHash, current) == PasswordVerificationResult.Failed)
            return "The current password isn't right.";
        if (CheckNewPassword(password, confirm) is { } problem) return problem;
        store.SetPasswordHash(Hash(password!));
        return null;
    }

    public static ClaimsPrincipal Principal(RiparrAccount account) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, account.Username), new Claim(StampClaim, account.SecurityStamp),
                // What the antiforgery token is tied to (rather than every claim of every identity, which would
                // change with the home network's identity).
                new Claim(ClaimTypes.NameIdentifier, "account:" + account.Username),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>A Plex account signed in. It carries the account's stamp too, so a password change ends it.</summary>
    public static ClaimsPrincipal Principal(RiparrAccount account, PlexUser plexUser) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, plexUser.Username), new Claim(StampClaim, account.SecurityStamp),
                new Claim(PlexIdClaim, plexUser.Id), new Claim(ClaimTypes.NameIdentifier, "plex:" + plexUser.Id),
                .. plexUser.Email is { Length: > 0 } email ? [new Claim(PlexEmailClaim, email)] : Array.Empty<Claim>(),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme));
}

/// <summary>
/// Slows down password guessing: after <see cref="MaxFailures"/> wrong passwords from one address within
/// <see cref="Window"/>, that address waits out <see cref="Window"/> before it can try again.
/// </summary>
public sealed class LoginThrottle(TimeProvider clock)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new();

    /// <summary>How long the address must wait, or null if it may try now.</summary>
    public TimeSpan? RetryAfter(string address)
    {
        if (!_failures.TryGetValue(address, out var times)) return null;
        lock (times)
        {
            var now = clock.GetUtcNow();
            times.RemoveAll(t => now - t >= Window);
            if (times.Count < MaxFailures) return null;
            return times[^MaxFailures] + Window - now;
        }
    }

    public void Failed(string address)
    {
        var times = _failures.GetOrAdd(address, _ => []);
        lock (times) times.Add(clock.GetUtcNow());
    }

    public void Succeeded(string address) => _failures.TryRemove(address, out _);

    public static string AddressOf(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
