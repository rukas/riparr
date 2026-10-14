using System.Text;
using Microsoft.AspNetCore.Mvc;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;
using Riparr.Infrastructure.Evidence;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Serves completed rips over HTTP so VLC (on this machine or elsewhere on the LAN) can play them.
/// Titles are addressed by release id + disc number + title index — the client never supplies a
/// file path, so there is no traversal surface.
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
                var path = await ResolveOutputPathAsync(store, releaseId, disc, title, ct);
                return path is null
                    ? Results.NotFound()
                    : Results.File(path, "video/x-matroska", enableRangeProcessing: true);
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
            async (Guid releaseId, int disc, int title, HttpRequest request, IReleaseStore store, CancellationToken ct) =>
            {
                var path = await ResolveOutputPathAsync(store, releaseId, disc, title, ct);
                if (path is null) return Results.NotFound();

                var fileName = Path.GetFileName(path);
                var streamUrl = $"{request.Scheme}://{request.Host}/api/media/{releaseId}/{disc}/{title}";
                var display = fileName.Replace("\r", string.Empty).Replace("\n", string.Empty);
                var m3u = $"#EXTM3U\n#EXTINF:-1,{display}\n{streamUrl}\n";
                return Results.File(
                    Encoding.UTF8.GetBytes(m3u),
                    "audio/x-mpegurl",
                    fileDownloadName: Path.ChangeExtension(fileName, ".m3u"));
            });
    }

    private static async Task<string?> ResolveOutputPathAsync(
        IReleaseStore store, Guid releaseId, int discNumber, int titleIndex, CancellationToken ct)
    {
        var release = await store.GetAsync(releaseId, ct);
        var title = release?.Discs.FirstOrDefault(d => d.DiscNumber == discNumber)
            ?.Titles.FirstOrDefault(t => t.Index == titleIndex);
        return title is { RipStatus: RipJobStatus.Completed, OutputPath: { Length: > 0 } path } && File.Exists(path)
            ? path
            : null;
    }
}
