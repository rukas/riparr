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
    public void SettingKeys_maps_a_sub_key_to_its_environment_variable(string subKey, string expected)
    {
        Assert.Equal(expected, SettingKeys.EnvVarName(subKey));
    }

    [Fact]
    public void SettingKeys_detects_a_present_environment_override()
    {
        const string key = "Output:MoviesPath";
        var envName = SettingKeys.EnvVarName(key);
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
