using System.Text.Json;
using Microsoft.Extensions.Options;
using Ripper.Core.Configuration;

namespace Ripper.Web.Services;

/// <summary>
/// Reads and writes the runtime settings overrides file edited on the <c>/settings</c> page. The file
/// is registered as the highest-precedence configuration source (see <c>Program.cs</c>) with
/// <c>reloadOnChange</c>, so saving here applies live to every consumer that reads
/// <see cref="IOptionsMonitor{T}"/> — no restart. In Docker, map a volume to the data directory
/// (default <c>{ContentRoot}/data</c>) to persist edits across container recreation.
/// </summary>
public sealed class SettingsService(IOptionsMonitor<RipperOptions> options, IHostEnvironment env)
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>The settings overrides file path, shared with the config-source registration in Program.cs.</summary>
    public static string ResolvePath(string contentRootPath) =>
        Path.Combine(contentRootPath, "data", "ripper-settings.json");

    private string FilePath => ResolvePath(env.ContentRootPath);

    /// <summary>Whether a persisted overrides file currently exists.</summary>
    public bool HasOverrides => File.Exists(FilePath);

    /// <summary>A detached copy of the current effective options, safe to edit in the UI before saving.</summary>
    public RipperOptions CurrentCopy()
    {
        var c = options.CurrentValue;
        return new RipperOptions
        {
            MakeMkv = new MakeMkvOptions
            {
                ExecutablePath = c.MakeMkv.ExecutablePath,
                MinLengthSeconds = c.MakeMkv.MinLengthSeconds,
            },
            Output = new OutputOptions { BasePath = c.Output.BasePath },
            DiscDb = new DiscDbOptions { ApiUrl = c.DiscDb.ApiUrl, ImageBaseUrl = c.DiscDb.ImageBaseUrl },
            Naming = new NamingOptions
            {
                MovieFolderFormat = c.Naming.MovieFolderFormat,
                MovieFileFormat = c.Naming.MovieFileFormat,
                SeriesFolderFormat = c.Naming.SeriesFolderFormat,
                SeasonFolderFormat = c.Naming.SeasonFolderFormat,
                EpisodeFileFormat = c.Naming.EpisodeFileFormat,
            },
            DataPath = c.DataPath, // not on the form, but round-trip it so saving doesn't reset it
        };
    }

    /// <summary>Persist the edited options to the overrides file (triggers a live config reload).</summary>
    public async Task SaveAsync(RipperOptions edited, CancellationToken ct = default)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Nest under the "Ripper" section so the config binder maps it onto RipperOptions.
        var payload = new Dictionary<string, object> { [RipperOptions.SectionName] = edited };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, WriteOptions), ct);
    }
}
