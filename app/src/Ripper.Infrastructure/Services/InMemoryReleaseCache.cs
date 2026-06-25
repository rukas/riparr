using System.Collections.Concurrent;
using Ripper.Core.Abstractions;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Services;

/// <summary>
/// Process-lifetime in-memory <see cref="IReleaseCache"/>. A release is indexed under every key it can
/// be found by — the UPC used to look it up plus the release's own UPC and ASIN — so a later disc of
/// the same set, scanned with the same UPC, gets a cache hit.
/// </summary>
public sealed class InMemoryReleaseCache : IReleaseCache
{
    private readonly ConcurrentDictionary<string, ReleaseResult> _byKey = new();

    public ReleaseResult? Get(string? upc, string? asin = null)
    {
        if (UpcKey(upc) is { } uk && _byKey.TryGetValue(uk, out var byUpc)) return byUpc;
        if (AsinKey(asin) is { } ak && _byKey.TryGetValue(ak, out var byAsin)) return byAsin;
        return null;
    }

    public void Put(string? lookupUpc, ReleaseResult release)
    {
        foreach (var key in new[] { UpcKey(lookupUpc), UpcKey(release.Release?.Upc), AsinKey(release.Release?.Asin) })
        {
            if (key is not null) _byKey[key] = release;
        }
    }

    private static string? UpcKey(string? v) => Norm(v) is { } n ? "upc:" + n : null;
    private static string? AsinKey(string? v) => Norm(v) is { } n ? "asin:" + n.ToUpperInvariant() : null;

    private static string? Norm(string? v)
    {
        var t = v?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }
}
