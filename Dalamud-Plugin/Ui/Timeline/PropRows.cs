using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>One bending prop of a clip, as the Actor list shows it under its actor: its slot set and its mod's name.</summary>
internal readonly record struct PropRow(ushort Set, string Name);

/// <summary>
/// Which props of a clip get a row and a view of their own, and what the rows and the view say. A partner's name is null for
/// your own character.
/// </summary>
internal static class PropRows
{
    /// <summary>
    /// One row per slot set a prop with bones to bend rides, named after its mod; none for a face, an expression's timeline, a
    /// prop's own view or no document. Each row's prop is one <see cref="PropView.SourceOf"/> finds.
    /// </summary>
    public static ImmutableArray<PropRow> Of(TimelineDocument? doc)
    {
        if (!Whole(doc))
            return [];
        ImmutableArray<PropRow>.Builder? rows = null;
        foreach (var ev in doc!.Events)
            if (ev.Source is { Slot: { } slot, ItemBones.IsEmpty: false } source && rows?.Any(row => row.Set == slot.Set) != true)
                (rows ??= ImmutableArray.CreateBuilder<PropRow>()).Add(new PropRow(slot.Set, source.ModName));
        return rows?.ToImmutable() ?? [];
    }

    /// <summary>Whether <paramref name="doc"/> has a row for the prop on <paramref name="set"/> (<see cref="Of"/>).</summary>
    public static bool Has(TimelineDocument? doc, ushort set) => Whole(doc) && PropView.SourceOf(doc, set) != null;

    private static bool Whole(TimelineDocument? doc) => doc is { Face: null, Expression: false, Prop: null, Events.IsDefault: false };

    /// <summary>
    /// What a click on an actor's row, or on one of its props', does: nothing while the actor spawns, or for an actor that can't
    /// be shown (not the shown one, out of GPose); else its workspace is asked for the row's timeline, and an actor not shown yet
    /// becomes the GPose target, which shows its workspace. The shown actor's rows answer out of GPose too.
    /// </summary>
    public static (bool Ask, bool Target) Click(bool ready, bool shown, bool inGPose) =>
        !ready || !shown && !inGPose ? (false, false) : (true, !shown);

    /// <summary>The row's tooltip.</summary>
    public static string Tooltip(string prop, bool shown) => shown ? $"Editing {prop}." : $"Edit {prop}.";

    /// <summary>The line after the prop's name in its view's header.</summary>
    public static string Header(string? partner, string clip) => partner == null ? $"prop on your {clip}" : $"prop on {partner}'s {clip}";

    /// <summary>The save row of a prop's view.</summary>
    public static string SavedWith(string? partner) => partner == null ? "Saved with your clip." : $"Saved with {partner}'s clip.";

    /// <summary>What a prop's motion starts from, on its Motion band and in its panel.</summary>
    public static string BaseName(PropBase kind, string? partner) => kind switch
    {
        PropBase.Still => "Starts still",
        PropBase.AsSaved => "As saved",
        _ => partner == null ? "Follows you" : $"Follows {partner}",
    };

    /// <summary>The bases a prop's Motion panel offers: Follows and Starts still, and As saved when the mod holds a clip for it.</summary>
    public static ImmutableArray<PropBase> Bases(bool asSavedOffered) =>
        asSavedOffered ? [PropBase.Follows, PropBase.Still, PropBase.AsSaved] : [PropBase.Follows, PropBase.Still];

    /// <summary>Under the Motion panel's choices.</summary>
    public const string LayersAdd = "The prop's layers add on top.";

    /// <summary>The Motion panel's last line: a prop's motion isn't shown live.</summary>
    public const string ShowsInPreview = "Shows in Preview.";

    /// <summary>The Bones window's Save pose in a prop's view: a .pose file holds a character's bones.</summary>
    public const string NoPose = "A prop can't be saved as a pose.";

    /// <summary>While a prop's skeleton and motion are read.</summary>
    public const string Reading = "Reading the prop";

    /// <summary>The Motion panel's line on when the prop plays.</summary>
    public static string PlaysWith(string? partner) => partner == null ? "Plays with your clip." : $"Plays with {partner}'s clip.";

    /// <summary>One line on what <see cref="BaseName"/>'s choice does.</summary>
    public static string BaseHint(PropBase kind, string? partner) => kind switch
    {
        PropBase.Still => "Holds its rest pose.",
        PropBase.AsSaved => "Starts from its motion in the mod.",
        _ => partner == null ? "Copies your bones with the same name." : $"Copies {partner}'s bones with the same name.",
    };

    /// <summary>
    /// The prop bones its layers work on, in <paramref name="layout"/>'s order: <c>n_root</c> and <c>n_hara</c> when the slot has them,
    /// then every item bone. The slot's other bones are left out.
    /// </summary>
    public static ImmutableArray<string> ListedBones(ImmutableArray<GearPropBone> layout)
    {
        if (layout.IsDefaultOrEmpty)
            return [];
        // The item bones come after the slot's, the first of them hung on n_root.
        var items = 0;
        while (items < layout.Length && !layout[items].TopLevel)
            items++;
        return [.. layout.Where((bone, b) => b >= items || bone.Name is "n_root" or "n_hara").Select(bone => bone.Name)];
    }

    /// <summary>
    /// <see cref="ListedBones"/> by name, each with its index in the prop's skeleton (its layout's order): the bones a prop's layers
    /// may name, list and select. The slot's other bones are left out: the saved clip never gives them a track.
    /// </summary>
    public static Dictionary<string, int> ListedIndex(ImmutableArray<GearPropBone> layout)
    {
        var listed = ListedBones(layout).ToHashSet(StringComparer.Ordinal);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var b = 0; !layout.IsDefault && b < layout.Length; b++)
            if (listed.Contains(layout[b].Name))
                index.TryAdd(layout[b].Name, b);
        return index;
    }

    /// <summary>The bone a new link on the prop moves: its first item bone; null without one.</summary>
    public static string? FirstItemBone(ImmutableArray<GearPropBone> layout) =>
        ListedBones(layout).FirstOrDefault(bone => bone is not ("n_root" or "n_hara"));
}
