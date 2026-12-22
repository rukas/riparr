using System.Security.Cryptography;

namespace Riparr.Web.Auth;

/// <summary>
/// The sign-ins that were signed out. A cookie is good until it runs out and an open page asks for it only once, so
/// signing out has to be remembered: each sign-in carries an id (<see cref="AccountService.SessionClaim"/>), and an
/// ended one no longer counts, in any tab. Kept in memory: a restart closes every open page anyway.
/// </summary>
public sealed class SignInSessions(TimeProvider clock)
{
    /// <summary>How long a sign-in lasts unused, so how long an ended one has to be remembered.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly Dictionary<string, DateTimeOffset> _ended = [];
    private readonly Lock _gate = new();

    /// <summary>Raised after a sign-in ends.</summary>
    public event Action? Changed;

    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public void End(string session)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var old in _ended.Where(e => now - e.Value > Lifetime).Select(e => e.Key).ToList()) _ended.Remove(old);
            _ended[session] = now;
        }
        Changed?.Invoke();
    }

    public bool HasEnded(string session)
    {
        lock (_gate) return _ended.ContainsKey(session);
    }
}
