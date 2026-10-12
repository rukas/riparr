using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Riparr.Core.Abstractions;
using Riparr.Core.Evidence;
using Riparr.Core.Hashing;
using Riparr.Core.Identify;
using Riparr.Core.Matching;
using Riparr.Core.Models;
using Riparr.Core.Parsing;
using Riparr.Core.Tracks;
using Riparr.Infrastructure.DiscDb;
using Riparr.Infrastructure.Drives;
using Riparr.Infrastructure.Evidence;
using Riparr.Infrastructure.Identify;
using Riparr.Infrastructure.Tmdb;

namespace Riparr.Eval;

/// <summary>
/// The whole naming pipeline on one disc, exactly as the app runs it, minus the UI and database:
/// robot parse → disc hints → playlist graph → contact sheets + subtitle samples → (optional) AI
/// identify → (optional) comparison with TheDiscDB or a truth file → report.md + report.json.
/// </summary>
public static partial class RunCommand
{
    public static async Task<int> RunAsync(Args args)
    {
        var sw = Stopwatch.StartNew();
        var outDir = Directory.CreateDirectory(args.Require("out")).FullName;
        var sheetsDir = Directory.CreateDirectory(Path.Combine(outDir, "sheets")).FullName;
        var riparr = Common.Options(args, outDir);
        var options = new StaticOptions(riparr);
        var preferred = TrackSelector.ParseLanguages(riparr.Tracks.PreferredAudioLanguages);
        var notes = new List<string>();

        // ---- Inputs ----
        var fixture = args.Get("fixture");
        var robotPath = args.Get("robot") ?? (fixture is null ? null : Path.Combine(fixture, "robot.min20.txt"));
        var disc = robotPath is not null && File.Exists(robotPath) ? MakeMkvRobotParser.Parse(await File.ReadAllTextAsync(robotPath)) : null;
        if (disc is null) notes.Add("No robot output: durations come from the files, and there is no playlist graph or authoring labels.");

        DiscHints? hints = null;
        string? contentHash = null;
        if (args.Get("root") is { } root)
        {
            var structure = DiscStructureReader.ReadFromRoot(root);
            hints = structure?.Hints;
            if (structure is not null) contentHash = DiscContentHasher.ComputeHash(structure.Files);
        }
        else if (fixture is not null)
        {
            var hintsFile = Path.Combine(fixture, "hints.json");
            if (File.Exists(hintsFile)) hints = JsonSerializer.Deserialize<DiscHints>(await File.ReadAllTextAsync(hintsFile), Common.Json);
            var filesTsv = Path.Combine(fixture, "files.tsv");
            if (File.Exists(filesTsv)) contentHash = HashFromListing(await File.ReadAllLinesAsync(filesTsv));
        }

        var rips = args.Get("rips") is { } ripsDir ? MapRips(ripsDir, disc) : [];
        if (rips.Count == 0 && disc is null) throw new ArgumentException("Give --rips and/or --robot (or --fixture).");
        // Contact sheets from an earlier run ("titleNN.jpg"), to re-run the AI once the rips are gone.
        var savedSheets = args.Get("sheets") is { } sheetsArg && Directory.Exists(sheetsArg) ? sheetsArg : null;

        // ---- Deterministic analysis ----
        var roles = disc is null ? new Dictionary<int, TitleRole>() : PlaylistGraph.Classify(disc.Titles, preferred).ToDictionary();
        var frames = new FfmpegFrameExtractor(options, NullLogger<FfmpegFrameExtractor>.Instance);
        using var speech = new WhisperSpeechTranscriber(options, NullLogger<WhisperSpeechTranscriber>.Instance);
        var ffmpeg = await frames.GetVersionAsync();
        if (ffmpeg is null && rips.Count > 0) notes.Add("ffmpeg not found: no contact sheets or subtitle samples.");

        var localByIndex = disc?.Titles.ToDictionary(t => t.Index) ?? [];
        var indices = rips.Keys.Union(disc?.Titles.Select(t => t.Index) ?? []).Order().ToList();
        var sampleSubs = args.Has("subs") || args.Get("type") is "Series"
                         || ReleaseEvidence.LooksEpisodic(indices.Where(i => roles.GetValueOrDefault(i)?.Redundant != true)
                             .Select(i => localByIndex.GetValueOrDefault(i)?.DurationSeconds));

        var titles = new List<TitleReport>();
        var evidence = new List<TitleEvidence>();
        foreach (var index in indices)
        {
            localByIndex.TryGetValue(index, out var lt);
            rips.TryGetValue(index, out var file);
            var role = roles.GetValueOrDefault(index);
            string? menu = hints?.Dvd is { } dvd && int.TryParse(lt?.OriginalTitleId, out var dvdNo) ? dvd.MenuSummary(dvdNo) : null;
            var label = lt is { Comment.Length: > 0, SourceFile.Length: > 0 } ? lt.Comment : null;

            byte[]? sheet = null, subtitleSheet = null;
            string? dialogue = null, sheetFile = null, subsFile = null;
            if (file is null && savedSheets is not null && File.Exists(Path.Combine(savedSheets, $"title{index:00}.jpg")))
            {
                var sheetPath = Path.Combine(sheetsDir, $"title{index:00}.jpg");
                if (!string.Equals(Path.GetFullPath(savedSheets), sheetsDir, StringComparison.OrdinalIgnoreCase))
                    File.Copy(Path.Combine(savedSheets, $"title{index:00}.jpg"), sheetPath, overwrite: true);
                sheet = await File.ReadAllBytesAsync(sheetPath);
                sheetFile = Path.GetRelativePath(outDir, sheetPath);
            }
            else if (file is not null && ffmpeg is not null)
            {
                var sheetPath = Path.Combine(sheetsDir, $"title{index:00}.jpg");
                if (await frames.CreateContactSheetAsync(file, sheetPath))
                {
                    sheet = await File.ReadAllBytesAsync(sheetPath);
                    sheetFile = Path.GetRelativePath(outDir, sheetPath);
                }
                if (sampleSubs && (lt?.DurationSeconds ?? 600) >= 180)
                {
                    var subsPath = Path.Combine(sheetsDir, $"title{index:00}.subs.jpg");
                    if (await frames.SampleSubtitlesAsync(file, subsPath, preferred) is { } sample)
                    {
                        if (sample.ImageWritten)
                        {
                            subtitleSheet = await File.ReadAllBytesAsync(subsPath);
                            subsFile = Path.GetRelativePath(outDir, subsPath);
                        }
                        dialogue = sample.Text;
                    }
                    else if (speech is { Enabled: true })
                    {
                        dialogue = await speech.TranscribeAsync(file, lt?.DurationSeconds ?? 0);
                    }
                }
            }

            var duration = lt?.Duration ?? "";
            titles.Add(new TitleReport(index, duration, lt?.DisplaySize, lt?.SourceFile, lt?.OriginalTitleId, lt?.SegmentMap,
                label, role?.Kind.ToString(), role?.Reason, menu, file is null ? null : Path.GetFileName(file), sheetFile, subsFile, dialogue));
            if (file is not null || sheet is not null)
            {
                evidence.Add(new TitleEvidence(1, index, duration, lt?.DurationSeconds, lt?.DisplaySize ?? "", lt?.Chapters ?? 0,
                    string.IsNullOrEmpty(lt?.SourceFile) ? null : lt.SourceFile, label, role, menu,
                    lt is null ? [] : TrackSelector.DistinctLanguages(lt.Tracks, TrackType.Audio), sheet, subtitleSheet, dialogue));
            }
        }

        // ---- TMDB ----
        var tmdb = new TmdbClient(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, options);
        var releaseTitle = args.Get("title") ?? disc?.Name ?? Path.GetFileName(args.Get("rips")?.TrimEnd('\\', '/')) ?? "Unknown";
        var candidates = new List<string>();
        List<string>? episodes = null;
        if (tmdb.IsConfigured)
        {
            var search = await tmdb.SearchAsync(releaseTitle, args.Get("type"));
            candidates.AddRange(search.Hits.Take(5).Select(h => $"{h.Title}{(h.Year is int y ? $" ({y})" : "")} [{h.MediaType}, TMDB {h.Id}]"));
            if (args.Get("tmdb-id") is { } tvId && args.Get("type") is "Series"
                && await tmdb.GetSeasonAsync(tvId, args.Int("season") ?? 1) is { } season)
            {
                episodes = season.Episodes.Select(e =>
                    $"S{season.Number:00}E{e.Number:00} \"{e.Name}\" ({e.RuntimeMinutes?.ToString() ?? "?"} min): {e.Overview}").ToList();
            }
        }
        else if (args.Has("tmdb-id")) notes.Add("--tmdb-id given but no Riparr__Tmdb__ApiReadAccessToken: no episode list.");

        var discHints = new List<string>();
        if (hints?.BluRay is { } bd)
        {
            if (bd.Title is { } name) discHints.Add($"Disc 1 metadata title: {name}");
            discHints.AddRange(bd.AuthoringStrings);
        }
        var release = new ReleaseEvidence(releaseTitle, args.Int("year"), args.Get("type"),
            [$"Disc 1: {disc?.Name ?? releaseTitle}"], evidence, discHints, candidates, episodes);

        // ---- AI ----
        IdentificationResult? ai = null;
        if (args.Has("ai"))
        {
            if (evidence.Count == 0) notes.Add("--ai needs --rips: nothing to identify.");
            else
            {
                var identifier = new OpenAiCompatibleIdentifier(options, NullLogger<OpenAiCompatibleIdentifier>.Instance);
                var progress = new Progress<string>(m => Console.WriteLine($"  {m}"));
                Console.WriteLine($"Asking {AiProviders.Resolve(riparr.Ai).Model} about {release.TitlesToLookAt.Count()} titles…");
                ai = await identifier.IdentifyAsync(release, progress);
                if (!ai.Ok) notes.Add($"AI failed: {ai.Error}");
            }
        }

        // ---- Truth ----
        var truth = await LoadTruthAsync(args, disc, contentHash, options, notes);
        var comparison = truth is null || ai is not { Ok: true } ? null : Compare(ai.Proposals, truth, titles);

        // ---- Report ----
        var report = new EvalReport(
            DateTimeOffset.Now, releaseTitle, disc?.Name, contentHash, ffmpeg,
            Hints: hints is null ? null : new HintsSummary(
                hints.BluRay?.Title, hints.BluRay?.Metadata.FirstOrDefault()?.SetNumber, hints.BluRay?.Metadata.FirstOrDefault()?.SetCount,
                hints.BluRay?.AuthoringStrings.Take(60).ToList(), hints.Dvd?.Titles.Count, hints.Dvd?.Menus.Count(m => m.Buttons.Count > 0)),
            titles, candidates, episodes,
            Ai: ai is null ? null : new AiReport(ai.Ok, ai.Error, ai.Model, ai.PromptVersion, ai.Requests, ai.InputTokens, ai.OutputTokens,
                ai.TotalTokens, ai.Observations, ai.Proposals, ai.DiscInput),
            truth, comparison, notes, sw.Elapsed.TotalSeconds);

        await File.WriteAllTextAsync(Path.Combine(outDir, "report.json"), JsonSerializer.Serialize(report, Common.Json));
        await File.WriteAllTextAsync(Path.Combine(outDir, "report.md"), Markdown.Render(report));
        Console.WriteLine($"Report: {Path.Combine(outDir, "report.md")} ({sw.Elapsed.TotalSeconds:0}s)");
        if (comparison is not null)
            Console.WriteLine($"Type match {comparison.TypeMatches}/{comparison.Compared}, keep match {comparison.KeepMatches}/{comparison.Compared}, name similarity {comparison.MeanNameSimilarity:0.00}");
        return 0;
    }

    /// <summary>Rip files by MakeMKV title index: Riparr identify names ("title07 (0_02_14, 1 seg).mkv"),
    /// MakeMKV's own ("Disc Name_t07.mkv"), or the robot's output file name (TINFO 27).</summary>
    internal static Dictionary<int, string> MapRips(string dir, DiscInfo? disc)
    {
        var map = new Dictionary<int, string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.mkv").Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            var m = RiparrName().Match(name);
            if (!m.Success) m = MakeMkvName().Match(name);
            if (m.Success) map.TryAdd(int.Parse(m.Groups[1].Value), file);
        }
        return map;
    }

    [GeneratedRegex(@"^title(\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiparrName();

    [GeneratedRegex(@"_t(\d+)\.mkv$", RegexOptions.IgnoreCase)]
    private static partial Regex MakeMkvName();

    private static string? HashFromListing(IEnumerable<string> lines)
    {
        // DiscDB hashes the media folder: BDMV/STREAM for Blu-ray, VIDEO_TS for DVD (see DiscStructureReader).
        var entries = lines.Select(l => l.Split('\t')).Where(p => p.Length == 2 && long.TryParse(p[1], out _))
            .Select(p => (Path: p[0], Size: long.Parse(p[1]))).ToList();
        var stream = entries.Where(e => e.Path.StartsWith("BDMV/STREAM/", StringComparison.OrdinalIgnoreCase)).ToList();
        var folder = stream.Count > 0 ? stream : entries.Where(e => e.Path.StartsWith("VIDEO_TS/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (folder.Count == 0) return null;
        return DiscContentHasher.ComputeHash(folder.Select(e => new DiscFile(Path.GetFileName(e.Path), e.Size))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase));
    }

    // ---- Truth + comparison ------------------------------------------------------------------------

    private static async Task<List<TruthTitle>?> LoadTruthAsync(
        Args args, DiscInfo? disc, string? contentHash, StaticOptions options, List<string> notes)
    {
        if (args.Get("truth") is { } truthFile)
            return JsonSerializer.Deserialize<List<TruthTitle>>(await File.ReadAllTextAsync(truthFile), Common.Json);

        if (!args.Has("discdb") && !args.Has("discdb-upc")) return null;
        if (disc is null)
        {
            notes.Add("TheDiscDB comparison needs --robot/--fixture (to map catalogued titles onto MakeMKV titles).");
            return null;
        }
        var client = new DiscDbGraphQlClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options);
        var release = args.Get("discdb-upc") is { } upc
            ? await client.GetByUpcAsync(upc)
            : contentHash is null ? null : await client.GetByContentHashAsync(contentHash);
        if (release?.Release is null)
        {
            notes.Add(contentHash is null && !args.Has("discdb-upc")
                ? "TheDiscDB lookup by content hash needs --root or a --fixture with files.tsv."
                : "TheDiscDB doesn't know this disc.");
            return null;
        }

        var discIndex = args.Int("disc") is int n ? n - 1
            : release.Release.Discs.FirstOrDefault(d => d.ContentHash == contentHash)?.Index ?? 0;
        var mapping = TitleMapper.GetDiscTitleMapping(disc, release, discIndex);
        notes.Add($"Truth: TheDiscDB {release.Release.Slug ?? release.Release.FullTitle}, disc {discIndex + 1}.");
        return mapping.Titles
            .Where(t => t.DiscDbTitle is not null)
            .Select(t => new TruthTitle(t.Index, t.DiscDbTitle!.ItemType ?? "Extra", t.DiscDbTitle.Item?.Title ?? t.DiscDbTitle.Description ?? ""))
            .ToList();
    }

    internal static Comparison Compare(IReadOnlyList<TitleProposal> proposals, IReadOnlyList<TruthTitle> truth, IReadOnlyList<TitleReport> titles)
    {
        var truthByIndex = truth.ToDictionary(t => t.Index);
        var rows = new List<ComparisonRow>();
        foreach (var p in proposals)
        {
            truthByIndex.TryGetValue(p.TitleIndex, out var t);
            // A title TheDiscDB doesn't catalogue is (by its contributors' judgement) not worth keeping.
            var expectedKeep = t is not null;
            var typeMatch = t is not null && SameType(p.Type, t.Type);
            rows.Add(new ComparisonRow(p.TitleIndex, p.Type, p.Name, p.Keep, t?.Type, t?.Name, typeMatch, p.Keep == expectedKeep,
                t is null ? null : NameSimilarity(p.Name, t.Name)));
        }
        var compared = rows.Count(r => r.TruthType is not null);
        var sims = rows.Where(r => r.NameSimilarity is not null).Select(r => r.NameSimilarity!.Value).ToList();
        return new Comparison(rows.Count, compared, rows.Count(r => r.TypeMatch), rows.Count(r => r.KeepMatch),
            sims.Count == 0 ? 0 : sims.Average(), rows);
    }

    // TheDiscDB's extra types overlap (a "making of" is filed as Extra or Featurette depending on the contributor).
    private static bool SameType(string a, string b)
    {
        static string Family(string t) => t switch
        {
            "Extra" or "Featurette" or "Interview" or "Scene" or "Short" or "Other" => "extra",
            _ => t,
        };
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || Family(a) == Family(b);
    }

    /// <summary>Word-overlap (Jaccard) of two names, case/punctuation-insensitive.</summary>
    internal static double NameSimilarity(string a, string b)
    {
        static HashSet<string> Words(string s) =>
            [.. Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+").Where(w => w.Length > 0)];
        var wa = Words(a);
        var wb = Words(b);
        if (wa.Count == 0 && wb.Count == 0) return 1;
        return (double)wa.Intersect(wb).Count() / wa.Union(wb).Count();
    }
}

// ---- Report model --------------------------------------------------------------------------------

public sealed record TitleReport(
    int Index, string Duration, string? Size, string? SourceFile, string? DvdTitle, string? SegmentMap, string? AuthoringLabel,
    string? Role, string? RoleReason, string? Menu, string? RipFile, string? ContactSheet, string? SubtitleSheet, string? Dialogue);

public sealed record HintsSummary(
    string? BluRayTitle, int? SetNumber, int? SetCount, IReadOnlyList<string>? AuthoringStrings, int? DvdTitles, int? DvdMenusWithButtons);

public sealed record AiReport(
    bool Ok, string? Error, string Model, string PromptVersion, int Requests, long InputTokens, long OutputTokens, long TotalTokens,
    IReadOnlyList<TitleObservation>? Observations, IReadOnlyList<TitleProposal> Proposals, string? DiscInput);

public sealed record TruthTitle(int Index, string Type, string Name);

public sealed record ComparisonRow(
    int Index, string Type, string Name, bool Keep, string? TruthType, string? TruthName, bool TypeMatch, bool KeepMatch, double? NameSimilarity);

public sealed record Comparison(int Proposals, int Compared, int TypeMatches, int KeepMatches, double MeanNameSimilarity, IReadOnlyList<ComparisonRow> Rows);

public sealed record EvalReport(
    DateTimeOffset At, string Release, string? DiscName, string? ContentHash, string? Ffmpeg, HintsSummary? Hints,
    IReadOnlyList<TitleReport> Titles, IReadOnlyList<string> TmdbCandidates, IReadOnlyList<string>? TmdbEpisodes,
    AiReport? Ai, IReadOnlyList<TruthTitle>? Truth, Comparison? Comparison, IReadOnlyList<string> Notes, double Seconds);
