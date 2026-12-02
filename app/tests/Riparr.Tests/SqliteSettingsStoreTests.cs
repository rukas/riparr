using Riparr.Core.Configuration;
using Riparr.Infrastructure.Configuration;

namespace Riparr.Tests;

// Round-trip + overwrite/remove/persistence for the key/value settings store, plus the env-var key mapping.
public class SqliteSettingsStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "Riparr-tests", Guid.NewGuid().ToString("N"));

    private SqliteSettingsStore NewStore() => SqliteSettingsStore.ForDataPath(_dataDir);

    [Fact]
    public void GetAll_is_empty_on_a_fresh_store()
    {
        Assert.Empty(NewStore().GetAll());
    }

    [Fact]
    public void Set_then_GetAll_returns_the_value()
    {
        var store = NewStore();
        store.Set("Output:MoviesPath", "/mnt/media/Movies");

        var all = store.GetAll();
        Assert.Equal("/mnt/media/Movies", all["Output:MoviesPath"]);
    }

    [Fact]
    public void Set_overwrites_an_existing_key()
    {
        var store = NewStore();
        store.Set("MakeMkv:MinLengthSeconds", "20");
        store.Set("MakeMkv:MinLengthSeconds", "45");

        Assert.Equal("45", store.GetAll()["MakeMkv:MinLengthSeconds"]);
    }

    [Fact]
    public void Keys_are_matched_case_insensitively()
    {
        var store = NewStore();
        store.Set("DiscDb:ApiUrl", "https://example.test/graphql/");

        Assert.True(store.GetAll().ContainsKey("discdb:apiurl"));
    }

    [Fact]
    public void Remove_deletes_the_key()
    {
        var store = NewStore();
        store.Set("Tracks:PreferredAudioLanguages", "eng, jpn");
        store.Remove("Tracks:PreferredAudioLanguages");

        Assert.DoesNotContain("Tracks:PreferredAudioLanguages", store.GetAll().Keys);
    }

    [Fact]
    public void Remove_is_a_noop_for_a_missing_key()
    {
        var store = NewStore();
        var ex = Record.Exception(() => store.Remove("Nope:NotThere"));
        Assert.Null(ex);
    }

    [Fact]
    public void Values_persist_across_store_instances_on_the_same_data_dir()
    {
        NewStore().Set("Contribution:BaseUrl", "https://thediscdb.test");

        // A second store over the same directory (as a restart would create) sees the saved value.
        Assert.Equal("https://thediscdb.test", NewStore().GetAll()["Contribution:BaseUrl"]);
    }

    [Theory]
    [InlineData("Output:MoviesPath", "Riparr__Output__MoviesPath")]
    [InlineData("MakeMkv:MinLengthSeconds", "Riparr__MakeMkv__MinLengthSeconds")]
    [InlineData("DataPath", "Riparr__DataPath")]
    public void SettingKeys_maps_a_sub_key_to_its_long_environment_variable(string subKey, string expected)
    {
        Assert.Equal(expected, SettingKeys.LongEnvVarName(subKey));
    }

    // The Settings page names the variable that locks a field: the long one when it's set, else the short one.
    [Theory]
    [InlineData("Plex:Token", null, "PLEX_TOKEN")]
    [InlineData("Plex:Token", "", "PLEX_TOKEN")]
    [InlineData("Plex:Token", "abc", "Riparr__Plex__Token")]
    [InlineData("Output:MoviesPath", null, "Riparr__Output__MoviesPath")]
    public void SettingKeys_names_the_variable_to_show(string subKey, string? longValue, string expected)
    {
        var env = new Dictionary<string, string?> { [SettingKeys.LongEnvVarName(subKey)] = longValue };
        Assert.Equal(expected, SettingKeys.EnvVarName(subKey, n => env.GetValueOrDefault(n)));
    }

    [Theory]
    [InlineData("Riparr__Plex__Token", "abc", true)]
    [InlineData("PLEX_TOKEN", "abc", true)]
    [InlineData("PLEX_TOKEN", "", false)]
    [InlineData("PLEX_URL", "http://plex", false)]
    public void SettingKeys_locks_on_the_long_or_short_name(string name, string value, bool locked)
    {
        var env = new Dictionary<string, string?> { [name] = value };
        Assert.Equal(locked, SettingKeys.IsEnvLocked("Plex:Token", n => env.GetValueOrDefault(n)));
    }

    // Short names are what people type into Docker and Unraid: each one unique, upper-case, no prefix.
    [Fact]
    public void SettingKeys_short_names_are_unique_upper_snake_case()
    {
        var names = SettingKeys.ShortNames.Values.ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n => Assert.Matches("^[A-Z][A-Z0-9_]*$", n));
    }

    // The settings page tags a field with its variable only when that's a short name.
    [Theory]
    [InlineData("PLEX_URL", true)]
    [InlineData("plex_url", true)]
    [InlineData("Riparr__Plex__BaseUrl", false)]
    [InlineData("Riparr__Output__MoviesPath", false)]
    [InlineData(null, false)]
    public void SettingKeys_recognises_short_names(string? name, bool expected) =>
        Assert.Equal(expected, SettingKeys.IsShortName(name));

    [Fact]
    public void SettingKeys_detects_a_present_environment_override()
    {
        const string key = "Output:MoviesPath";
        var envName = SettingKeys.LongEnvVarName(key);
        try
        {
            Environment.SetEnvironmentVariable(envName, "/movies");
            Assert.True(SettingKeys.IsEnvLocked(key));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
        Assert.False(SettingKeys.IsEnvLocked(key));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }
}
