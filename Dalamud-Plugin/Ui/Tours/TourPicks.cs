namespace InstantEdit.Ui.Tours;

/// <summary> Which row of your character the tours that edit point at. Dalamud-free. </summary>
internal static class TourPicks
{
    /// <summary> The gear slots an edit shows best on, best first. Never a weapon, an accessory or a feature. </summary>
    public static readonly string[] Slots = ["Body", "Legs", "Hands", "Feet", "Head"];

    /// <summary>
    /// The row to point at: the item in the best slot that has a row <paramref name="rank"/> takes (0 or more), and its lowest
    /// ranked row, the first of equals. Items are (slot, rows) pairs; a rank below 0 leaves the row out. Null for none.
    /// </summary>
    public static T? Row<T>(IEnumerable<(string Slot, IEnumerable<T> Rows)> items, Func<T, int> rank) where T : class
    {
        T? best = null;
        var bestSlot = Slots.Length;
        foreach (var (slot, rows) in items)
        {
            var at = Array.IndexOf(Slots, slot);
            if (at < 0 || at >= bestSlot)
                continue;
            T? pick = null;
            var pickRank = int.MaxValue;
            foreach (var row in rows)
                if (rank(row) is var r and >= 0 && r < pickRank)
                    (pick, pickRank) = (row, r);
            if (pick is not null)
                (best, bestSlot) = (pick, at);
        }
        return best;
    }
}
