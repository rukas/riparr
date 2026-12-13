using System.Text.Json;
using System.Text.RegularExpressions;

namespace Riparr.Tests;

// Installing Riparr as an app (manifest.webmanifest + sw.js). A browser quietly stops offering to install when
// an icon is missing, and the service worker fails to install when a file it precaches is missing, so check that
// every file they name ships in wwwroot.
public class PwaManifestTests
{
    private static readonly string WebRoot = FindWebRoot();

    private static string FindWebRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Riparr.Web", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Riparr.Web/wwwroot not found above " + AppContext.BaseDirectory);
    }

    private static JsonElement Manifest() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(WebRoot, "manifest.webmanifest"))).RootElement;

    [Fact]
    public void Every_file_the_manifest_names_exists()
    {
        var manifest = Manifest();
        var sources = manifest.GetProperty("icons").EnumerateArray().Select(i => i.GetProperty("src").GetString()!)
            .Concat(manifest.GetProperty("shortcuts").EnumerateArray()
                .SelectMany(s => s.GetProperty("icons").EnumerateArray())
                .Select(i => i.GetProperty("src").GetString()!))
            .Distinct();

        Assert.All(sources, src => Assert.True(File.Exists(Path.Combine(WebRoot, src)), $"missing {src}"));
    }

    [Fact]
    public void Manifest_has_the_icons_browsers_require_to_install()
    {
        var icons = Manifest().GetProperty("icons").EnumerateArray().ToList();
        bool Has(string sizes, string purpose) => icons.Any(i =>
            i.GetProperty("sizes").GetString() == sizes
            && i.GetProperty("type").GetString() == "image/png"
            && i.GetProperty("purpose").GetString() == purpose);

        Assert.True(Has("192x192", "any"));
        Assert.True(Has("512x512", "any"));
        Assert.True(Has("512x512", "maskable"));
    }

    [Fact]
    public void Every_file_the_service_worker_precaches_exists()
    {
        var script = File.ReadAllText(Path.Combine(WebRoot, "sw.js"));
        var offline = Regex.Match(script, @"const OFFLINE_URL = '([^']+)'").Groups[1].Value;
        var list = Regex.Match(script, @"const PRECACHE = \[([^\]]*)\]").Groups[1].Value;
        var files = Regex.Matches(list, "'([^']+)'").Select(m => m.Groups[1].Value).Append(offline).ToList();

        Assert.Contains("OFFLINE_URL", list);
        Assert.Contains("icons/icon-192.png", files); // the offline page's icon
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(WebRoot, f)), $"missing {f}"));
    }
}
