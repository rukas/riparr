using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Mock;

/// <summary>
/// Mock-mode DiscDB client. When the fixture's <see cref="MockFixture.MatchEnabled"/> is set and it
/// carries a <see cref="MockFixture.DiscDbMatch"/>, every lookup (content-hash / UPC / ASIN) returns
/// that canned release — so the "matched release" UI appears whether or not the user types a UPC, and
/// the Home page's live UPC check resolves. Otherwise every lookup misses, so the resolver waterfall
/// falls through to the disc-label release: the realistic "no DiscDB match" path. A title search always
/// offers the canned release.
/// </summary>
public sealed class MockDiscDbClient(MockFixtureProvider fixtures) : IDiscDbClient
{
    public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) => Match();
    public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) => Match();
    public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) => Match();

    // A search finds the canned release even with matching off (as a different pressing would miss its
    // hash), so the "Looks like …" suggestion can be walked through too.
    public Task<IReadOnlyList<ReleaseResult>> SearchByTitleAsync(string title, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ReleaseResult>>(fixtures.Fixture?.DiscDbMatch is { } match ? [match] : []);

    private Task<ReleaseResult?> Match()
    {
        var fixture = fixtures.Fixture;
        var result = fixture is { MatchEnabled: true, DiscDbMatch: not null } ? fixture.DiscDbMatch : null;
        return Task.FromResult(result);
    }
}
