using System.IO.Compression;
using System.Text.Json;
using Riparr.Web.Endpoints;

namespace Riparr.Tests;

public class ExtensionPackageTests
{
    [Fact]
    public void ZipsTheExtensionUnderOneFolderWithTheServerAddress()
    {
        var folder = Directory.CreateTempSubdirectory("riparr-ext-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "manifest.json"), "{}");
            Directory.CreateDirectory(Path.Combine(folder, "icons"));
            File.WriteAllBytes(Path.Combine(folder, "icons", "icon-16.png"), [1, 2, 3]);
            // A server file left in the folder is replaced, never shipped twice.
            File.WriteAllText(Path.Combine(folder, "riparr-server.json"), """{"riparrUrl":"http://stale"}""");

            var bytes = ExtensionEndpoints.Package(folder, "http://nas:5193");

            using var zip = new ZipArchive(new MemoryStream(bytes));
            Assert.Equal(
                ["riparr-extension/icons/icon-16.png", "riparr-extension/manifest.json", "riparr-extension/riparr-server.json"],
                zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));

            using var server = zip.GetEntry("riparr-extension/riparr-server.json")!.Open();
            Assert.Equal("http://nas:5193", JsonDocument.Parse(server).RootElement.GetProperty("riparrUrl").GetString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheBuildShipsTheExtensionBesideTheApp()
    {
        // The test project references Riparr.Web, whose build copies the repo's extension folder into the output.
        Assert.True(ExtensionEndpoints.IsAvailable, $"no extension under {ExtensionEndpoints.Folder}");
        Assert.True(File.Exists(Path.Combine(ExtensionEndpoints.Folder, "amazon.js")));
        Assert.True(File.Exists(Path.Combine(ExtensionEndpoints.Folder, "icons", "icon-128.png")));
    }
}
