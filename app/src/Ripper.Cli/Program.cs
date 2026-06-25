using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;
using Ripper.Infrastructure;
using Ripper.Infrastructure.Services;

// Minimal headless harness over the real Ripper services (no web UI), for exercising scans and
// release lookups against real hardware / network.
//   Ripper.Cli scan [driveIndex]
//   Ripper.Cli resolve <UPC>
//   Ripper.Cli mvp <UPC> [driveIndex]   (full scan->resolve->map pipeline, as the UI uses it)

var services = new ServiceCollection();
services.AddSingleton<IOptions<RipperOptions>>(Options.Create(new RipperOptions()));
services.AddRipperInfrastructure();
using var provider = services.BuildServiceProvider();

var command = args.Length > 0 ? args[0].ToLowerInvariant() : "scan";
var driveIndex = args.Length > 1 && int.TryParse(args[1], out var di) ? di : 0;

switch (command)
{
    case "scan":
        await ScanAsync(provider, driveIndex);
        break;
    case "resolve":
        await ResolveAsync(provider, args.Length > 1 ? args[1] : "");
        break;
    case "mvp":
        await MvpAsync(provider, args.Length > 1 ? args[1] : "", args.Length > 2 && int.TryParse(args[2], out var mi) ? mi : 0);
        break;
    default:
        Console.WriteLine($"Unknown command '{command}'. Try: scan [driveIndex] | resolve <UPC> | mvp <UPC> [driveIndex]");
        break;
}

static async Task ScanAsync(IServiceProvider provider, int driveIndex)
{
    var drives = provider.GetRequiredService<IDriveService>();
    var makeMkv = provider.GetRequiredService<IMakeMkvClient>();

    Console.WriteLine($"MakeMKV available: {await makeMkv.IsAvailableAsync()}");

    var list = await drives.ListDrivesAsync();
    Console.WriteLine($"Drives ({list.Count}):");
    foreach (var d in list) Console.WriteLine($"  [{d.Index}] {d.Name}  {d.Description}");
    if (list.Count == 0) { Console.WriteLine("No drives available — nothing to scan."); return; }

    Console.WriteLine($"Scanning disc:{driveIndex} (this can take a moment)...");
    var result = await makeMkv.ScanDiscAsync(driveIndex, 20);
    var info = result.DiscInfo;
    Console.WriteLine($"Disc name: '{info.Name}'  Titles: {info.Titles.Count}  Messages: {info.Errors.Count}");
    foreach (var t in info.Titles)
        Console.WriteLine($"  Title {t.Index}: {t.Duration}  {t.DisplaySize}  src={t.SourceFile}");
}

static async Task ResolveAsync(IServiceProvider provider, string upc)
{
    if (string.IsNullOrWhiteSpace(upc)) { Console.WriteLine("Usage: resolve <UPC>"); return; }

    var resolver = provider.GetRequiredService<ReleaseResolver>();
    Console.WriteLine($"Resolving UPC {upc} ...");

    var release = await resolver.ResolveAsync(upc, new DiscInfo(), driveIndex: 0);
    if (release is null) { Console.WriteLine("No release found."); return; }

    Console.WriteLine($"Source:     {release.Source}");
    Console.WriteLine($"Media:      {release.MediaItem?.Title} ({release.MediaItem?.Year})  type={release.MediaItem?.Type}");
    Console.WriteLine($"Release:    {release.Release?.FullTitle}");
    Console.WriteLine($"Cover:      {release.ImageUrl}");
    var discs = release.Release?.Discs ?? [];
    Console.WriteLine($"Discs:      {discs.Count}");
    foreach (var d in discs)
        Console.WriteLine($"  Disc {d.Index} '{d.Name}' [{d.Format}] — {d.Titles.Count} catalogued titles");
}

static async Task MvpAsync(IServiceProvider provider, string upc, int driveIndex)
{
    if (string.IsNullOrWhiteSpace(upc)) { Console.WriteLine("Usage: mvp <UPC> [driveIndex]"); return; }

    var scanner = provider.GetRequiredService<ScanService>();
    Console.WriteLine($"Scanning disc:{driveIndex} with UPC {upc} (full pipeline)...");

    var r = await scanner.ScanAsync(driveIndex, upc);
    Console.WriteLine($"Resolved:   {r.MediaTitle} ({r.Year})  [source={r.Source}]  matchedDisc={r.MatchedDiscIndex}");
    Console.WriteLine($"Release:    {r.ReleaseFullTitle}");
    Console.WriteLine($"Titles ({r.Titles.Count}):  keep* = suggested");
    foreach (var t in r.Titles)
    {
        var keep = t.SuggestedKeep ? "keep*" : "skip ";
        var name = t.ResolvedName ?? $"— unmapped ({t.SourceFile}) —";
        Console.WriteLine($"  [{keep}] {t.LocalIndex,2}  {t.Duration,-9} {t.DisplaySize,-9} {name}  ({t.ItemType}/{t.MatchTier})");
    }
}
