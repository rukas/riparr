using System.Globalization;
using Riparr.Core.Abstractions;
using Riparr.Web.Configuration;

namespace Riparr.Web.Services;

/// <summary>
/// Writes user settings to the <see cref="ISettingsStore"/> and triggers a configuration reload so the
/// change applies live via <c>IOptionsMonitor</c> - no restart. This is the single write path for both the
/// /settings page (per-field auto-save) and the cookie-sync endpoint. Env-locked keys are never written
/// (the UI renders them read-only); callers are expected to check <see cref="SettingKeys.IsEnvLocked"/>.
/// </summary>
public sealed class SettingsWriter(ISettingsStore store, IConfiguration config)
{
    /// <summary>Persist one setting by sub-key (e.g. <c>Output:MoviesPath</c>). A null value removes the
    /// row, reverting the field to its appsettings/default value.</summary>
    public void Set(string key, string? value)
    {
        Write(key, value);
        Reload();
    }

    /// <summary>Persist several settings in one shot, then reload once.</summary>
    public void SetMany(IEnumerable<KeyValuePair<string, string?>> values)
    {
        foreach (var (key, value) in values) Write(key, value);
        Reload();
    }

    /// <summary>Format a value the way a configuration provider would (invariant culture; canonical
    /// <c>true</c>/<c>false</c>; enum name), so it round-trips onto <c>RiparrOptions</c> unchanged.</summary>
    public static string Format(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private void Write(string key, string? value)
    {
        if (value is null) store.Remove(key);
        else store.Set(key, value);
    }

    // Reloads every configuration provider (cheap: a few files + this DB table), which re-reads the
    // settings table and fires the reload token that IOptionsMonitor is subscribed to.
    private void Reload() => (config as IConfigurationRoot)?.Reload();
}
