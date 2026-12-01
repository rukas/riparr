using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Riparr.Web.Configuration;

namespace Riparr.Tests;

// The order of Riparr's configuration sources: env > settings DB > {DataPath}/appsettings.json > appsettings.
// The data-folder file is where MSI installs keep startup-only settings, since upgrades replace appsettings.json.
public class ConfigurationLayeringTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));
    private readonly string _envPrefix = $"RIPARR_LAYER_{Guid.NewGuid():N}_";

    public void Dispose()
    {
        foreach (var key in new[] { "Riparr__A", "Riparr__B", "Riparr__C", "Riparr__D" })
            Environment.SetEnvironmentVariable(_envPrefix + key, null);
        if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
    }

    // Mirrors the host's layout: an early DOTNET_-style env source, appsettings, then the app's env source.
    private IConfigurationBuilder HostLike(Dictionary<string, string?> appsettings)
    {
        var builder = new ConfigurationBuilder();
        builder.AddEnvironmentVariables(_envPrefix + "EARLY_");
        builder.AddInMemoryCollection(appsettings);
        builder.AddEnvironmentVariables(_envPrefix);
        return builder;
    }

    private static MemoryConfigurationSource Db(Dictionary<string, string?> values) => new() { InitialData = values };

    [Fact]
    public void Env_beats_db_beats_data_file_beats_appsettings()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "appsettings.json"),
            """{ "Riparr": { "A": "file", "B": "file", "C": "file" } }""");
        Environment.SetEnvironmentVariable(_envPrefix + "Riparr__A", "env");

        var builder = HostLike(new() { ["Riparr:A"] = "appsettings", ["Riparr:B"] = "appsettings",
                                       ["Riparr:C"] = "appsettings", ["Riparr:D"] = "appsettings" });
        ConfigurationLayering.AddRiparrSources(builder.Sources, _dataDir,
            Db(new() { ["Riparr:A"] = "db", ["Riparr:B"] = "db" }));
        var config = builder.Build();

        Assert.Equal("env", config["Riparr:A"]);
        Assert.Equal("db", config["Riparr:B"]);
        Assert.Equal("file", config["Riparr:C"]);
        Assert.Equal("appsettings", config["Riparr:D"]);
    }

    // Unraid passes every template variable, filled in or not: a blank one must not beat the settings DB.
    [Fact]
    public void Blank_riparr_env_vars_are_ignored()
    {
        Environment.SetEnvironmentVariable(_envPrefix + "Riparr__A", "");
        Environment.SetEnvironmentVariable(_envPrefix + "Riparr__B", "env");

        var builder = HostLike(new() { ["Riparr:C"] = "appsettings" });
        ConfigurationLayering.IgnoreBlankRiparrVariables(builder.Sources, _ => null);
        ConfigurationLayering.AddRiparrSources(builder.Sources, _dataDir,
            Db(new() { ["Riparr:A"] = "db", ["Riparr:B"] = "db" }));
        var config = builder.Build();

        Assert.Equal("db", config["Riparr:A"]);
        Assert.Equal("env", config["Riparr:B"]);
        Assert.Equal("appsettings", config["Riparr:C"]);
    }

    // Short names (PLEX_TOKEN) set a setting like the long ones (Riparr__Plex__Token) and beat the settings DB.
    // A blank short name is unset, and a non-blank long name wins over the short one.
    [Fact]
    public void Short_env_names_set_settings_and_the_long_name_wins()
    {
        Environment.SetEnvironmentVariable(_envPrefix + "Riparr__Ai__Model", "long");
        var shortNames = new Dictionary<string, string?>
        {
            ["PLEX_TOKEN"] = "short",
            ["AI_MODEL"] = "short",
            ["TMDB_TOKEN"] = "",
        };

        var builder = HostLike(new());
        ConfigurationLayering.IgnoreBlankRiparrVariables(builder.Sources, n => shortNames.GetValueOrDefault(n));
        ConfigurationLayering.AddRiparrSources(builder.Sources, _dataDir, Db(new()
        {
            ["Riparr:Plex:Token"] = "db",
            ["Riparr:Ai:Model"] = "db",
            ["Riparr:Tmdb:ApiReadAccessToken"] = "db",
        }));
        var config = builder.Build();

        Assert.Equal("short", config["Riparr:Plex:Token"]);
        Assert.Equal("long", config["Riparr:Ai:Model"]);
        Assert.Equal("db", config["Riparr:Tmdb:ApiReadAccessToken"]);
    }

    // Unraid passes the old long name blank alongside a filled-in short name: the short one must still apply.
    [Fact]
    public void Blank_long_name_does_not_hide_the_short_one()
    {
        Environment.SetEnvironmentVariable(_envPrefix + "Riparr__Drives__Local", "");

        var builder = HostLike(new() { ["Riparr:Drives:Local"] = "true" });
        ConfigurationLayering.IgnoreBlankRiparrVariables(builder.Sources,
            n => n == "USE_LOCAL_DRIVES" ? "false" : null);
        ConfigurationLayering.AddRiparrSources(builder.Sources, _dataDir, Db(new()));

        Assert.False(builder.Build().GetValue<bool>("Riparr:Drives:Local"));
    }

    [Fact]
    public void Missing_data_folder_or_file_is_fine()
    {
        var builder = HostLike(new() { ["Riparr:Drives:Local"] = "true" });
        ConfigurationLayering.AddRiparrSources(builder.Sources, _dataDir, Db(new()));

        Assert.Equal("true", builder.Build()["Riparr:Drives:Local"]);
    }

    [Fact]
    public void Relative_data_path_resolves_against_the_working_folder()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "appsettings.json"), """{ "Riparr": { "Agents": { "Enabled": true } } }""");
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, _dataDir);

        var builder = HostLike(new());
        ConfigurationLayering.AddRiparrSources(builder.Sources, relative, Db(new()));

        Assert.True(builder.Build().GetValue<bool>("Riparr:Agents:Enabled"));
    }
}
