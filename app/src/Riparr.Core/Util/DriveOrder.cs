namespace Riparr.Core.Util;

/// <summary>
/// The drive board's ordering rules, kept apart from the monitor so they're testable on their own:
/// drives with a saved place (by hardware id) come first in that order; the rest - never placed, or with
/// no hardware id to key a place by - follow by MakeMKV drive index, so a newly plugged-in drive lands
/// at the end.
/// </summary>
public static class DriveOrder
{
    /// <summary>Sort <paramref name="drives"/> by the saved <paramref name="order"/>, then by drive index.</summary>
    public static IReadOnlyList<T> Sort<T>(
        IEnumerable<T> drives, Func<T, string?> hardwareId, Func<T, int> driveIndex, IReadOnlyList<string> order)
    {
        var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in order) place.TryAdd(id, place.Count);

        return drives
            .OrderBy(d => hardwareId(d) is { } id && place.TryGetValue(id, out var p) ? p : int.MaxValue)
            .ThenBy(driveIndex)
            .ToList();
    }

    /// <summary>
    /// The saved order after the board was rearranged to <paramref name="board"/> (the hardware ids of the
    /// drives on it, in their new order). Drives not on the board keep their places in
    /// <paramref name="saved"/>; the board's drives fill the places the board's saved drives held, in the
    /// new order, and any left over (placed for the first time) go at the end.
    /// </summary>
    public static IReadOnlyList<string> Merge(IReadOnlyList<string> saved, IReadOnlyList<string> board)
    {
        var onBoard = new HashSet<string>(board, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new Queue<string>(board.Where(seen.Add));
        seen.Clear();

        List<string> merged = [];
        foreach (var id in saved)
        {
            if (!seen.Add(id)) continue;
            if (!onBoard.Contains(id)) merged.Add(id);
            else if (next.Count > 0) merged.Add(next.Dequeue());
        }
        merged.AddRange(next);
        return merged;
    }

    /// <summary>A copy of <paramref name="items"/> with the item at <paramref name="from"/> moved to
    /// <paramref name="to"/> (clamped to the list).</summary>
    public static List<T> Move<T>(IReadOnlyList<T> items, int from, int to)
    {
        var list = items.ToList();
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(Math.Clamp(to, 0, list.Count), item);
        return list;
    }
}
