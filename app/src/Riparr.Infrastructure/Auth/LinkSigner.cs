using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Riparr.Infrastructure.Auth;

/// <summary>
/// Signed links for clients that can't sign in: VLC playing a rip (<c>/api/media/…</c>) and Home Assistant
/// showing a cover (<c>/covers/…</c>). A link carries <c>sig</c> (and <c>exp</c>, when it expires) in its query;
/// the signature covers the path and the expiry, so it opens that one file and nothing else.
/// <para>The key is the account's security stamp: changing the password, or removing the account, makes every
/// link handed out before it stop working. With no account there's nothing to sign with, and nothing needs a
/// signature (sign-in can't be on), so links go out as they are.</para>
/// </summary>
public sealed class LinkSigner(SqliteAccountStore accounts, TimeProvider clock)
{
    public const string SignatureParameter = "sig";
    public const string ExpiresParameter = "exp";

    /// <summary>How long a link to a rip lasts: long enough for a playlist kept in VLC's recent list.</summary>
    public static readonly TimeSpan MediaLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// <paramref name="url"/> (a path, relative or rooted, with or without a query) with a signature added.
    /// <paramref name="lifetime"/> null: the link lasts until the password changes, and signing the same path
    /// twice gives the same link (so a cover's address doesn't change on every status update).
    /// </summary>
    public string Sign(string url, TimeSpan? lifetime = null)
    {
        if (accounts.Get() is not { } account) return url;
        var queryAt = url.IndexOf('?');
        var path = queryAt < 0 ? url : url[..queryAt];
        long? expires = lifetime is { } life ? clock.GetUtcNow().Add(life).ToUnixTimeSeconds() : null;
        var signature = Signature(account.SecurityStamp, Rooted(path), expires);

        var builder = new StringBuilder(url);
        builder.Append(queryAt < 0 ? '?' : '&');
        if (expires is { } exp)
            builder.Append(ExpiresParameter).Append('=').Append(exp.ToString(CultureInfo.InvariantCulture)).Append('&');
        builder.Append(SignatureParameter).Append('=').Append(signature);
        return builder.ToString();
    }

    /// <summary>Whether <paramref name="signature"/> (and <paramref name="expires"/>) open <paramref name="path"/>
    /// now. False with no account, for an expired link, and for a link signed before the password changed.</summary>
    public bool Verify(string path, string? signature, string? expires)
    {
        if (string.IsNullOrEmpty(signature) || accounts.Get() is not { } account) return false;
        long? exp = null;
        if (!string.IsNullOrEmpty(expires))
        {
            if (!long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
            if (clock.GetUtcNow().ToUnixTimeSeconds() > seconds) return false;
            exp = seconds;
        }
        var expected = Signature(account.SecurityStamp, Rooted(path), exp);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature));
    }

    private static string Rooted(string path) => "/" + path.TrimStart('/');

    private static string Signature(string stamp, string path, long? expires)
    {
        var message = Encoding.UTF8.GetBytes($"riparr-link\n{path}\n{expires?.ToString(CultureInfo.InvariantCulture)}");
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(stamp), message);
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
