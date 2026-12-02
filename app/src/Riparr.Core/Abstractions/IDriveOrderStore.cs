namespace Riparr.Core.Abstractions;

/// <summary>
/// The user's order for the drive board (dragged on the scan page), as a list of
/// <see cref="Models.OpticalDrive.HardwareId"/>s - like <see cref="IDriveAliasStore"/>, keyed by the
/// hardware id because drive letters, device nodes and MakeMKV indexes move when USB drives are replugged.
/// Ids of drives that aren't plugged in right now stay in the list, so they come back in their place.
/// </summary>
public interface IDriveOrderStore
{
    /// <summary>The saved order, first drive first. Empty until the user reorders.</summary>
    IReadOnlyList<string> GetOrder();

    /// <summary>Replace the saved order (duplicates, compared case-insensitively, keep their first place).</summary>
    void SetOrder(IReadOnlyList<string> hardwareIds);
}
