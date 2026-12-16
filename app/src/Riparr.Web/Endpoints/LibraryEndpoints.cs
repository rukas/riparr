using Microsoft.AspNetCore.Mvc;
using Riparr.Core.Abstractions;
using Riparr.Core.Releases;
using Riparr.Web.Auth;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Images for the library search and the release editor: cover photos Riparr stores
/// (<c>/covers/{releaseId}/front.jpg</c>, the address <see cref="CoverUrls.Local"/> writes) and Plex posters,
/// fetched through Riparr so the Plex token never reaches the browser. Addressed by id only - no paths come from
/// the client.
/// </summary>
public static class LibraryEndpoints
{
    public static void MapLibraryEndpoints(this WebApplication app)
    {
        // A cover's address changes (?v=) whenever a new photo is saved, so it can be cached hard. Home Assistant
        // can't sign in: the status API hands it a signed link (StatusSnapshotService).
        app.MapGet("/covers/{releaseId:guid}/{file}", (Guid releaseId, string file, ICoverStore covers, HttpContext http) =>
            {
                CoverSide? side = file.ToLowerInvariant() switch
                {
                    "front.jpg" => CoverSide.Front,
                    "back.jpg" => CoverSide.Back,
                    _ => null,
                };
                if (side is null || covers.GetPath(releaseId, side.Value) is not { } path) return Results.NotFound();
                http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
                return Results.File(path, "image/jpeg");
            })
            .WithMetadata(new SkipStatusCodePagesAttribute())
            .RequireAuthorization(RiparrAuth.SignedLinkPolicy);

        app.MapGet("/api/plex/thumb/{ratingKey}", async (string ratingKey, IPlexClient plex, HttpContext http, CancellationToken ct) =>
            {
                if (!ratingKey.All(char.IsAsciiDigit) || await plex.GetThumbAsync(ratingKey, ct) is not { } image)
                    return Results.NotFound();
                http.Response.Headers.CacheControl = "private, max-age=86400";
                return Results.File(image.Bytes, image.ContentType);
            })
            .WithMetadata(new SkipStatusCodePagesAttribute());
    }
}
