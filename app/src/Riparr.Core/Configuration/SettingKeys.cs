namespace Riparr.Core.Configuration;

/// <summary>
/// Helpers for translating a settings sub-key (e.g. <c>Output:MoviesPath</c>) to the environment variable
/// that overrides it, and for detecting when that override is present. When an env var is set it wins over
/// the DB value (it sits above the SQLite config source), so the /settings page renders that field
/// read-only and names the variable rather than letting the user edit a value that would be ignored.
/// </summary>
public static class SettingKeys
{
    /// <summary>The environment variable name for a settings sub-key, using the default double-underscore
    /// hierarchy separator (e.g. <c>Output:MoviesPath</c> → <c>Riparr__Output__MoviesPath</c>).</summary>
    public static string EnvVarName(string subKey) =>
        $"{RiparrOptions.SectionName}__{subKey.Replace(":", "__")}";

    /// <summary>Whether an environment variable currently overrides (and therefore locks) this setting. A blank
    /// variable doesn't count: the configuration skips it too (Unraid passes template variables left empty).</summary>
    public static bool IsEnvLocked(string subKey) =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVarName(subKey)));
}
