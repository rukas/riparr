using System.Text;
using Ripper.Core.Models;

namespace Ripper.Infrastructure.Io;

/// <summary>
/// Writes the metadata files beside the ripped MKVs: <c>makemkv_output.txt</c>,
/// <c>disc_summary.txt</c>, <c>title_mapping.csv</c>. Ports <c>Save-DiscSummary</c> and
/// <c>Export-TitleMapping</c> (Rip-Disc.ps1). Cover art (<c>front.jpg</c>) is handled by the worker.
/// </summary>
public static class DiscMetadataWriter
{
    private const long BytesPerGb = 1024L * 1024 * 1024;

    public static async Task WriteAsync(
        string dir, DiscInfo? discInfo, string? rawMakeMkvOutput, IReadOnlyList<RipJobTitle> titles,
        CancellationToken ct = default)
    {
        if (rawMakeMkvOutput is not null)
            await File.WriteAllTextAsync(Path.Combine(dir, "makemkv_output.txt"), rawMakeMkvOutput, ct);

        if (discInfo is not null)
            await File.WriteAllTextAsync(Path.Combine(dir, "disc_summary.txt"), BuildSummary(discInfo), ct);

        await File.WriteAllTextAsync(Path.Combine(dir, "title_mapping.csv"), BuildTitleMappingCsv(titles), ct);
    }

    public static string BuildSummary(DiscInfo info)
    {
        var sb = new StringBuilder();
        sb.Append("Disc Summary\n============\n");
        sb.Append($"Name: {info.Name}\n");
        sb.Append($"Titles: {info.Titles.Count}\n\nTitles:\n");

        foreach (var t in info.Titles)
        {
            var sourceDisplay = !string.IsNullOrEmpty(t.SourceDescription) ? t.SourceDescription : t.SourceFile;
            var sizeGb = Math.Round((double)t.Size / BytesPerGb, 2);
            sb.Append($"\n  Title {t.Index}:\n");
            sb.Append($"    Name: {t.Name}\n");
            sb.Append($"    Duration: {t.Duration}\n");
            sb.Append($"    Size: {sizeGb} GB\n");
            sb.Append($"    Chapters: {t.Chapters}\n");
            sb.Append($"    Source File: {t.SourceFile}\n");
            sb.Append($"    Source: {sourceDisplay}\n");
            sb.Append($"    Segments: {t.SegmentMap}\n");
        }

        return sb.ToString();
    }

    public static string BuildTitleMappingCsv(IReadOnlyList<RipJobTitle> titles)
    {
        var sb = new StringBuilder();
        sb.Append("\"TitleIndex\",\"SourceFile\",\"OutputFileName\"\n");
        foreach (var t in titles)
            sb.Append($"{Csv(t.TitleIndex.ToString())},{Csv(t.SourceFile ?? "")},{Csv(t.OutputFileName + ".mkv")}\n");
        return sb.ToString();
    }

    private static string Csv(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}
