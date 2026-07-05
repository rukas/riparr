using Microsoft.Win32;

namespace Riparr.Infrastructure.MakeMkv;

/// <summary>
/// Reads/writes MakeMKV's <c>app_DefaultSelectionString</c> — the only reliable way to control
/// track selection for <c>makemkvcon</c> (per-track CLI selection doesn't exist and
/// <c>--profile</c> is deprecated). makemkvcon reads the value at process start, and Riparr rips
/// serially (one title per process), so the rip path sets an exact per-title rule just before
/// spawning and restores the previous value right after.
/// Windows stores it in the registry (<c>HKCU\Software\MakeMKV</c>); Linux/macOS in
/// <c>~/.MakeMKV/settings.conf</c>.
/// </summary>
public static class MakeMkvSelectionSettings
{
    public const string Key = "app_DefaultSelectionString";
    private const string WindowsSubKey = @"Software\MakeMKV";

    /// <summary>The current rule, or <c>null</c> when unset (MakeMKV then uses its built-in default).</summary>
    public static string? ReadRule()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsSubKey);
            return key?.GetValue(Key) as string;
        }

        var path = SettingsConfPath();
        if (!File.Exists(path)) return null;
        return MakeMkvSettingsFile.ReadValue(File.ReadAllText(path), Key);
    }

    /// <summary>Set the rule; <c>null</c> removes it (restoring "not configured").</summary>
    public static void WriteRule(string? rule)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(WindowsSubKey)
                ?? throw new InvalidOperationException($@"Cannot open HKCU\{WindowsSubKey}.");
            if (rule is null) key.DeleteValue(Key, throwOnMissingValue: false);
            else key.SetValue(Key, rule);
            return;
        }

        var path = SettingsConfPath();
        var content = File.Exists(path) ? File.ReadAllText(path) : "";
        var updated = rule is null
            ? MakeMkvSettingsFile.Remove(content, Key)
            : MakeMkvSettingsFile.Upsert(content, Key, rule);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, updated);
    }

    private static string SettingsConfPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".MakeMKV", "settings.conf");
}
