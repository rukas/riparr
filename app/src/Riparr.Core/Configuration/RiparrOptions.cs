namespace Riparr.Core.Configuration;

/// <summary>
/// Strongly-typed app configuration, bound from the <c>Riparr</c> section (appsettings + env
/// overrides for Docker, e.g. <c>Riparr__MakeMkv__ExecutablePath</c>). Defaults mirror the constants
/// and parameters at the top of Rip-Disc.ps1.
/// </summary>
public sealed class RiparrOptions
{
    public const string SectionName = "Riparr";

    public MakeMkvOptions MakeMkv { get; set; } = new();
    public OutputOptions Output { get; set; } = new();
    public DiscDbOptions DiscDb { get; set; } = new();
    public NamingOptions Naming { get; set; } = new();

    /// <summary>
    /// Folder for app state (the SQLite job-history DB, the settings overrides file). Relative paths
    /// resolve against the working directory. Docker should map a volume here to persist across
    /// container recreation (e.g. <c>Riparr__DataPath=/config</c>).
    /// </summary>
    public string DataPath { get; set; } = "data";
}

public sealed class MakeMkvOptions
{
    /// <summary>
    /// Path to <c>makemkvcon</c>. When unset, the client resolves it per platform
    /// (<c>makemkvcon64.exe</c> on Windows, <c>makemkvcon</c> on Linux).
    /// </summary>
    public string? ExecutablePath { get; set; }

    /// <summary>MakeMKV <c>--minlength</c> in seconds. Ports the script's <c>-MinLength</c> (default 20).</summary>
    public int MinLengthSeconds { get; set; } = 20;
}

public sealed class OutputOptions
{
    /// <summary>Root output folder. Ports the script's <c>-OutputPath</c> default; Docker maps <c>/output</c>.</summary>
    public string BasePath { get; set; } = "Output";
}

public sealed class DiscDbOptions
{
    public string ApiUrl { get; set; } = "https://thediscdb.com/graphql/";
    public string ImageBaseUrl { get; set; } = "https://thediscdb.com/images/";
}
