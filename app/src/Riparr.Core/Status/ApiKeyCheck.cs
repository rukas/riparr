using System.Security.Cryptography;
using System.Text;

namespace Riparr.Core.Status;

public enum ApiAccess
{
    /// <summary>No key is configured: the API is off (answer 404).</summary>
    Disabled,

    /// <summary>A key is configured and the request's is missing or wrong (answer 401).</summary>
    Denied,

    Allowed,
}

/// <summary>The status API's shared-secret check.</summary>
public static class ApiKeyCheck
{
    public const string HeaderName = "X-Api-Key";

    public static ApiAccess Check(string? configured, string? presented)
    {
        if (string.IsNullOrWhiteSpace(configured)) return ApiAccess.Disabled;
        if (string.IsNullOrEmpty(presented)) return ApiAccess.Denied;
        // Constant-time, so the response time doesn't leak how much of the key matched.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(configured.Trim()), Encoding.UTF8.GetBytes(presented.Trim()))
            ? ApiAccess.Allowed
            : ApiAccess.Denied;
    }

    /// <summary>A new random key: 32 bytes, URL-safe base64 (43 characters).</summary>
    public static string Generate() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
