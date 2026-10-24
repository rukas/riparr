namespace Riparr.Core.Abstractions;

/// <summary>
/// The saved drive numbers: every physical drive Riparr has seen, on this server or on an agent, with the
/// number it was given. Numbers are handed out once and never reused, so a drive keeps its number through
/// replugs, letter changes, restarts and its agent going offline. See <c>DriveRegistry</c>.
/// </summary>
public interface IDriveRegistryStore
{
    /// <summary>Every registration.</summary>
    IReadOnlyList<DriveRegistration> GetAll();

    /// <summary>Save a new registration.</summary>
    void Add(DriveRegistration registration);
}

/// <summary>
/// One drive's number. <paramref name="SourceId"/> is the machine (<c>"local"</c> or an agent id) and
/// <paramref name="Key"/> identifies the drive there (its hardware id, else <c>name:</c> + its letter or
/// node). <paramref name="HardwareId"/> is the id the rest of Riparr sees: the drive's own, or with the
/// agent's name in front when another machine registered that id first. Null for a drive with none.
/// </summary>
public sealed record DriveRegistration(int Index, string SourceId, string Key, string? HardwareId);
