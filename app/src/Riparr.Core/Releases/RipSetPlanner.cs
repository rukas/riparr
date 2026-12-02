namespace Riparr.Core.Releases;

/// <summary>
/// Decides the 1-based disc number to assign when ripping a disc of a (possibly multi-disc) release.
/// Prefers the content-hash-derived catalogue slot; falls back to the lowest free slot within the known
/// catalogue, then to the next sequential number for an unmatched / uncatalogued set. Pure and
/// deterministic so the multi-disc slotting is unit-testable - this is where the old "every disc maps to
/// catalogue index 0" bug lived (the scan always passed <c>discIndex = 0</c>).
/// </summary>
public static class RipSetPlanner
{
    /// <param name="preferredSlot">The content-hash-matched catalogue slot (1-based), or <c>null</c>.</param>
    /// <param name="catalogCount">Authoritative disc count for a matched release, or <c>null</c> when unknown.</param>
    /// <param name="usedSlots">Disc numbers already assigned to other discs of this release.</param>
    public static int AssignDiscNumber(int? preferredSlot, int? catalogCount, IEnumerable<int> usedSlots)
    {
        var used = usedSlots.ToHashSet();

        // 1. The content-hash slot, when it's a real slot, within the catalogue, and not already taken.
        if (preferredSlot is int slot && slot >= 1 && !used.Contains(slot)
            && (catalogCount is not int cc || slot <= cc))
        {
            return slot;
        }

        // 2. Lowest free slot within the known catalogue.
        if (catalogCount is int count && count >= 1)
        {
            for (var i = 1; i <= count; i++)
                if (!used.Contains(i)) return i;
        }

        // 3. Uncatalogued set (or catalogue exhausted): next sequential number.
        return used.Count == 0 ? 1 : used.Max() + 1;
    }
}
