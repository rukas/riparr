namespace Riparr.Core.Abstractions;

/// <summary>
/// User-given names for optical drives ("Living room", "Top bay"), keyed by the drive's
/// <see cref="Models.OpticalDrive.HardwareId"/> rather than its drive letter or device node — those move
/// when a USB enclosure is replugged or drives are added, the hardware id doesn't.
/// </summary>
public interface IDriveAliasStore
{
    /// <summary>Every alias, keyed by hardware id (case-insensitive).</summary>
    IReadOnlyDictionary<string, string> GetAll();

    /// <summary>Set a drive's alias; a null or blank alias removes it.</summary>
    void Set(string hardwareId, string? alias);
}
