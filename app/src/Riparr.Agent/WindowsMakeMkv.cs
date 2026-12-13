using System.Diagnostics;
using Microsoft.Win32;
using Riparr.Agent.Core;
using Riparr.Core.Agents;

namespace Riparr.Agent;

/// <summary>
/// This PC's MakeMKV: where it is, its version, and its registration key. MakeMKV keeps the key in the
/// signed-in user's registry (<c>HKCU\Software\MakeMKV\app_Key</c>), the same place its own app reads, so a
/// key entered here or in MakeMKV is seen by both. The server's MakeMKV (if it has one) is separate.
/// </summary>
public static class WindowsMakeMkv
{
    private const string SubKey = @"Software\MakeMKV";
    private const string KeyValue = "app_Key";

    public const string DefaultPath = @"C:\Program Files (x86)\MakeMKV\makemkvcon64.exe";

    /// <summary>The configured path, or MakeMKV's default install location.</summary>
    public static string Resolve(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultPath : configured.Trim();

    /// <summary>What the hello reports. Never the key itself.</summary>
    public static MakeMkvInstall Install(string? configured)
    {
        var path = Resolve(configured);
        var present = File.Exists(path);
        return new MakeMkvInstall(present, present ? Version(path) : null, !string.IsNullOrEmpty(ReadKey()));
    }

    // makemkvcon64.exe carries MakeMKV's version in its file version ("1.18.1").
    private static string? Version(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? ReadKey()
    {
        using var key = Registry.CurrentUser.OpenSubKey(SubKey);
        return key?.GetValue(KeyValue) as string;
    }

    /// <summary>Set MakeMKV's registration key; blank removes it.</summary>
    public static void WriteKey(string? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SubKey)
            ?? throw new InvalidOperationException(@"Can't open HKCU\Software\MakeMKV.");
        if (string.IsNullOrWhiteSpace(value)) key.DeleteValue(KeyValue, throwOnMissingValue: false);
        else key.SetValue(KeyValue, value.Trim(), RegistryValueKind.String);
    }
}

/// <summary>"Start with Windows": a Run entry for the signed-in user, launching the agent to the tray.</summary>
public static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RiparrAgent";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(ValueName, Command(Environment.ProcessPath!));
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>
    /// When Start with Windows launches another copy of the agent that's gone or an older release (a newer
    /// download was run from somewhere else, usually Downloads), launch this copy instead. Returns the copy it
    /// replaced, or null when nothing changed. A dev build ("0.1.0") never takes over from a release.
    /// </summary>
    public static string? AdoptIfNewer()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(ValueName) is not string command || Environment.ProcessPath is not { } self) return null;
        var target = ExePath(command);
        if (target is null || string.Equals(target, self, StringComparison.OrdinalIgnoreCase)) return null;
        if (File.Exists(target) && !AgentVersions.IsOutdated(ProductVersion(target), ProductVersion(self))) return null;
        key.SetValue(ValueName, Command(self));
        return target;
    }

    private static string Command(string exe) => $"\"{exe}\" --tray";

    // The exe in a Run command: "C:\path\RiparrAgent.exe" --tray.
    internal static string? ExePath(string command)
    {
        command = command.Trim();
        if (!command.StartsWith('"')) return command.Split(' ', 2)[0] is { Length: > 0 } bare ? bare : null;
        var end = command.IndexOf('"', 1);
        return end > 1 ? command[1..end] : null;
    }

    private static string? ProductVersion(string exe)
    {
        try { return FileVersionInfo.GetVersionInfo(exe).ProductVersion; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
