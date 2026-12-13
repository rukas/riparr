using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace Riparr.Web.Endpoints;

/// <summary>
/// Hands out the Riparr browser extension that ships with this build (the repo's <c>extension</c> folder, copied
/// next to the app), as a zip to unpack and load with "Load unpacked". The zip also carries
/// <c>riparr-server.json</c> with the address it was downloaded from, so the extension's popup starts with its
/// Riparr URL filled in.
/// </summary>
public static class ExtensionEndpoints
{
    public const string DownloadPath = "/downloads/riparr-extension.zip";

    /// <summary>The folder the zip is made from: the extension copied into the app's output at build time.</summary>
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "extension");

    /// <summary>Whether this build has the extension to hand out (a build made without it shows no download link).</summary>
    public static bool IsAvailable => File.Exists(Path.Combine(Folder, "manifest.json"));

    /// <summary>The zip's file name, carrying the Riparr version it came with.</summary>
    public static string FileName => $"riparr-extension-{AppVersion.Current}.zip";

    public static void MapExtensionEndpoints(this WebApplication app)
    {
        app.MapGet(DownloadPath, (HttpRequest request) =>
        {
            if (!IsAvailable) return Results.NotFound("This copy of Riparr was built without the browser extension.");
            var serverUrl = $"{request.Scheme}://{request.Host}{request.PathBase}";
            return Results.File(Package(Folder, serverUrl), "application/zip", FileName);
        }).WithMetadata(new SkipStatusCodePagesAttribute());
    }

    /// <summary>Zip <paramref name="folder"/> under a top-level <c>riparr-extension/</c> folder (so unpacking makes
    /// one folder to point the browser at), plus <c>riparr-server.json</c> naming <paramref name="serverUrl"/>.</summary>
    public static byte[] Package(string folder, string serverUrl)
    {
        const string root = "riparr-extension/";
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
                if (relative == "riparr-server.json") continue;
                zip.CreateEntryFromFile(path, root + relative, CompressionLevel.Optimal);
            }

            var server = zip.CreateEntry(root + "riparr-server.json", CompressionLevel.Optimal);
            using var writer = server.Open();
            JsonSerializer.Serialize(writer, new { riparrUrl = serverUrl });
        }
        return buffer.ToArray();
    }
}
