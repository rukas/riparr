using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;

namespace Riparr.Web.Configuration;

/// <summary>
/// Where Riparr's own configuration sources sit among the host's. From lowest to highest priority:
/// <list type="number">
///   <item>appsettings.json (and appsettings.{Environment}.json) next to the app — replaced on every upgrade;</item>
///   <item><c>{DataPath}/appsettings.json</c> — optional, never shipped, so it survives upgrades (the home
///         for startup-only settings like <c>Riparr:Agents:Enabled</c> or <c>Riparr:Drives:Local</c> when
///         Riparr is installed with the MSI and there's no environment to set);</item>
///   <item>the settings database (the /settings page);</item>
///   <item>environment variables, then command-line args — these win over, and lock, a field in the UI.</item>
/// </list>
/// </summary>
internal static class ConfigurationLayering
{
    /// <summary>The optional settings file's name inside the data folder.</summary>
    public const string DataSettingsFileName = "appsettings.json";

    /// <summary>
    /// Inserts the data-folder settings file and the settings database just below the application's
    /// environment-variable source (the last one — the host also adds an early DOTNET_-prefixed one before
    /// appsettings), in that order, so env &gt; database &gt; data-folder file &gt; appsettings.
    /// </summary>
    public static void AddRiparrSources(IList<IConfigurationSource> sources, string dataPath, IConfigurationSource settingsDb)
    {
        var file = new JsonConfigurationSource
        {
            Path = Path.Combine(Path.GetFullPath(dataPath), DataSettingsFileName),
            Optional = true,
            ReloadOnChange = false,
        };
        file.ResolveFileProvider();

        var index = LastEnvironmentVariablesSourceIndex(sources);
        if (index < 0) index = sources.Count;
        sources.Insert(index, settingsDb);
        sources.Insert(index, file);
    }

    private static int LastEnvironmentVariablesSourceIndex(IList<IConfigurationSource> sources)
    {
        for (var i = sources.Count - 1; i >= 0; i--)
            if (sources[i] is EnvironmentVariablesConfigurationSource) return i;
        return -1;
    }
}
