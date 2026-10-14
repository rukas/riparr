using System.Text.Json;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.MakeMkv;

namespace Riparr.Eval;

/// <summary>
/// Saves a disc's raw inputs as a fixture folder, so later runs (and unit tests) don't need the disc:
/// MakeMKV robot output at minlength 0 and 20, the disc's file list (path + size, for the content hash),
/// and the hints read from its filesystem. Drive serials are scrubbed from the robot output.
/// </summary>
public static class CaptureCommand
{
    public static async Task<int> RunAsync(Args args)
    {
        var drive = args.Int("drive") ?? throw new ArgumentException("--drive is required.");
        var outDir = Directory.CreateDirectory(args.Require("out")).FullName;
        var options = new StaticOptions(Common.Options(args, outDir));
        var makeMkv = new MakeMkvCliClient(options);

        foreach (var minLength in new[] { 20, 0 })
        {
            Console.WriteLine($"Scanning disc:{drive} with --minlength={minLength}…");
            var scan = await makeMkv.ScanDiscAsync(drive, minLength);
            await File.WriteAllTextAsync(Path.Combine(outDir, $"robot.min{minLength}.txt"), Scrub(scan.RawOutput));
            Console.WriteLine($"  {scan.DiscInfo.Titles.Count} titles ({scan.DiscInfo.Name})");
        }

        if (args.Get("root") is { } root)
        {
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Size: new FileInfo(f).Length))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(f => $"{f.Path}\t{f.Size}");
            await File.WriteAllLinesAsync(Path.Combine(outDir, "files.tsv"), files);

            var structure = DiscStructureReader.ReadFromRoot(root);
            await File.WriteAllTextAsync(Path.Combine(outDir, "hints.json"), JsonSerializer.Serialize(structure?.Hints, Common.Json));
            Console.WriteLine($"  {structure?.MediaType} structure, hints: {(structure?.Hints is null ? "none" : "saved")}");
        }

        Console.WriteLine($"Fixture written to {outDir}");
        return 0;
    }

    // Drive model/serial strings identify hardware, not the disc; replace them.
    private static string Scrub(string robot) => string.Join('\n', robot.Split('\n').Select(line =>
        line.StartsWith("DRV:", StringComparison.Ordinal) ? System.Text.RegularExpressions.Regex.Replace(line, "\"[^\"]*\",", "\"DRIVE\",", default, TimeSpan.FromSeconds(1)) : line));
}
