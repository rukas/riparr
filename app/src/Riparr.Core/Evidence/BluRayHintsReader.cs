using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Riparr.Core.Evidence;

/// <summary>
/// Reads a Blu-ray's unencrypted naming hints: the disc-library metadata (<c>BDMV/META/DL/bdmt_*.xml</c>:
/// title, set position, jacket images) and strings from the BD-J project files under <c>BDMV/JAR</c>.
/// Authoring tools leave playlist labels ("SF_Trailer_01"), track roles ("eng_ACOM_" = commentary,
/// "eng_ADES_" = audio description) and the disc's working name in those files; they're kept as raw
/// strings rather than parsed per vendor. Archives (.jar) and the BACKUP copy are skipped.
/// </summary>
public static partial class BluRayHintsReader
{
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const int MaxStrings = 400;
    private const int MaxImageNames = 300;
    private const int MinRun = 5;

    public static BluRayHints? Read(IDiscFileSource source)
    {
        var metadata = source.ListFiles("BDMV/META/DL", recursive: false)
            .Where(f => BdmtName().IsMatch(FileName(f)))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(f => ParseBdmt(source, f))
            .OfType<BdmtEntry>()
            .ToList();

        var strings = new OrderedSet(MaxStrings);
        var images = new OrderedSet(MaxImageNames);
        foreach (var file in source.ListFiles("BDMV/JAR", recursive: true).Order(StringComparer.OrdinalIgnoreCase))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".png") { images.Add(Path.GetFileNameWithoutExtension(file)); continue; }
            if (ext is not (".bin" or ".xml" or ".properties" or ".txt")) continue;
            if (source.ReadFile(file, MaxFileBytes) is not { } data) continue;

            if (ext == ".xml") ReadXml(data, strings, images);
            else foreach (var s in PrintableRuns(data)) strings.Add(s);
        }

        if (metadata.Count == 0 && strings.Count == 0 && images.Count == 0) return null;
        return new BluRayHints(metadata, strings.Items, images.Items);
    }

    internal static BdmtEntry? ParseBdmt(IDiscFileSource source, string path)
    {
        if (source.ReadFile(path, MaxFileBytes) is not { } data) return null;
        try
        {
            var doc = XDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('﻿'));
            XElement? Find(string local) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == local);
            var name = Find("name")?.Value.Trim();
            if (string.IsNullOrEmpty(name)) return null;

            var dir = path[..(path.LastIndexOf('/') + 1)];
            var thumbs = doc.Descendants().Where(e => e.Name.LocalName == "thumbnail")
                .Select(e => e.Attribute("href")?.Value)
                .OfType<string>()
                .Select(href => new BdmtThumbnail(dir + href, source.FileSize(dir + href) ?? 0))
                .ToList();
            var language = Find("language")?.Value.Trim()
                ?? BdmtName().Match(FileName(path)).Groups[1].Value;
            return new BdmtEntry(language, name,
                int.TryParse(Find("setNumber")?.Value, out var set) ? set : null,
                int.TryParse(Find("numSets")?.Value, out var sets) ? sets : null,
                thumbs);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>XML: every element/attribute named "name" goes to image names when it's an image,
    /// otherwise leaf elements become "Key=Value" strings (e.g. "FEATURE_PL=820").</summary>
    private static void ReadXml(byte[] data, OrderedSet strings, OrderedSet images)
    {
        XDocument doc;
        try { doc = XDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('﻿')); }
        catch (System.Xml.XmlException) { foreach (var s in PrintableRuns(data)) strings.Add(s); return; }

        foreach (var e in doc.Descendants())
        {
            if (e.Attribute("name")?.Value is { Length: > 0 } name)
            {
                if (e.Name.LocalName == "image") images.Add(name);
                else strings.Add(name);
            }
            else if (!e.HasElements && e.Value.Trim() is { Length: > 0 } value && Useful($"{e.Name.LocalName}={value}"))
            {
                strings.Add($"{e.Name.LocalName}={value}");
            }
        }
    }

    /// <summary>Runs of printable ASCII, minus authoring noise (chapter marks, hex ids).</summary>
    internal static IEnumerable<string> PrintableRuns(byte[] data)
    {
        var start = -1;
        for (var i = 0; i <= data.Length; i++)
        {
            var printable = i < data.Length && data[i] is >= 0x20 and < 0x7F;
            if (printable && start < 0) start = i;
            if (printable || start < 0) continue;
            if (i - start >= MinRun)
            {
                var run = Encoding.ASCII.GetString(data, start, i - start).Trim();
                if (Useful(run)) yield return run;
            }
            start = -1;
        }
    }

    private static bool Useful(string s) =>
        s.Length >= MinRun
        && s.Count(char.IsLetter) >= 3
        && !Noise().IsMatch(s);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    [GeneratedRegex(@"^bdmt_([a-z]{3})\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex BdmtName();

    // Chapter/link marks ("entry-markEa)"), 32-hex content ids, and runs with no word in them.
    [GeneratedRegex(@"^(entry-mark|link point)|^\s*[0-9a-fA-F]{16,}\s*$")]
    private static partial Regex Noise();

    /// <summary>First-seen-order de-dupe with a cap.</summary>
    private sealed class OrderedSet(int cap)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        public List<string> Items { get; } = [];
        public int Count => Items.Count;
        public void Add(string s)
        {
            if (Items.Count < cap && _seen.Add(s)) Items.Add(s);
        }
    }
}
