using System.Net;
using System.Net.Sockets;

namespace Riparr.Web.Auth;

/// <summary>
/// Slows down password guessing: after <see cref="MaxFailures"/> wrong passwords from one address within
/// <see cref="Window"/>, that address waits out <see cref="Window"/> before it can try again. Every try is counted
/// before its password is checked, so guesses sent all at once count like guesses sent one by one.
/// </summary>
public sealed class LoginThrottle(TimeProvider clock)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, List<DateTimeOffset>> _tries = [];
    private readonly Lock _gate = new();
    private DateTimeOffset _pruned = clock.GetUtcNow();

    /// <summary>Addresses being counted.</summary>
    internal int Tracked { get { lock (_gate) return _tries.Count; } }

    /// <summary>
    /// Start a try. Null: go ahead and check the password, then say if it was right (<see cref="Succeeded"/>);
    /// otherwise it counts as wrong. A time: too many wrong ones, so don't check it, and say how long to wait.
    /// </summary>
    public TimeSpan? Try(string address)
    {
        lock (_gate)
        {
            Prune();
            if (RetryAfter(address) is { } wait) return wait;
            if (!_tries.TryGetValue(address, out var times)) _tries[address] = times = [];
            times.Add(clock.GetUtcNow());
            return null;
        }
    }

    /// <summary>How long the address must wait, or null if it may try now.</summary>
    public TimeSpan? RetryAfter(string address)
    {
        lock (_gate)
        {
            if (!_tries.TryGetValue(address, out var times)) return null;
            var now = clock.GetUtcNow();
            times.RemoveAll(t => now - t >= Window);
            return times.Count < MaxFailures ? null : times[^MaxFailures] + Window - now;
        }
    }

    /// <summary>The password was right: forget the address's wrong ones.</summary>
    public void Succeeded(string address)
    {
        lock (_gate) _tries.Remove(address);
    }

    public static string AddressOf(HttpContext context) => KeyOf(context.Connection.RemoteIpAddress);

    /// <summary>
    /// What an address is counted as: itself, or for IPv6 its /64 network, since one device there can use any
    /// address in it.
    /// </summary>
    public static string KeyOf(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public static string WaitMessage(TimeSpan wait) =>
        $"Too many wrong passwords. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} min.";

    // Once a window, drop the addresses with nothing left to count.
    private void Prune()
    {
        var now = clock.GetUtcNow();
        if (now - _pruned < Window) return;
        _pruned = now;
        foreach (var address in _tries.Where(t => t.Value.TrueForAll(time => now - time >= Window)).Select(t => t.Key).ToList())
            _tries.Remove(address);
    }
}
