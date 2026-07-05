using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;
using Riparr.Core.Hashing;
using Riparr.Core.Models;
using Riparr.Infrastructure;
using Riparr.Infrastructure.Jobs;
using Riparr.Infrastructure.Mock;
using Riparr.Infrastructure.Services;

// Minimal headless harness over the real Riparr services (no web UI), for exercising scans and
// release lookups against real hardware / network.
//   Riparr.Cli scan [driveIndex]
//   Riparr.Cli resolve <UPC>
//   Riparr.Cli mvp <UPC> [driveIndex]          (full scan->resolve->map pipeline, as the UI uses it)
//   Riparr.Cli rip <UPC> <titleIndex> [drive]  (scan, then rip one title to ./Output)
//   Riparr.Cli gen-mock [UPC] [driveIndex] [--out path] [--append]
//                                               (capture the inserted disc into a mock fixture JSON)

var services = new ServiceCollection();
// AddOptions wires the full options machinery (IOptions + IOptionsMonitor + IOptionsSnapshot) with
// default RiparrOptions — the infra services resolve IOptionsMonitor since Session 16.
services.AddOptions<RiparrOptions>();
services.AddRiparrInfrastructure();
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
    case "gen-mock":
        await GenMockAsync(provider, args);
        break;
    case "seltest":
        await SelTestAsync(provider,
            driveIndex,
            args.Length > 2 && int.TryParse(args[2], out var stt) ? stt : 0,
            args.Length > 3 ? args[3] : "");
        break;
    default:
        Console.WriteLine($"Unknown command '{command}'. Try: scan [driveIndex] | resolve <UPC> | mvp <UPC> [driveIndex] | rip <UPC> <titleIndex> [drive] | seltest <drive> <titleIndex> <trackCsv> | gen-mock [UPC] [drive] [--out path] [--append]");
        break;
}

static async Task ScanAsync(IServiceProvider provider, int driveIndex)
{
    var drives = provider.GetRequiredService<IDriveService>();
    var makeMkv = provider.GetRequiredService<IMakeMkvClient>();
    var trackOptions = provider.GetRequiredService<IOptions<RiparrOptions>>().Value.Tracks;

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
    {
        Console.WriteLine($"  Title {t.Index}: {t.Duration}  {t.DisplaySize}  src={t.SourceFile}  tracks={t.Tracks.Count}");
        foreach (var tr in t.Tracks)
        {
            var marks = new List<string>();
            if (tr.IsCommentary) marks.Add("commentary");
            if (tr.IsDescriptiveAudio) marks.Add("descriptive");
            if (tr.Type == TrackType.Audio && tr.IsDerivedStream) marks.Add("core");
            if (tr.IsForcedSubtitle) marks.Add("forced");
            var suffix = marks.Count > 0 ? " (" + string.Join(",", marks) + ")" : "";
            var disp = !string.IsNullOrWhiteSpace(tr.TreeInfo)
                ? tr.TreeInfo
                : $"{tr.CodecShort} {tr.ChannelLayout} {tr.LangCode}".Trim();
            Console.WriteLine($"      [{tr.Index}] {tr.Type,-9} {disp}{suffix}");
        }
        if (t.Tracks.Count > 0)
        {
            // Show what the current Track-selection defaults would seed + the exact MakeMKV rule.
            var sel = Riparr.Core.Tracks.TrackSelector.SelectDefault(t.Tracks, trackOptions);
            var rule = Riparr.Core.Tracks.SelectionStringBuilder.Build(t.Tracks, sel.AudioLanguages, sel.SubtitleLanguages);
            Console.WriteLine($"      default-keep langs:  audio=[{string.Join(",", sel.AudioLanguages.OrderBy(x => x))}]  subs=[{string.Join(",", sel.SubtitleLanguages.OrderBy(x => x))}]");
            Console.WriteLine($"      selection string:    {rule}");
        }
    }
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
    var output = provider.GetRequiredService<IOptions<RiparrOptions>>().Value.Output;

    Console.WriteLine($"Scanning disc:{driveIndex} with UPC {upc} ...");
    var scan = await scanner.ScanAsync(driveIndex, upc);
    Console.WriteLine($"Resolved: {scan.MediaTitle} ({scan.Year}) [{scan.Source}]");

    // Same routing as the web app: unmatched → identify staging; matched → movie/TV library root.
    var outputRoot = Path.GetFullPath(!scan.Identified
        ? output.IdentifyPath
        : scan.MediaType is "TV" or "Series" ? output.SeriesPath : output.MoviesPath);
    if (scan.Identified && !Directory.Exists(outputRoot))
    {
        Console.WriteLine($"Library folder not found: {outputRoot} — create it first (library roots are never auto-created).");
        return;
    }

    var job = RipJobFactory.Create(scan, driveIndex, [titleIndex], outputRoot,
        context: new RipJobContext(Identified: scan.Identified, IdentifyMode: !scan.Identified));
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

// Rip one title keeping only an explicit set of track indexes, applying the exact MakeMKV selection
// string the app would generate — for verifying end-to-end (against real MakeMKV) that the rule keeps
// precisely those tracks. Writes to a temp dir; probe the output (e.g. ffprobe) to confirm.
static async Task SelTestAsync(IServiceProvider provider, int driveIndex, int titleIndex, string trackCsv)
{
    var makeMkv = provider.GetRequiredService<IMakeMkvClient>();
    var minLen = provider.GetRequiredService<IOptions<RiparrOptions>>().Value.MakeMkv.MinLengthSeconds;

    var scan = await makeMkv.ScanDiscAsync(driveIndex, minLen);
    var title = scan.DiscInfo.Titles.FirstOrDefault(t => t.Index == titleIndex);
    if (title is null) { Console.WriteLine($"Title {titleIndex} not found."); return; }

    Console.WriteLine($"Title {titleIndex}: {title.Tracks.Count} tracks");
    string? rule;
    // A literal rule (contains ':' or '(') is used verbatim — for diagnosing MakeMKV's grammar; otherwise
    // the arg is a comma-separated list of audio+subtitle languages compiled through SelectionStringBuilder
    // (the app's real path), e.g. "eng" or "eng,jpn".
    if (trackCsv.Contains(':') || trackCsv.Contains('('))
    {
        rule = trackCsv;
        Console.WriteLine($"Literal rule:    {rule}");
    }
    else
    {
        var langs = trackCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant()).ToHashSet();
        rule = Riparr.Core.Tracks.SelectionStringBuilder.Build(title.Tracks, langs, langs);
        Console.WriteLine($"Languages:       [{string.Join(",", langs)}] (audio + subtitles)");
        Console.WriteLine($"Selection rule:  {rule}");
    }

    var outDir = Path.Combine(Path.GetTempPath(), "riparr-seltest");
    Directory.CreateDirectory(outDir);
    foreach (var f in Directory.GetFiles(outDir, "*.mkv")) File.Delete(f);

    Console.WriteLine($"Ripping title {titleIndex} -> {outDir} (applying rule via MakeMKV)...");
    await foreach (var p in makeMkv.RipTitleAsync(driveIndex, titleIndex, outDir, minLen, rule))
        Console.Write($"\r  {p.CurrentOp}  {p.CurrentTitlePercent}%      ");
    Console.WriteLine();

    var mkv = new DirectoryInfo(outDir).GetFiles("*.mkv").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
    Console.WriteLine(mkv is null ? "No output .mkv produced." : $"Output: {mkv.FullName}  ({mkv.Length:n0} bytes)");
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

// Capture the inserted disc into a mock fixture JSON (drives + titles + structure + the resolved
// DiscDB release). Run once per disc; pass --append with the same UPC to add further discs of a set.
static async Task GenMockAsync(IServiceProvider provider, string[] args)
{
    // Parse: gen-mock [UPC] [driveIndex] [--out path] [--append]
    var append = args.Contains("--append");
    string? outPath = null;
    string? upc = null;
    var driveIndex = 0;
    var sawDrive = false;
    for (var i = 1; i < args.Length; i++)
    {
        var a = args[i];
        if (a == "--append") continue;
        if (a == "--out") { outPath = i + 1 < args.Length ? args[++i] : null; continue; }
        if (int.TryParse(a, out var di) && !sawDrive) { driveIndex = di; sawDrive = true; continue; }
        upc ??= a;
    }

    var drives = provider.GetRequiredService<IDriveService>();
    var makeMkv = provider.GetRequiredService<IMakeMkvClient>();
    var resolver = provider.GetRequiredService<ReleaseResolver>();
    var options = provider.GetRequiredService<IOptions<RiparrOptions>>().Value;
    var minLength = options.MakeMkv.MinLengthSeconds;
    // Resolve to an absolute path so the "Wrote ..." line is unambiguous regardless of where the
    // command was run from. NOTE: the Web app reads its fixture from its OWN project data dir
    // (app/src/Riparr.Web/data/), so point --out there to have the UI pick this up.
    outPath = Path.GetFullPath(outPath ?? Path.Combine(options.DataPath, "mock-disc.json"));

    if (!await makeMkv.IsAvailableAsync())
    {
        Console.WriteLine("MakeMKV is not available — cannot capture a fixture.");
        return;
    }

    // Read structure -> content hash, then the real MakeMKV scan.
    var structure = await drives.ReadDiscStructureAsync(driveIndex);
    var contentHash = structure is not null ? DiscContentHasher.ComputeHash(structure.Files) : "";
    Console.WriteLine($"Scanning disc:{driveIndex} (real MakeMKV — this can take a moment)...");
    var scan = await makeMkv.ScanDiscAsync(driveIndex, minLength);
    var discInfo = scan.DiscInfo;
    discInfo.ContentHash = contentHash;
    Console.WriteLine($"Disc '{discInfo.Name}'  titles={discInfo.Titles.Count}  hash={(contentHash.Length > 0 ? contentHash[..8] + "…" : "(none)")}");

    // Resolve the release (only if a UPC was supplied).
    ReleaseResult? release = null;
    if (!string.IsNullOrWhiteSpace(upc))
    {
        Console.WriteLine($"Resolving UPC {upc} ...");
        release = await resolver.ResolveAsync(upc, discInfo, driveIndex);
        Console.WriteLine(release is null ? "  no release found." : $"  {release.MediaItem?.Title} [{release.Source}]");
    }

    // Load existing fixture when appending; otherwise start fresh.
    MockFixture fixture;
    if (append && File.Exists(outPath))
    {
        var existing = JsonSerializer.Deserialize<MockFixture>(await File.ReadAllTextAsync(outPath), MockFixtureProvider.JsonOptions);
        fixture = existing ?? new MockFixture([]);
    }
    else
    {
        fixture = new MockFixture([]);
    }

    var newDriveIndex = fixture.Drives.Count;
    var drive = MockFixtureBuilder.BuildDrive(
        newDriveIndex, $"{(char)('E' + newDriveIndex)}:", $"Captured disc {newDriveIndex + 1}",
        discInfo, structure?.Files, scan.RawOutput);
    fixture.Drives.Add(drive);

    // Prefer the existing fixture's release when appending (keeps earlier discs' stamped hashes);
    // otherwise use the freshly resolved one. Stamp this disc's hash onto its DiscDB disc.
    var matchRelease = append && fixture.DiscDbMatch is not null ? fixture.DiscDbMatch : release;
    MockFixtureBuilder.StampContentHash(matchRelease, newDriveIndex, contentHash);

    var finalFixture = fixture with
    {
        DiscDbMatch = matchRelease,
        MatchEnabled = matchRelease is { Source: ReleaseSource.DiscDb },
    };

    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
    await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(finalFixture, MockFixtureProvider.JsonOptions));
    Console.WriteLine($"Wrote {finalFixture.Drives.Count} drive(s) to {outPath}  (matchEnabled={finalFixture.MatchEnabled})");
}
