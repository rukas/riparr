using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Drives;

/// <summary>
/// One machine's drives and the MakeMKV that reads them: this server's own (the platform drive service and
/// <c>makemkvcon</c>), or a Riparr Agent's. Both services address drives by the machine's own index.
/// </summary>
public sealed record DriveSource(string Id, string Name, IDriveService Drives, IMakeMkvClient MakeMkv)
{
    /// <summary>What this server's own drives are called on the board and in health.</summary>
    public const string LocalName = "Server";

    /// <summary>This server's own drives.</summary>
    public static DriveSource Local(IDriveService drives, IMakeMkvClient makeMkv) =>
        new(OpticalDrive.LocalSource, LocalName, drives, makeMkv);
}

/// <summary>
/// The machines whose drives Riparr can use: this server (unless <c>Drives:Local</c> is off) and every agent
/// that has connected since startup. An agent stays listed once seen, so its drives keep their places on the
/// board while it's offline.
/// </summary>
public sealed class DriveSourceCatalog(DriveSource? local)
{
    private readonly object _gate = new();
    private readonly List<DriveSource> _agents = [];

    /// <summary>Raised when an agent is added or replaced.</summary>
    public event Action? Changed;

    /// <summary>This server's own drives, or null when local drives are off.</summary>
    public DriveSource? LocalSource => local;

    /// <summary>Every source, this server first, then agents in the order they first connected.</summary>
    public IReadOnlyList<DriveSource> GetSources()
    {
        lock (_gate) return local is null ? [.. _agents] : [local, .. _agents];
    }

    /// <summary>Drop an agent's source (it was revoked): its drives leave the board.</summary>
    public void Remove(string id)
    {
        lock (_gate) _agents.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        Changed?.Invoke();
    }

    /// <summary>Add an agent's source, or replace the one with the same id.</summary>
    public void AddOrReplace(DriveSource source)
    {
        lock (_gate)
        {
            var at = _agents.FindIndex(s => string.Equals(s.Id, source.Id, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) _agents[at] = source;
            else _agents.Add(source);
        }
        Changed?.Invoke();
    }
}
