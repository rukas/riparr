using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Riparr.Migrate;

/// <summary>
/// Rewrites stored paths from one host's layout to another's by prefix: <c>\\192.168.1.125\makemkv\riparr</c>
/// → <c>/media/riparr</c>, and the rest of the path's separators follow the new side (a <c>/</c> target gets
/// forward slashes). Plain values are rewritten when they start with a mapped prefix; JSON values (Riparr's
/// <c>DiscsJson</c> and friends) are parsed and every string inside is treated the same way.
/// </summary>
internal sealed partial class PathRemap
{
    private readonly List<(string From, string To)> _maps;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public PathRemap(IEnumerable<(string From, string To)> maps)
    {
        // Longest prefix first, so a more specific map wins.
        _maps = [.. maps
            .Select(m => (From: Normalize(m.From).TrimEnd('/'), To: m.To.TrimEnd('/', '\\')))
            .OrderByDescending(m => m.From.Length)];
    }

    /// <summary>Parse <c>from=to</c>.</summary>
    public static (string From, string To) ParseMap(string arg)
    {
        var at = arg.LastIndexOf('=');
        if (at <= 0 || at == arg.Length - 1) throw new ArgumentException($"A map is from=to, got: {arg}");
        return (arg[..at], arg[(at + 1)..]);
    }

    /// <summary>The value with its paths rewritten, and how many paths changed.</summary>
    public (string Value, int Changed) Rewrite(string value)
    {
        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            JsonNode? node;
            try { node = JsonNode.Parse(value); }
            catch (JsonException) { node = null; }
            if (node is not null)
            {
                var changed = Walk(node);
                return changed == 0 ? (value, 0) : (node.ToJsonString(Json), changed);
            }
        }
        return MapPath(value) is { } mapped ? (mapped, 1) : (value, 0);
    }

    private int Walk(JsonNode node)
    {
        var changed = 0;
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (MapPath(s) is { } mapped)
                        {
                            obj[key] = mapped;
                            changed++;
                        }
                    }
                    else if (child is not null)
                    {
                        changed += Walk(child);
                    }
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (MapPath(s) is { } mapped)
                        {
                            array[i] = mapped;
                            changed++;
                        }
                    }
                    else if (array[i] is { } child)
                    {
                        changed += Walk(child);
                    }
                }
                break;
        }
        return changed;
    }

    /// <summary>The path on the new host, or null when no map covers it.</summary>
    public string? MapPath(string path)
    {
        var normalized = Normalize(path);
        foreach (var (from, to) in _maps)
        {
            if (!normalized.StartsWith(from, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = normalized[from.Length..];
            // A prefix only matches whole segments: \\server\share mustn't catch \\server\shares.
            if (rest.Length > 0 && rest[0] != '/') continue;
            var separator = to.Contains('\\') && !to.Contains('/') ? '\\' : '/';
            return to + rest.Replace('/', separator);
        }
        return null;
    }

    // Separators as '/' for comparing; a UNC path's leading \\ becomes //.
    private static string Normalize(string path) => path.Replace('\\', '/');

    /// <summary>Does this look like a Windows path (a drive letter or a share)? Used to report what's left.</summary>
    public static bool LooksLikeWindowsPath(string value) => WindowsPath().IsMatch(value);

    [GeneratedRegex(@"^(?:[A-Za-z]:\\|\\\\[^\\]+\\)")]
    private static partial Regex WindowsPath();

    /// <summary>Every string in a value (inside JSON too) that still looks like a Windows path.</summary>
    public static IEnumerable<string> WindowsPaths(string value)
    {
        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            JsonNode? node = null;
            try { node = JsonNode.Parse(value); }
            catch (JsonException) { }
            if (node is not null) return Strings(node).Where(LooksLikeWindowsPath);
        }
        return LooksLikeWindowsPath(value) ? [value] : [];
    }

    private static IEnumerable<string> Strings(JsonNode node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => p.Value is null ? [] : Strings(p.Value)),
        JsonArray array => array.SelectMany(n => n is null ? [] : Strings(n)),
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        _ => [],
    };
}
