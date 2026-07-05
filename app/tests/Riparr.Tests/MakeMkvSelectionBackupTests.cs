using Riparr.Infrastructure.MakeMkv;

namespace Riparr.Tests;

// MakeMkvSelectionSettings sidecar encode/decode: the crash-recovery snapshot that lets startup
// reconciliation restore a selection rule stranded by a hard-killed rip. Only the pure marker logic is
// covered here — BackupAndWrite/RestoreAndClearBackup themselves touch the real registry / settings.conf.
public class MakeMkvSelectionBackupTests
{
    [Fact]
    public void Encode_then_decode_round_trips_a_set_rule()
    {
        var encoded = MakeMkvSelectionSettings.EncodeBackup("-sel:all,+sel:(audio&(eng))");
        Assert.Equal("-sel:all,+sel:(audio&(eng))", MakeMkvSelectionSettings.DecodeBackup(encoded));
    }

    [Fact]
    public void Encode_then_decode_round_trips_an_unset_previous_as_null()
    {
        var encoded = MakeMkvSelectionSettings.EncodeBackup(null);
        Assert.Null(MakeMkvSelectionSettings.DecodeBackup(encoded));
    }

    [Fact]
    public void Decode_preserves_a_saved_empty_rule_distinct_from_unset()
    {
        // An empty-string rule is a real "SET" snapshot and must not collapse into the null (clear) case.
        var encoded = MakeMkvSelectionSettings.EncodeBackup("");
        Assert.Equal("", MakeMkvSelectionSettings.DecodeBackup(encoded));
    }

    [Fact]
    public void Decode_preserves_a_rule_that_contains_newlines()
    {
        var encoded = MakeMkvSelectionSettings.EncodeBackup("line1\nline2");
        Assert.Equal("line1\nline2", MakeMkvSelectionSettings.DecodeBackup(encoded));
    }

    [Theory]
    [InlineData("UNSET")]
    [InlineData("")]
    [InlineData("garbage-from-an-older-build")]
    public void Decode_clears_for_unset_or_unrecognized_content(string content)
    {
        // Anything that isn't a recognized SET snapshot → clear, the safe default.
        Assert.Null(MakeMkvSelectionSettings.DecodeBackup(content));
    }

    [Fact]
    public void BackupPath_lives_under_the_data_dir()
    {
        var path = MakeMkvSelectionSettings.BackupPath("data");
        Assert.Equal(".makemkv-selection.bak", Path.GetFileName(path));
        Assert.True(Path.IsPathRooted(path));
    }
}
