using InstantEdit.Services.BodyParts;

namespace InstantEdit.Ui.Main;

/// <summary> What the Add body parts card shows and picks; Dalamud-free. </summary>
internal static class BodyPartsView
{
    /// <summary> Why the check has nothing for any gear; null when it lists gear, which says itself why nothing can be added to it. </summary>
    public static string? Nothing(BodyPartsCheck check)
        => check.BodyMod is null ? check.Gear.All(gear => gear.Blocked is not null) ? null : "Your body isn't from a mod, so it has no extra parts."
            : !check.BodyHasParts ? $"{check.BodyMod} has no piercings or pubes."
            : null;

    /// <summary> The parts a model misses, in the body's order. </summary>
    public static IReadOnlyList<BodyPartOffer> Missing(BodyPartsCheck check, WornBodyGear gear)
        => gear.Blocked is not null ? [] : [.. check.Parts.Where(part => ReferenceEquals(part.Gear, gear) && !part.Match.Present)];

    /// <summary> What to say for a model without missing parts, and whether it is a warning; null when it misses some. </summary>
    public static (string Text, bool Warning)? GearLine(BodyPartsCheck check, WornBodyGear gear)
        => gear.Blocked is { } blocked ? (blocked, true)
            : Missing(check, gear).Count > 0 ? null
            : check.Parts.Any(part => ReferenceEquals(part.Gear, gear)) ? ("Nothing is missing.", false)
            : ("No matching body skin shows here.", false);

    /// <summary> The parts that can be picked: missing, on gear that can be written, with a material that loads. </summary>
    public static IReadOnlyList<BodyPartOffer> Pickable(BodyPartsCheck check)
        => [.. check.Gear.SelectMany(gear => Missing(check, gear)).Where(part => part.Blocked is null)];

    /// <summary> Where a model would be gone with these parts; null when nowhere. </summary>
    public static string? HiddenLine(IEnumerable<BodyPartOffer> parts)
    {
        var names = parts.SelectMany(part => part.HiddenIn).Distinct().ToList();
        return names.Count == 0 ? null
            : $"Would hide this gear in {string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" and {names.Count - 3} more" : "")}: your body mod isn't on there.";
    }

    /// <summary> The body size a part was fitted from; empty for a body with one size. </summary>
    public static string SizeText(BodyPartOffer part) => part.Match.Size.Name;

    public static string Tooltip(BodyPartOffer part)
        => part.Blocked ?? (part.Match.Moves is null
            ? "The gear has your body mod's own shape here."
            : $"Moved about {Math.Max(part.Match.Gap * 1000, 0.1f):0.0} mm to fit the gear's shape.");

    public static string AddLabel(int count) => count == 1 ? "Add 1 part" : $"Add {count} parts";

    public static string Added(BodyPartsResult result, int days)
        => $"Added to {result.ModName}: {string.Join("; ", result.Parts)}. The previous files are backed up for {days} days.";
}
