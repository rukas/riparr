using Riparr.Infrastructure.MakeMkv;

namespace Riparr.Tests;

// MakeMkvSettingsFile: line-level edit of MakeMKV's settings.conf, touching only the target key.
public class MakeMkvSettingsFileTests
{
    private const string Key = "app_DefaultSelectionString";

    [Fact]
    public void Upsert_adds_key_to_empty_content()
    {
        var result = MakeMkvSettingsFile.Upsert("", Key, "-sel:all,+sel:eng");
        Assert.Equal("app_DefaultSelectionString = \"-sel:all,+sel:eng\"\n", result);
    }

    [Fact]
    public void Upsert_replaces_existing_key_in_place()
    {
        var content = "app_Key = \"1\"\napp_DefaultSelectionString = \"old\"\napp_Other = \"2\"\n";
        var result = MakeMkvSettingsFile.Upsert(content, Key, "new");

        Assert.Contains("app_DefaultSelectionString = \"new\"", result);
        Assert.DoesNotContain("\"old\"", result);
        // Neighbouring keys untouched.
        Assert.Contains("app_Key = \"1\"", result);
        Assert.Contains("app_Other = \"2\"", result);
    }

    [Fact]
    public void ReadValue_round_trips_upsert()
    {
        var content = MakeMkvSettingsFile.Upsert("app_Other = \"x\"\n", Key, "-sel:all,+sel:(audio&eng)");
        Assert.Equal("-sel:all,+sel:(audio&eng)", MakeMkvSettingsFile.ReadValue(content, Key));
    }

    [Fact]
    public void ReadValue_null_when_absent()
    {
        Assert.Null(MakeMkvSettingsFile.ReadValue("app_Other = \"x\"\n", Key));
    }

    [Fact]
    public void Remove_drops_only_the_target_key()
    {
        var content = "app_Key = \"1\"\napp_DefaultSelectionString = \"x\"\n";
        var result = MakeMkvSettingsFile.Remove(content, Key);

        Assert.DoesNotContain("DefaultSelectionString", result);
        Assert.Contains("app_Key = \"1\"", result);
    }

    [Fact]
    public void Upsert_does_not_grow_trailing_blank_lines()
    {
        var once = MakeMkvSettingsFile.Upsert("app_Other = \"x\"\n", Key, "a");
        var twice = MakeMkvSettingsFile.Upsert(once, Key, "b");
        Assert.DoesNotContain("\n\n", twice);
    }
}
