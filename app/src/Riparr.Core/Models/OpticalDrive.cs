namespace Riparr.Core.Models;

/// <summary>
/// An optical drive available to the host. <see cref="Index"/> is the position in the
/// platform-sorted drive list (the value MakeMKV addresses as <c>disc:N</c>); <see cref="Name"/> is
/// a human-facing identifier (a Windows drive letter like <c>D:</c> or a Linux node like
/// <c>/dev/sr0</c>).
/// </summary>
public sealed record OpticalDrive(int Index, string Name, string? Description = null);
