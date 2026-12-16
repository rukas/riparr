using System.Text;
using Microsoft.AspNetCore.Mvc;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Auth;
using Riparr.Infrastructure.Evidence;
using Riparr.Web.Auth;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Serves completed rips over HTTP so VLC (on this machine or elsewhere on the LAN) can play them.
/// Titles are addressed by release id + disc number + title index - the client never supplies a
/// file path, so there is no traversal surface. VLC can't sign in, so with sign-in on the streams also take a
/// signed link (<see cref="LinkSigner"/>), which the playlist and the copy button hand out.
/// </summary>
public static class MediaEndpoints
{
    public static void MapMediaEndpoints(this WebApplication app)
    {
        // Skip UseStatusCodePagesWithReExecute: an API 404 must stay a plain 404 for VLC and the
        // playlist download, not get rewritten into the Blazor Not Found HTML page.
        var media = app.MapGroup("/api/media").WithMetadata(new SkipStatusCodePagesAttribute());

        // Range processing is required: VLC seeks by issuing byte-range requests.
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}",
            async (Guid releaseId, int disc, int title, IReleaseStore store, CancellationToken ct) =>
            {
                var path = await ResolveOutputPathAsync(store, releaseId, disc, title, null, ct);
                return path is null
                    ? Results.NotFound()
                    : Results.File(path, "video/x-matroska", enableRangeProcessing: true);
            })
            .RequireAuthorization(RiparrAuth.SignedLinkPolicy);

        // One episode of a title split into episodes.
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/part/{part:int}",
            async (Guid releaseId, int disc, int title, int part, IReleaseStore store, CancellationToken ct) =>
            {
                var path = await ResolveOutputPathAsync(store, releaseId, disc, title, part, ct);
                return path is null
                    ? Results.NotFound()
                    : Results.File(path, "video/x-matroska", enableRangeProcessing: true);
            })
            .RequireAuthorization(RiparrAuth.SignedLinkPolicy);

        // The contact sheet of one episode of a split title.
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/part/{part:int}/sheet.jpg",
            (Guid releaseId, int disc, int title, int part, ContactSheetService sheets) =>
            {
                var path = sheets.SheetPath(releaseId, disc, title, part);
                return File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
            });

        // The frames either side of a chapter mark proposed as an episode change.
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/mark/{chapter:int}.jpg",
            (Guid releaseId, int disc, int title, int chapter, EpisodeSplitService splits) =>
            {
                var path = splits.MarkSheetPath(releaseId, disc, title, chapter);
                return File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
            });

        // A title's contact sheet (identify rips), from the evidence store.
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/sheet.jpg",
            (Guid releaseId, int disc, int title, ContactSheetService sheets) =>
            {
                var path = sheets.SheetPath(releaseId, disc, title);
                return File.Exists(path) ? Results.File(path, "image/jpeg") : Results.NotFound();
            });

        // One-click play: the browser downloads the .m3u, the OS opens it in VLC, and VLC streams
        // from the URL above. Built from the request's scheme/host so it matches whatever address
        // the browser used (localhost or LAN IP).
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/playlist.m3u",
            (Guid releaseId, int disc, int title, HttpRequest request, IReleaseStore store, LinkSigner links, CancellationToken ct) =>
                PlaylistAsync(releaseId, disc, title, null, request, store, links, ct));
        media.MapGet("/{releaseId:guid}/{disc:int}/{title:int}/part/{part:int}/playlist.m3u",
            (Guid releaseId, int disc, int title, int part, HttpRequest request, IReleaseStore store, LinkSigner links, CancellationToken ct) =>
                PlaylistAsync(releaseId, disc, title, part, request, store, links, ct));
    }

    /// <summary>The address VLC streams a title (or one episode of it) from, relative to the app's base.</summary>
    public static string StreamPath(Guid releaseId, int disc, int title, int? part) =>
        $"api/media/{releaseId}/{disc}/{title}{(part is int p ? $"/part/{p}" : "")}";

    /// <summary><see cref="StreamPath"/>, signed so VLC can play it with sign-in on.</summary>
    public static string SignedStreamPath(LinkSigner links, Guid releaseId, int disc, int title, int? part) =>
        links.Sign(StreamPath(releaseId, disc, title, part), LinkSigner.MediaLifetime);

    private static async Task<IResult> PlaylistAsync(
        Guid releaseId, int disc, int title, int? part, HttpRequest request, IReleaseStore store, LinkSigner links, CancellationToken ct)
    {
        var path = await ResolveOutputPathAsync(store, releaseId, disc, title, part, ct);
        if (path is null) return Results.NotFound();

        var fileName = Path.GetFileName(path);
        var streamUrl = $"{request.Scheme}://{request.Host}/{SignedStreamPath(links, releaseId, disc, title, part)}";
        var display = fileName.Replace("\r", string.Empty).Replace("\n", string.Empty);
        var m3u = $"#EXTM3U\n#EXTINF:-1,{display}\n{streamUrl}\n";
        return Results.File(
            Encoding.UTF8.GetBytes(m3u),
            "audio/x-mpegurl",
            fileDownloadName: Path.ChangeExtension(fileName, ".m3u"));
    }

    private static async Task<string?> ResolveOutputPathAsync(
        IReleaseStore store, Guid releaseId, int discNumber, int titleIndex, int? part, CancellationToken ct)
    {
        var release = await store.GetAsync(releaseId, ct);
        var title = release?.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)
            ?.Titles.FirstOrDefault(t => t.Index == titleIndex);
        if (title is not { RipStatus: RipJobStatus.Completed }) return null;
        var path = part is int number ? title.Parts.FirstOrDefault(p => p.Number == number)?.OutputPath : title.OutputPath;
        return path is { Length: > 0 } && File.Exists(path) ? path : null;
    }
}
