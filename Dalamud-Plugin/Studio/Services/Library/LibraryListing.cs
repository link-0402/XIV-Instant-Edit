using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Library;

/// <summary>What the library is sorted by, in the order the Sort box lists them. Saved in the settings by number.</summary>
public enum LibraryOrder { Name, Changed, Author, Size, Added, Configured }

/// <summary>How the library lists its mods: the order, copies of one mod side by side, and the dates shown. Dalamud-free.</summary>
internal static class LibraryListing
{
    /// <summary>The direction a sort starts in: newest and biggest first, names from A.</summary>
    public static bool StartsDescending(LibraryOrder order) => order is not (LibraryOrder.Name or LibraryOrder.Author);

    /// <summary>
    /// The mods in order. Mods whose size or date isn't known come last in both directions, and mods that tie are
    /// listed by name.
    /// </summary>
    public static IEnumerable<InstalledMod> Sort(IEnumerable<InstalledMod> mods, LibraryOrder order, bool descending,
        IReadOnlyDictionary<string, long>? sizes = null)
    {
        var sorted = order switch
        {
            LibraryOrder.Name       => By(mods, m => m.Name, StringComparer.OrdinalIgnoreCase, descending),
            LibraryOrder.Author     => By(mods, m => m.Author, StringComparer.OrdinalIgnoreCase, descending),
            LibraryOrder.Size       => Known(m => sizes != null && sizes.TryGetValue(m.FolderName, out var size) ? size : -1),
            LibraryOrder.Added      => Known(m => Ticks(m.Added)),
            LibraryOrder.Configured => Known(m => Ticks(m.Configured)),
            _                       => Known(m => Ticks(m.LastWrite)),
        };
        return sorted.ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.FolderName, StringComparer.OrdinalIgnoreCase);

        IOrderedEnumerable<InstalledMod> Known(Func<InstalledMod, long> value)
        {
            var knownFirst = mods.OrderBy(m => value(m) < 0);
            return descending ? knownFirst.ThenByDescending(value) : knownFirst.ThenBy(value);
        }

        static long Ticks(DateTime date) => date == default ? -1 : date.Ticks;
    }

    private static IOrderedEnumerable<InstalledMod> By(IEnumerable<InstalledMod> mods, Func<InstalledMod, string> value, StringComparer comparer, bool descending)
        => descending ? mods.OrderByDescending(value, comparer) : mods.OrderBy(value, comparer);

    /// <summary>
    /// Only the mods installed more than once, identical ones side by side where the first of them sorts, the one
    /// added first leading its set.
    /// </summary>
    public static IEnumerable<InstalledMod> BySet(IEnumerable<InstalledMod> mods, IReadOnlyDictionary<string, IReadOnlyList<string>> copiesOf)
        => mods.Where(m => copiesOf.ContainsKey(m.FolderName))
            .GroupBy(m => SetOf(m.FolderName, copiesOf), StringComparer.OrdinalIgnoreCase)
            .SelectMany(set => set.OrderBy(m => m.Added == default).ThenBy(m => m.Added).ThenBy(m => m.FolderName, StringComparer.OrdinalIgnoreCase));

    /// <summary>How many sets of identical mods the listed ones belong to, and how many mods those sets have too many.</summary>
    public static (int Sets, int Extra) CountSets(IEnumerable<InstalledMod> mods, IReadOnlyDictionary<string, IReadOnlyList<string>> copiesOf)
    {
        var sets = mods.Where(m => copiesOf.ContainsKey(m.FolderName)).DistinctBy(m => SetOf(m.FolderName, copiesOf), StringComparer.OrdinalIgnoreCase).ToList();
        return (sets.Count, sets.Sum(m => copiesOf[m.FolderName].Count));
    }

    /// <summary>One name for a set of copies, the same from each of them: the first folder name in it.</summary>
    private static string SetOf(string folderName, IReadOnlyDictionary<string, IReadOnlyList<string>> copiesOf)
        => copiesOf[folderName].Append(folderName).Min(StringComparer.OrdinalIgnoreCase)!;

    /// <summary>A list shown while its filter is still being read, after the library was listed again: gone mods left out, the rest as they are now.</summary>
    public static List<InstalledMod> Kept(IEnumerable<InstalledMod> shown, IReadOnlyList<InstalledMod> installed)
    {
        var now = installed.ToDictionary(m => m.FolderName, StringComparer.OrdinalIgnoreCase);
        return shown.Where(m => now.ContainsKey(m.FolderName)).Select(m => now[m.FolderName]).ToList();
    }

    public static string Date(DateTime utc) => $"{utc.ToLocalTime():yyyy-MM-dd}";

    public static string DateAndTime(DateTime utc) => $"{utc.ToLocalTime():yyyy-MM-dd HH:mm}";

    /// <summary>Whether a mod's settings were changed since it was imported: Penumbra dates a mod never touched since by its import.</summary>
    public static bool ConfiguredSinceImport(InstalledMod mod) => mod.Configured > mod.Added;
}
