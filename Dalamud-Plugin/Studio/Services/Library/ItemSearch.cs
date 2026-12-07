using System;
using System.Globalization;

namespace InstantEdit.Studio.Services.Library;

/// <summary>The item browser's name search. Dalamud-free.</summary>
internal static class ItemSearch
{
    /// <summary>Whether every word of the query is in the text, in any order and ignoring case: "neo fen" finds "Neo-Ishgardian Gloves of Fending".</summary>
    public static bool Matches(string text, string query)
    {
        foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!text.Contains(word, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>Reads a set and variant search such as "630-1" or "0630-1".</summary>
    public static bool TryParseSetVariant(string query, out ushort set, out ushort variant)
    {
        variant = 0;
        var dash = query.IndexOf('-');
        set = 0;
        return dash > 0
            && ushort.TryParse(query.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out set)
            && ushort.TryParse(query.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out variant);
    }
}
