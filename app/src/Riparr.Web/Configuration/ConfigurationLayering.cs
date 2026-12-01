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

    /// <summary>
    /// Swaps the application's environment-variable source for Riparr's own, which:
    /// <list type="bullet">
    ///   <item>skips blank <c>Riparr__*</c> variables, so a variable set to an empty string counts as unset: it
    ///         doesn't override the settings database, and
    ///         <see cref="Riparr.Core.Configuration.SettingKeys.IsEnvLocked(string)"/> doesn't lock its field.
    ///         Unraid passes every template variable to the container, filled in or not, which is why this
    ///         matters;</item>
    ///   <item>reads the short names (<c>PLEX_TOKEN</c>) in
    ///         <see cref="Riparr.Core.Configuration.SettingKeys.ShortNames"/>, skipping blank ones too. A
    ///         non-blank long name (<c>Riparr__Plex__Token</c>) wins over the short one.</item>
    /// </list>
    /// <paramref name="env"/> reads a short name's value (the process environment when null); tests pass their own.
    /// </summary>
    public static void IgnoreBlankRiparrVariables(IList<IConfigurationSource> sources, Func<string, string?>? env = null)
    {
        var index = LastEnvironmentVariablesSourceIndex(sources);
        if (index < 0) return;
        var prefix = ((EnvironmentVariablesConfigurationSource)sources[index]).Prefix;
        sources[index] = new RiparrEnvironmentSource { Prefix = prefix, Env = env ?? Environment.GetEnvironmentVariable };
    }

    private sealed class RiparrEnvironmentSource : EnvironmentVariablesConfigurationSource, IConfigurationSource
    {
        public required Func<string, string?> Env { get; init; }

        IConfigurationProvider IConfigurationSource.Build(IConfigurationBuilder builder) => new Provider(Prefix, Env);

        private sealed class Provider(string? prefix, Func<string, string?> env) : EnvironmentVariablesConfigurationProvider(prefix)
        {
            public override void Load()
            {
                base.Load();
                foreach (var key in Data.Keys.ToList())
                    if (string.IsNullOrEmpty(Data[key]) && key.StartsWith(RiparrSectionPrefix, StringComparison.OrdinalIgnoreCase))
                        Data.Remove(key);

                foreach (var (subKey, shortName) in Riparr.Core.Configuration.SettingKeys.ShortNames)
                {
                    var key = RiparrSectionPrefix + subKey;
                    if (Data.ContainsKey(key)) continue; // the long name is set, and it wins
                    var value = env(shortName);
                    if (!string.IsNullOrEmpty(value)) Data[key] = value;
                }
            }
        }
    }

    private const string RiparrSectionPrefix = Riparr.Core.Configuration.RiparrOptions.SectionName + ":";

    private static int LastEnvironmentVariablesSourceIndex(IList<IConfigurationSource> sources)
    {
        for (var i = sources.Count - 1; i >= 0; i--)
            if (sources[i] is EnvironmentVariablesConfigurationSource) return i;
        return -1;
    }
}
