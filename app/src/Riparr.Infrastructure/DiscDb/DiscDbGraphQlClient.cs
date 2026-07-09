using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Metadata;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.DiscDb;

/// <summary>
/// DiscDB GraphQL client with three lookup entry points: one parameterized <c>GetRelease</c> query
/// reused by content-hash / UPC / ASIN, with filters passed as GraphQL <em>variables</em> (not interpolated).
/// GraphQL returns HTTP 200 even on query errors, so a null/empty result simply reports "not found"
/// and the resolver waterfall keeps degrading (the content-hash tier is known broken server-side).
/// </summary>
public sealed class DiscDbGraphQlClient(HttpClient http, IOptionsMonitor<RiparrOptions> options) : IDiscDbClient
{
    private string ApiUrl => options.CurrentValue.DiscDb.ApiUrl;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // DiscDB returns some numeric fields (e.g. title season/episode) as strings.
        Converters = { new LenientNullableIntConverter(), new LenientNullableLongConverter() },
    };

    public Task<ReleaseResult?> GetByContentHashAsync(string contentHash, CancellationToken ct = default) =>
        QueryAsync(
            mediaWhere: new { releases = new { some = new { discs = new { some = new { contentHash = new { eq = contentHash } } } } } },
            releaseWhere: new { discs = new { some = new { contentHash = new { eq = contentHash } } } },
            ct);

    public Task<ReleaseResult?> GetByUpcAsync(string upc, CancellationToken ct = default) =>
        QueryAsync(
            mediaWhere: new { releases = new { some = new { upc = new { eq = upc } } } },
            releaseWhere: new { upc = new { eq = upc } },
            ct);

    public Task<ReleaseResult?> GetByAsinAsync(string asin, CancellationToken ct = default) =>
        QueryAsync(
            mediaWhere: new { releases = new { some = new { asin = new { eq = asin } } } },
            releaseWhere: new { asin = new { eq = asin } },
            ct);

    private async Task<ReleaseResult?> QueryAsync(object mediaWhere, object releaseWhere, CancellationToken ct)
    {
        var request = new { query = ReleaseQuery, variables = new { mediaWhere, releaseWhere } };

        GraphQlResponse? response;
        try
        {
            using var httpResponse = await http.PostAsJsonAsync(ApiUrl, request, JsonOptions, ct);
            // GraphQL reports query errors in the body (HTTP 200); a transport failure is a genuine miss.
            if (!httpResponse.IsSuccessStatusCode) return null;
            response = await httpResponse.Content.ReadFromJsonAsync<GraphQlResponse>(JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }

        // A box-set release links several media items (one per movie), so keep every node — the
        // release filter guarantees they all share the matched release.
        var mediaItems = response?.Data?.MediaItems?.Nodes?.Where(n => n is not null).Cast<DiscDbMediaItem>().ToList() ?? [];
        var mediaItem = mediaItems.FirstOrDefault();
        if (mediaItem is null) return null;

        var release = mediaItem.Releases.FirstOrDefault();
        if (release is null) return null;

        // Prefer the release-specific cover, fall back to the media item poster.
        var imageRef = !string.IsNullOrEmpty(release.ImageUrl) ? release.ImageUrl : mediaItem.ImageUrl;

        return new ReleaseResult
        {
            Source = ReleaseSource.DiscDb,
            MediaItem = mediaItem,
            MediaItems = mediaItems,
            Release = release,
            ImageUrl = DiscDbImageUrlResolver.Resolve(imageRef),
        };
    }

    // GraphQL response envelope (data + errors). The node shape reuses the Core DiscDb* models.
    private sealed class GraphQlResponse
    {
        public GraphQlData? Data { get; set; }
    }

    private sealed class GraphQlData
    {
        public MediaItemsConnection? MediaItems { get; set; }
    }

    private sealed class MediaItemsConnection
    {
        public List<DiscDbMediaItem?>? Nodes { get; set; }
    }

    // Shared field selection: a media item + its matching release(s), discs, titles and tracks.
    // Mirrors DiscDB's own GetDiscDetailByContentHash selection (includes imageUrl for cover art).
    private const string ReleaseQuery = """
        query GetRelease($mediaWhere: MediaItemFilterInput!, $releaseWhere: ReleaseFilterInput!) {
          mediaItems(first: 10, where: $mediaWhere) {
            nodes {
              id
              title
              year
              type
              plot
              imageUrl
              externalids {
                tmdb
              }
              releases(where: $releaseWhere) {
                id
                slug
                title
                asin
                upc
                regionCode
                locale
                year
                releaseDate
                type
                fullTitle
                imageUrl
                backImageUrl
                boxset {
                  id
                  title
                  slug
                  type
                }
                discs(order: { index: ASC }) {
                  id
                  index
                  slug
                  name
                  format
                  contentHash
                  titles(order: { index: ASC }) {
                    id
                    index
                    comment
                    sourceFile
                    segmentMap
                    duration
                    size
                    displaySize
                    description
                    itemType
                    season
                    episode
                    hasItem
                    item {
                      title
                      type
                      description
                      season
                      episode
                    }
                    tracks {
                      index
                      name
                      type
                      resolution
                      aspectRatio
                      audioType
                      languageCode
                      language
                      description
                    }
                  }
                }
              }
            }
          }
        }
        """;
}
