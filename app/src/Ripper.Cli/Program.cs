using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ripper.Core.Abstractions;
using Ripper.Core.Configuration;
using Ripper.Infrastructure;

// Minimal headless harness over the real Ripper services (no web UI), for exercising scans
// against an actual drive. Usage: Ripper.Cli scan [driveIndex]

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
    default:
        Console.WriteLine($"Unknown command '{command}'. Try: scan [driveIndex]");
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
