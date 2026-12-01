using System.Text.Json;
using Microsoft.Extensions.Options;
using Riparr.Core.Configuration;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.MakeMkv;

/// <summary>
/// Reads the Docker entrypoint's record of the last MakeMKV install (<c>{DataPath}/makemkv-install.json</c>; see
/// <see cref="MakeMkvInstallStatus"/>) and records the user dismissing its notice. <see cref="Read"/> is null when
/// there's no record, which outside Docker is always. The file only changes when the container starts, so it's
/// re-read only when its timestamp or size moves.
/// </summary>
public sealed class MakeMkvInstallStatusStore
{
    public const string FileName = "makemkv-install.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<string> _path;
    private readonly Lock _lock = new();
    private (DateTime Written, long Length, MakeMkvInstallStatus? Status)? _cache;
    private DateTimeOffset? _dismissedAt;
    private bool _dismissedWithoutRecord;

    public MakeMkvInstallStatusStore(IOptionsMonitor<RiparrOptions> options)
        : this(() => Path.Combine(Path.GetFullPath(options.CurrentValue.DataPath), FileName)) { }

    public MakeMkvInstallStatusStore(string path) : this(() => path) { }

    private MakeMkvInstallStatusStore(Func<string> path) => _path = path;

    /// <summary>Raised after <see cref="Dismiss"/>, so every open page can drop the notice.</summary>
    public event Action? Changed;

    /// <summary>True in the Docker image, where Riparr installs MakeMKV itself and the version can be chosen.</summary>
    public static bool InContainer =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);

    public MakeMkvInstallStatus? Read()
    {
        var path = _path();
        lock (_lock)
        {
            var status = ReadFile(path);
            // A dismissal the file couldn't record (read-only /config) still holds until the next install.
            if (status is { Seen: false } && _dismissedWithoutRecord && status.At == _dismissedAt)
                status = status with { Seen = true };
            return status;
        }
    }

    /// <summary>Records that the user has seen the current notice, so it isn't shown again.</summary>
    public void Dismiss()
    {
        var path = _path();
        lock (_lock)
        {
            if (ReadFile(path) is not { Seen: false } status) return;
            _dismissedAt = status.At;
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(status with { Seen = true }, Json));
                File.Move(tmp, path, overwrite: true);
                _dismissedWithoutRecord = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _dismissedWithoutRecord = true;
            }
            _cache = null;
        }
        Changed?.Invoke();
    }

    private MakeMkvInstallStatus? ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _cache = null;
                return null;
            }
            if (_cache is { } c && c.Written == info.LastWriteTimeUtc && c.Length == info.Length) return c.Status;
            var status = Parse(File.ReadAllText(path));
            _cache = (info.LastWriteTimeUtc, info.Length, status);
            return status;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The record in <paramref name="json"/>, with the entrypoint's empty strings as nulls; null when it
    /// isn't one.</summary>
    public static MakeMkvInstallStatus? Parse(string json)
    {
        try
        {
            var s = JsonSerializer.Deserialize<MakeMkvInstallStatus>(json, Json);
            if (s is null || string.IsNullOrWhiteSpace(s.Result)) return null;
            return s with
            {
                Requested = Blank(s.Requested),
                Installed = Blank(s.Installed),
                Previous = Blank(s.Previous),
                Pinned = Blank(s.Pinned),
                Verified = Blank(s.Verified),
                Message = Blank(s.Message),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
