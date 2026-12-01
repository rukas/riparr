using System.Text.Json;
using Riparr.Core.Models;
using Riparr.Core.Status;
using Riparr.Infrastructure.MakeMkv;

namespace Riparr.Tests;

// The Docker entrypoint's MakeMKV install record (makemkv-install.json): reading what the entrypoint writes,
// dismissing its notice, and how it reaches the status API. The entrypoint side is tested by
// tests/entrypoint/makemkv-install.test.sh.
public sealed class MakeMkvInstallStatusTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "riparr-makemkv-install-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, MakeMkvInstallStatusStore.FileName);

    public MakeMkvInstallStatusTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // Exactly as write_makemkv_status in docker-entrypoint.sh prints it.
    private const string Updated =
        """{"result":"updated","requested":"2.0.0","installed":"2.0.0","previous":"1.18.1","pinned":"2.0.0","verified":"pinned","message":"MakeMKV updated 1.18.1 → 2.0.0 on restart.","at":"2026-11-29T10:00:00Z"}""" + "\n";

    private const string Failed =
        """{"result":"failed","requested":"9.9.9","installed":"2.0.0","previous":"2.0.0","pinned":"2.0.0","verified":"","message":"Couldn't install MakeMKV 9.9.9: couldn't download makemkv-oss-9.9.9.tar.gz from makemkv.com. Still using MakeMKV 2.0.0.","at":"2026-11-29T11:00:00Z"}""" + "\n";

    [Fact]
    public void Parse_ReadsTheEntrypointsRecord()
    {
        var s = MakeMkvInstallStatusStore.Parse(Updated)!;
        Assert.Equal(MakeMkvInstallStatus.ResultUpdated, s.Result);
        Assert.Equal("2.0.0", s.Installed);
        Assert.Equal("1.18.1", s.Previous);
        Assert.Equal(MakeMkvInstallStatus.VerifiedPinned, s.Verified);
        Assert.Equal("MakeMKV updated 1.18.1 → 2.0.0 on restart.", s.Message);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero), s.At);
        Assert.True(s.Changed);
        Assert.False(s.Failed);
        Assert.False(s.Unverified);
        Assert.False(s.Overridden);
        Assert.True(s.NeedsNotice);
    }

    [Fact]
    public void Parse_TurnsTheEntrypointsEmptyStringsIntoNulls()
    {
        var s = MakeMkvInstallStatusStore.Parse(Failed)!;
        Assert.True(s.Failed);
        Assert.Null(s.Verified);
        Assert.Equal("9.9.9", s.Requested);
        Assert.True(s.Overridden);
        Assert.True(s.NeedsNotice);

        var first = MakeMkvInstallStatusStore.Parse(
            """{"result":"failed","requested":"9.9.9","installed":"","previous":"","pinned":"2.0.0","verified":"","message":"x","at":"2026-11-29T11:00:00Z"}""")!;
        Assert.Null(first.Installed);
        Assert.Null(first.Previous);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"installed":"2.0.0"}""")]
    [InlineData("[]")]
    public void Parse_IgnoresAnythingThatIsntARecord(string json) => Assert.Null(MakeMkvInstallStatusStore.Parse(json));

    [Fact]
    public void Unverified_OnlyForABuildThisStartInstalled()
    {
        var s = MakeMkvInstallStatusStore.Parse(Updated)! with { Verified = MakeMkvInstallStatus.VerifiedNone };
        Assert.True(s.Unverified);
        Assert.False((s with { Result = MakeMkvInstallStatus.ResultFailed }).Unverified);
    }

    [Fact]
    public void Unchanged_NeedsNoNotice()
    {
        var s = MakeMkvInstallStatusStore.Parse(Updated)! with { Result = MakeMkvInstallStatus.ResultUnchanged };
        Assert.False(s.NeedsNotice);
    }

    [Fact]
    public void Read_IsNullWithoutAFile() => Assert.Null(new MakeMkvInstallStatusStore(FilePath).Read());

    [Fact]
    public void Read_PicksUpANewRecord()
    {
        var store = new MakeMkvInstallStatusStore(FilePath);
        File.WriteAllText(FilePath, Updated);
        Assert.Equal(MakeMkvInstallStatus.ResultUpdated, store.Read()!.Result);

        // The next container start writes a new record (a different size, so the cache can't hide it).
        File.WriteAllText(FilePath, Failed);
        Assert.Equal(MakeMkvInstallStatus.ResultFailed, store.Read()!.Result);
    }

    [Fact]
    public void Dismiss_IsRecordedInTheFileAndRaisesChanged()
    {
        File.WriteAllText(FilePath, Updated);
        var store = new MakeMkvInstallStatusStore(FilePath);
        var changed = 0;
        store.Changed += () => changed++;

        store.Dismiss();

        Assert.Equal(1, changed);
        Assert.True(store.Read()!.Seen);
        Assert.False(store.Read()!.NeedsNotice);
        // A fresh store (after a restart that changed nothing) still sees it dismissed, with the record intact.
        var reread = new MakeMkvInstallStatusStore(FilePath).Read()!;
        Assert.True(reread.Seen);
        Assert.Equal("MakeMKV updated 1.18.1 → 2.0.0 on restart.", reread.Message);
        Assert.Equal("1.18.1", reread.Previous);
        // The computed flags aren't written back into the file.
        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.False(doc.RootElement.TryGetProperty("needsNotice", out _));
    }

    [Fact]
    public void Dismiss_WithoutARecordDoesNothing()
    {
        var store = new MakeMkvInstallStatusStore(FilePath);
        var changed = 0;
        store.Changed += () => changed++;
        store.Dismiss();
        Assert.Equal(0, changed);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void ANewInstallAfterADismissalNeedsANoticeAgain()
    {
        File.WriteAllText(FilePath, Updated);
        var store = new MakeMkvInstallStatusStore(FilePath);
        store.Dismiss();
        File.WriteAllText(FilePath, Failed);  // the entrypoint rewrites the file, without "seen"
        Assert.True(store.Read()!.NeedsNotice);
    }

    [Fact]
    public void StatusJson_CarriesTheInstallUnderHealth()
    {
        var install = StatusMakeMkvInstall.From(MakeMkvInstallStatusStore.Parse(Failed));
        var status = StatusComposer.Compose("1.0.0", new StatusHealth(true, true, install), [], [], [],
            new StatusReleaseCounts(0, 0, 0, 0), DateTimeOffset.UtcNow);

        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        var json = doc.RootElement.GetProperty("health").GetProperty("makeMkvInstall");
        Assert.Equal("failed", json.GetProperty("result").GetString());
        Assert.Equal("9.9.9", json.GetProperty("requested").GetString());
        Assert.Equal("2.0.0", json.GetProperty("installed").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("verified").ValueKind);
        Assert.StartsWith("Couldn't install MakeMKV 9.9.9", json.GetProperty("message").GetString());
        Assert.False(json.TryGetProperty("seen", out _));
    }

    [Fact]
    public void StatusJson_HasANullInstallOutsideDocker()
    {
        var status = StatusComposer.Compose("1.0.0", new StatusHealth(true, true), [], [], [],
            new StatusReleaseCounts(0, 0, 0, 0), DateTimeOffset.UtcNow);
        using var doc = JsonDocument.Parse(StatusJson.Serialize(status));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("health").GetProperty("makeMkvInstall").ValueKind);
    }
}
