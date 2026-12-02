namespace Riparr.Core.Abstractions;

/// <summary>
/// Persists user-editable settings as flat key/value rows in SQLite - one row per changed setting, keyed
/// by the config sub-key under the <c>Riparr</c> section (e.g. <c>Output:MoviesPath</c>,
/// <c>Tracks:PreferredAudioLanguages</c>). Values are stored as strings, exactly as a configuration
/// provider yields them, so the binder converts them onto <c>RiparrOptions</c> unchanged.
///
/// <para>A missing row means "not set" - the effective value falls back to appsettings/defaults. This is
/// deliberately sparse so per-field auto-save writes a single row (no read-modify-write of a whole blob,
/// so two quick edits can't clobber each other) and so "the user changed this" is distinguishable from
/// "never touched". Bootstrap config (<c>DataPath</c>, <c>Mock</c>) is never stored here - it's read
/// before this store's database can be opened.</para>
/// </summary>
public interface ISettingsStore
{
    /// <summary>Every stored setting, keyed by config sub-key (no <c>Riparr:</c> prefix). Case-insensitive.</summary>
    IReadOnlyDictionary<string, string> GetAll();

    /// <summary>Insert or replace one setting (by sub-key).</summary>
    void Set(string key, string value);

    /// <summary>Remove one setting (no-op if absent), reverting it to the appsettings/default value.</summary>
    void Remove(string key);
}
