using Riparr.Core.Abstractions;
using Riparr.Core.Configuration;

namespace Riparr.Web.Configuration;

/// <summary>
/// A configuration source that projects the rows of an <see cref="ISettingsStore"/> into the
/// <c>Riparr</c> configuration section, so DB-stored settings bind onto <c>RiparrOptions</c> exactly like
/// appsettings or environment variables. Inserted below the environment-variable source (see
/// <c>Program.cs</c>) so an env var still wins over - and locks - a field, but the DB wins over appsettings.
/// Reloading (after the /settings page writes a row) re-reads the table and fires the change token, so
/// <see cref="Microsoft.Extensions.Options.IOptionsMonitor{T}"/> consumers pick up edits without a restart.
/// </summary>
public sealed class SqliteSettingsConfigurationSource(ISettingsStore store) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new SqliteSettingsConfigurationProvider(store);
}

/// <summary>The provider behind <see cref="SqliteSettingsConfigurationSource"/>.</summary>
public sealed class SqliteSettingsConfigurationProvider(ISettingsStore store) : ConfigurationProvider
{
    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in store.GetAll())
            data[$"{RiparrOptions.SectionName}:{key}"] = value;
        Data = data;
    }
}
