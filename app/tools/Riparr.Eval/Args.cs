namespace Riparr.Eval;

/// <summary>"--name value" and bare "--flag" options.</summary>
public sealed class Args
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static Args Parse(IEnumerable<string> raw)
    {
        var result = new Args();
        var list = raw.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            if (!list[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument '{list[i]}'.");
            var name = list[i][2..];
            var hasValue = i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal);
            result._values[name] = hasValue ? list[++i] : null;
        }
        return result;
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string? Get(string name) => _values.GetValueOrDefault(name);

    public string Require(string name) =>
        Get(name) is { Length: > 0 } v ? v : throw new ArgumentException($"--{name} is required.");

    public int? Int(string name) =>
        Get(name) is { } v ? int.TryParse(v, out var n) ? n : throw new ArgumentException($"--{name} must be a number.") : null;
}

public static class Usage
{
    public const string Text = """
        riparr-eval: validate Riparr's disc analysis and AI naming against a disc, without the UI.

        capture   Save a disc's raw inputs as a reusable fixture folder.
          --drive N        MakeMKV drive index (disc:N)                       (required)
          --root PATH      the disc's mount point, for file list + hints (e.g. E:\)
          --makemkv PATH   makemkvcon path (default: platform default / PATH)
          --out DIR        output folder                                      (required)
          Writes robot.min0.txt, robot.min20.txt, files.tsv, hints.json.

        run       Analyze a disc + its rips and (optionally) ask the AI to name them.
          --rips DIR       folder of ripped .mkv files (Riparr "titleNN (...)" or MakeMKV "..._tNN.mkv" names)
          --robot FILE     MakeMKV robot output for the disc (enables durations, labels, playlist graph)
          --root PATH      mounted disc (hints + content hash)  | or --fixture DIR (from capture)
          --title TEXT     release title (default: the disc name)   --year N   --type Movie|Series
          --tmdb-id ID     TMDB id (Series: fetches --season N episodes; needs Riparr__Tmdb__ApiReadAccessToken)
          --subs           sample subtitles for every title (default: only for episode-length titles)
          --speech-model M Whisper model for titles without subtitles (base.en, small.en, tiny.en; downloads once)
          --ai             run AI identification (key: Riparr__Ai__ApiKey or GEMINI_API_KEY)
          --provider P --model M --effort E --rpm N --base-url URL    AI overrides
          --discdb         compare with TheDiscDB (looked up by the disc's content hash)
          --discdb-upc UPC compare with TheDiscDB (looked up by UPC)    --disc N  (which disc of the release, 1-based)
          --truth FILE     compare with a JSON truth file: [{"index":7,"type":"Trailer","name":"Teaser"}]
          --ffmpeg PATH    ffmpeg path (default: PATH)
          --out DIR        output folder: report.md, report.json, sheets/        (required)
        """;
}
