namespace Riparr.Core.Releases;

/// <summary>
/// The disc number (1-based) of a TheDiscDB disc. TheDiscDB numbers a release's discs from 1, but older
/// fixtures and entries count from 0, so a release with a disc 0 is read as 0-based.
/// </summary>
public static class CatalogDiscNumber
{
    public static int For(int index, IEnumerable<int> releaseIndexes) =>
        releaseIndexes.Contains(0) ? index + 1 : index;
}
