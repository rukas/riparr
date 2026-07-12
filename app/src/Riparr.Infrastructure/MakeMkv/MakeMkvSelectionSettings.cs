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

    // Sidecar file written while a rip owns the selection string. Its existence is the signal that a rip
    // was in flight; its contents are the value to restore. This is what lets startup reconciliation tell
    // a rule stranded by a mid-rip kill apart from one the user deliberately set in the MakeMKV GUI.
    private const string BackupFileName = ".makemkv-selection.bak";
    private const string UnsetMarker = "UNSET";       // previous value was "not configured"
    private const string SetMarkerPrefix = "SET\n";   // previous value follows

    /// <summary>The path of the crash-recovery sidecar under the app's data dir.</summary>
    public static string BackupPath(string dataPath) =>
        Path.Combine(Path.GetFullPath(dataPath), BackupFileName);

    /// <summary>
    /// Snapshot the current rule to <paramref name="backupPath"/>, then write <paramref name="rule"/>.
    /// Pair every call with <see cref="RestoreAndClearBackup"/> (in a <c>finally</c>); if the process is
    /// killed in between, the sidecar survives and startup reconciliation restores the snapshot.
    /// </summary>
    public static void BackupAndWrite(string rule, string backupPath)
    {
        var previous = ReadRule();
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        File.WriteAllText(backupPath, EncodeBackup(previous));
        WriteRule(rule);
    }

    /// <summary>
    /// If <paramref name="backupPath"/> exists, restore the snapshotted rule (or clear it, if none was
    /// set) and delete the sidecar. No-op when there's no sidecar. Safe to call at startup and in a rip's
    /// <c>finally</c> alike — it's how a stranded rule from an interrupted rip is undone.
    /// </summary>
    public static void RestoreAndClearBackup(string backupPath)
    {
        if (!File.Exists(backupPath)) return;

        WriteRule(DecodeBackup(File.ReadAllText(backupPath)));
        File.Delete(backupPath);
    }

    /// <summary>Serialize a snapshotted previous rule to the sidecar's contents (pure).</summary>
    public static string EncodeBackup(string? previous) =>
        previous is null ? UnsetMarker : SetMarkerPrefix + previous;

    /// <summary>
    /// The rule to restore from sidecar <paramref name="content"/>: the saved value for a <c>SET</c>
    /// snapshot, or <c>null</c> (clear) for <c>UNSET</c> — and for anything unrecognized, where clearing
    /// is the safe default (pure).
    /// </summary>
    public static string? DecodeBackup(string content) =>
        content.StartsWith(SetMarkerPrefix, StringComparison.Ordinal)
            ? content[SetMarkerPrefix.Length..]
            : null;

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
