using Riparr.Core.Releases;

namespace Riparr.Tests;

// RipSetPlanner.AssignDiscNumber - content-hash slot, catalogue free-slot fallback, Track-B sequential.
public class RipSetPlannerTests
{
    [Fact]
    public void PrefersContentHashSlotWhenFreeAndInRange()
    {
        // Disc 2 of a 3-disc set, matched by content hash → slot 2 (the old code forced disc 1 here).
        Assert.Equal(2, RipSetPlanner.AssignDiscNumber(preferredSlot: 2, catalogCount: 3, usedSlots: [1]));
    }

    [Fact]
    public void SkipsTakenPreferredSlotToLowestFree()
    {
        // Content hash says slot 1 but it's already ripped → next free catalogue slot.
        Assert.Equal(2, RipSetPlanner.AssignDiscNumber(preferredSlot: 1, catalogCount: 3, usedSlots: [1]));
    }

    [Fact]
    public void NoPreferredUsesLowestFreeCatalogueSlot()
    {
        Assert.Equal(3, RipSetPlanner.AssignDiscNumber(preferredSlot: null, catalogCount: 3, usedSlots: [1, 2]));
        Assert.Equal(1, RipSetPlanner.AssignDiscNumber(preferredSlot: null, catalogCount: 3, usedSlots: []));
    }

    [Fact]
    public void PreferredOutOfRangeOrNonPositiveIsIgnored()
    {
        Assert.Equal(1, RipSetPlanner.AssignDiscNumber(preferredSlot: 5, catalogCount: 3, usedSlots: []));
        Assert.Equal(1, RipSetPlanner.AssignDiscNumber(preferredSlot: 0, catalogCount: 2, usedSlots: []));
    }

    [Fact]
    public void CatalogueExhaustedFallsToSequential()
    {
        Assert.Equal(3, RipSetPlanner.AssignDiscNumber(preferredSlot: null, catalogCount: 2, usedSlots: [1, 2]));
    }

    [Fact]
    public void UnmatchedSetIsSequential()
    {
        Assert.Equal(1, RipSetPlanner.AssignDiscNumber(preferredSlot: null, catalogCount: null, usedSlots: []));
        Assert.Equal(3, RipSetPlanner.AssignDiscNumber(preferredSlot: null, catalogCount: null, usedSlots: [1, 2]));
    }
}
