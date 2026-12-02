using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Mock-mode DiscDB client. When the fixture's <see cref="MockFixture.MatchEnabled"/> is set and it
/// carries a <see cref="MockFixture.DiscDbMatch"/>, a lookup (content-hash / UPC / ASIN) returns the
/// known release whose disc hash or UPC matches (<see cref="MockFixture.MoreMatches"/> included), and
/// otherwise that canned release - so the "matched release" UI appears whether or not the user types a
/// UPC, and the Home page's live UPC check resolves. With matching off every lookup misses, so the
/// resolver waterfall falls through to the disc-label release: the realistic "no DiscDB match" path. A
/// title search always offers a known release.
/// </summary>
public sealed class MockDiscDbClient(MockFixtureProvider fixtures) : IDiscDbClient
{
    public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
        Match(r => r.Release?.Discs.Any(d => string.Equals(d.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase)) == true);

    public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) =>
        Match(r => r.Release?.Upc == upc);

    public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) => Match(_ => false);

    // A search finds a known release even with matching off (as a different pressing would miss its
    // hash), so the "Looks like …" suggestion can be walked through too.
    public Task<IReadOnlyList<ReleaseResult>> SearchByTitleAsync(string title, CancellationToken ct = default)
    {
        var known = Known(fixtures.Fixture);
        var hits = known.Where(r => (r.MediaItem?.Title ?? r.Release?.Title ?? "")
            .Contains(title.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return Task.FromResult<IReadOnlyList<ReleaseResult>>(hits.Count > 0 ? hits : known.Take(1).ToList());
    }

    private Task<ReleaseResult?> Match(Func<ReleaseResult, bool> matches)
    {
        var fixture = fixtures.Fixture;
        if (fixture is not { MatchEnabled: true, DiscDbMatch: not null })
            return Task.FromResult<ReleaseResult?>(null);
        return Task.FromResult<ReleaseResult?>(Known(fixture).FirstOrDefault(matches) ?? fixture.DiscDbMatch);
    }

    private static List<ReleaseResult> Known(MockFixture? fixture) =>
        fixture is null ? [] : [.. new[] { fixture.DiscDbMatch }.OfType<ReleaseResult>(), .. fixture.MoreMatches ?? []];
}
