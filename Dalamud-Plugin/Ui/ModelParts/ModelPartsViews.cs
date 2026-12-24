using System.Globalization;
using InstantEdit.Services.ModelParts;

namespace InstantEdit.Ui.ModelParts;

/// <summary> The Model parts window's texts and first choices. No ImGui or Dalamud. </summary>
internal static class ModelPartsViews
{
    public static string Triangles(int count) => count == 1 ? "1 triangle" : string.Create(CultureInfo.InvariantCulture, $"{count:N0} triangles");

    public static string Parts(int count) => count == 1 ? "1 part" : $"{count} parts";

    /// <summary> The line under the list. </summary>
    public static string Selection(ModelPartsDraft draft)
        => draft.Selection is { Count: > 0 } selected ? $"{Parts(selected.Count)}, {Triangles(selected.Sum(part => part.TriangleCount))}" : "Ctrl+click selects several parts";

    /// <summary> A material's name as a heading: mt_c0201e0123_top_a. </summary>
    public static string Material(string material) => Path.GetFileNameWithoutExtension(material);

    /// <summary> The checkbox that edits the item's other files too. </summary>
    /// <param name="count">How many of them the edit fits.</param>
    public static string OtherFiles(int count, string gamePath, IEnumerable<ItemModelFile> others)
    {
        var races = others.Select(file => !string.Equals(file.GamePath, gamePath, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        var kind = races is [true] ? count == 1 ? "race" : "races" : races is [false] ? count == 1 ? "size" : "sizes" : "sizes and races";
        return $"Also edit {count} other {kind}";
    }

    /// <summary> Why a save button is greyed out; null when it isn't. </summary>
    /// <param name="reading">The mod's other models are being read.</param>
    /// <param name="ready">The save has what it needs of them.</param>
    public static string? SaveProblem(bool changed, bool reading, bool ready)
        => !changed ? "Nothing has changed yet" : reading ? "Reading the mod's other models" : ready ? null : "The mod's other models can't be read";

    /// <summary> What writing over the model changes besides the item. </summary>
    public static string OtherItems(int count) => count == 1 ? "Save also changes another item" : $"Save also changes {count} other items";

    /// <summary> Where a variant goes unless the user picks another group: beside the option the model is from, else a new group. </summary>
    public static int FirstGroup(ModelPartsSource mod)
    {
        for (var i = 0; i < mod.Groups.Count; i++)
            if (!mod.Option.IsDefault && string.Equals(mod.Groups[i].Id, mod.Option.Group, StringComparison.OrdinalIgnoreCase))
                return i + 1;
        return 0;
    }

    /// <summary> A name for a new group that no group has yet. </summary>
    public static string NewGroupName(string itemName, IReadOnlyCollection<string> taken)
    {
        var name = $"{itemName} variants";
        for (var number = 2; taken.Contains(name, StringComparer.OrdinalIgnoreCase); number++)
            name = $"{itemName} variants {number}";
        return name;
    }
}
