using Riparr.Core.Models;

namespace Riparr.Core.Evidence;

/// <summary>Reads the <see cref="DiscHints"/> for a disc of the given type. Never throws: any failure
/// (odd files, a disc ejected mid-read) yields fewer hints or <c>null</c>.</summary>
public static class DiscHintsReader
{
    public static DiscHints? Read(IDiscFileSource source, DiscMediaType type)
    {
        try
        {
            return type switch
            {
                DiscMediaType.Dvd => DvdNavigationReader.Read(source) is { } dvd ? new DiscHints(Dvd: dvd) : null,
                DiscMediaType.BluRay or DiscMediaType.UhdBluRay =>
                    BluRayHintsReader.Read(source) is { } bd ? new DiscHints(BluRay: bd) : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or IndexOutOfRangeException or InvalidOperationException)
        {
            return null;
        }
    }
}
