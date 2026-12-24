using System.Collections.Generic;

namespace InstantEdit.Studio.Models;

/// <summary>Where on a row a drag is held: on the row itself, to go into it, or at its upper or lower edge, to go before or after it.</summary>
internal enum DropAt { Into, Before, After }

/// <summary>Working out a drop between rows. Dalamud-free.</summary>
internal static class DropPlaces
{
    /// <summary>The part of a row's height at each edge that means "between the rows".</summary>
    private const float Edge = 0.28f;

    public static DropAt At(float top, float bottom, float y)
    {
        float edge = (bottom - top) * Edge;
        return y < top + edge ? DropAt.Before : y > bottom - edge ? DropAt.After : DropAt.Into;
    }

    /// <summary>How many places an entry at <paramref name="from"/> moves so that it lands at <paramref name="insert"/>, a place counted with the entry still in the list.</summary>
    public static int Delta(int from, int insert) => (insert > from ? insert - 1 : insert) - from;

    /// <summary>Puts an entry of the list just before or after another one of it. False when it was there already.</summary>
    public static bool Put<T>(List<T> list, T entry, T beside, DropAt at)
    {
        int from = list.IndexOf(entry), other = list.IndexOf(beside);
        if (from < 0 || other < 0)
            return false;
        int delta = Delta(from, at == DropAt.After ? other + 1 : other);
        if (delta == 0 || from == other)
            return false;
        list.RemoveAt(from);
        list.Insert(from + delta, entry);
        return true;
    }
}
