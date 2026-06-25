using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Core.Models;
using Ripper.Infrastructure;
using Ripper.Infrastructure.Jobs;
using Ripper.Infrastructure.Services;

// Minimal headless harness over the real Ripper services (no web UI), for exercising scans and
// release lookups against real hardware / network.
//   Ripper.Cli scan [driveIndex]
//   Ripper.Cli resolve <UPC>
//   Ripper.Cli mvp <UPC> [driveIndex]          (full scan->resolve->map pipeline, as the UI uses it)
//   Ripper.Cli rip <UPC> <titleIndex> [drive]  (scan, then rip one title to ./Output)

var services = new ServiceCollection();
// AddOptions wires the full options machinery (IOptions + IOptionsMonitor + IOptionsSnapshot) with
// default RipperOptions — the infra services resolve IOptionsMonitor since Session 16.
services.AddOptions<RipperOptions>();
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
    case "rip":
        await RipAsync(provider,
            args.Length > 1 ? args[1] : "",
            args.Length > 2 && int.TryParse(args[2], out var ti) ? ti : -1,
            args.Length > 3 && int.TryParse(args[3], out var rd) ? rd : 0);
        break;
    default:
        Console.WriteLine($"Unknown command '{command}'. Try: scan [driveIndex] | resolve <UPC> | mvp <UPC> [driveIndex] | rip <UPC> <titleIndex> [drive]");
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

static async Task RipAsync(IServiceProvider provider, string upc, int titleIndex, int driveIndex)
{
    if (string.IsNullOrWhiteSpace(upc) || titleIndex < 0) { Console.WriteLine("Usage: rip <UPC> <titleIndex> [drive]"); return; }

    var scanner = provider.GetRequiredService<ScanService>();
    var basePath = Path.GetFullPath(provider.GetRequiredService<IOptions<RipperOptions>>().Value.Output.BasePath);

    Console.WriteLine($"Scanning disc:{driveIndex} with UPC {upc} ...");
    var scan = await scanner.ScanAsync(driveIndex, upc);
    Console.WriteLine($"Resolved: {scan.MediaTitle} ({scan.Year}) [{scan.Source}]");

    var job = RipJobFactory.Create(scan, driveIndex, [titleIndex], basePath);
    var title = job.Titles.FirstOrDefault();
    if (title is null) { Console.WriteLine($"Title {titleIndex} not present in scan."); return; }
    Console.WriteLine($"Ripping title {titleIndex} -> {title.OutputFileName}.mkv");
    Console.WriteLine($"Output dir: {job.OutputDirectory}");

    // Start the hosted worker, enqueue the job, and follow progress to completion.
    var hosted = provider.GetServices<IHostedService>().ToList();
    foreach (var h in hosted) await h.StartAsync(CancellationToken.None);

    provider.GetRequiredService<IRipJobStore>().Add(job);
    await provider.GetRequiredService<IRipJobQueue>().EnqueueAsync(job);

    while (job.Status is RipJobStatus.Queued or RipJobStatus.Running)
    {
        await Task.Delay(500);
        if (job.Progress is { } p)
            Console.Write($"\r  {p.CurrentOp}  title {p.CurrentTitlePercent}%  overall {p.OverallPercent}%      ");
    }
    Console.WriteLine();
    Console.WriteLine($"Job: {job.Status}   Title: {title.Status}   {title.Error}");

    foreach (var h in hosted) await h.StopAsync(CancellationToken.None);

    if (Directory.Exists(job.OutputDirectory))
    {
        Console.WriteLine("Output directory contents:");
        foreach (var f in Directory.GetFiles(job.OutputDirectory))
            Console.WriteLine($"  {Path.GetFileName(f),-50} {new FileInfo(f).Length,12:n0} bytes");
    }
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
