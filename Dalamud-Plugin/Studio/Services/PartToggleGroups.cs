using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>Why a gear model with part tags gets no Parts group (see <see cref="PartToggleGroups"/>).</summary>
internal enum PartsProblem { None, NoImc, InOption, VariantsDiffer }

/// <summary>What a gear model's part tags make: an IMC group, or why there is none, and the tags of another slot that would never hide.</summary>
internal sealed record PartTogglePlan(ModGroupOut? Group, string? Problem, IReadOnlyList<string> OtherSlotTags)
{
    /// <summary>The group's name, whether or not it is made.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The letters of the slot's tags the model has, in order: one option each.</summary>
    public IReadOnlyList<char> Tags { get; init; } = [];

    /// <summary>The user left the group out: none is made, and that is no problem.</summary>
    public bool LeftOut { get; init; }

    /// <summary>What <see cref="Problem"/> is about.</summary>
    public PartsProblem Kind { get; init; }
}

/// <summary>
/// The IMC group a build makes for a gear model whose parts are tagged with the slot's variant
/// attributes (atr_tv_a to atr_tv_j on a body, and the like), as the Blender add-on's Attribute Toggle
/// Group does: one option per tag, all on to start, each switching its bit of the IMC attribute mask.
///
/// Penumbra writes the group's entry to every variant and picks it over the mod's own IMC entries,
/// so it has to carry what those say. With materials of its own the build points every variant at
/// v0001, and the group does too; that only works when the variants agree on their decal, effect,
/// animation and sound, so where they differ no group is made. The group is always on, so with
/// materials it would also point the game's own gear at v0001 while the item's option is off: an item
/// in an option gets no group then. Without materials the group changes the mask alone and every
/// variant keeps the game's entry. An effect set up for the item counts like materials: the group
/// carries the whole entry with the effect number, so the variants have to agree on their material
/// folder as well.
/// </summary>
internal static class PartToggleGroups
{
    /// <summary>A variant tag of any slot, _a to _j: the ten bits of an IMC attribute mask.</summary>
    private static readonly Regex VariantTag = new("^atr_(?:mv|tv|gv|dv|sv|ev|nv|wv|rv)_([a-j])$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The group a model's tags make, named <paramref name="groupName"/>. <paramref name="setup"/> names the options and
    /// says which start on (null: the letters, all on); a set-up left out makes no group, and that is no problem.
    /// </summary>
    public static PartTogglePlan Plan(string groupName, EquipSlot slot, ushort setId, IEnumerable<string> attributes,
        IReadOnlyList<ModImcOverride>? variants, bool forcesMaterial, int priority, bool inOption = false, PartToggleSetup? setup = null)
    {
        var prefix = SlotInfo.VariantAttributePrefix(slot);
        var (suffixes, other) = Tags(slot, attributes);
        PartTogglePlan Result(ModGroupOut? group, PartsProblem kind)
            => new(group, Sentence(kind), other) { Name = groupName, Tags = suffixes, LeftOut = setup?.LeftOut == true && suffixes.Count > 0, Kind = kind };

        if (suffixes.Count == 0 || setup?.LeftOut == true)
            return Result(null, PartsProblem.None);
        if (variants is not { Count: > 0 })
            return Result(null, PartsProblem.NoImc);

        if (forcesMaterial && CarryKind(variants, inOption) is var kind and not PartsProblem.None)
            return Result(null, kind);
        var entry = variants[0];

        var key = Key(slot, setId);
        long defaults = 0;
        for (int i = 0; i < suffixes.Count; i++)
            if (IsOn(setup, suffixes[i]))
                defaults |= 1L << i;
        var group = new ModGroupOut
        {
            Id              = StableId(key),
            Name            = groupName,
            Description     = $"Shows or hides the parts tagged {prefix}a to {prefix}j.",
            Priority        = priority,
            DefaultSettings = defaults,
            Imc             = new ModImcGroupOut { Slot = slot, SetId = setId, Entry = entry, OnlyAttributes = !forcesMaterial },
        };
        foreach (var suffix in suffixes)
            group.Options.Add(new ModOptionOut
            {
                Id            = StableId($"{key}|{suffix}"),
                Name          = PartName(setup, suffix),
                Description   = $"Parts tagged {prefix}{suffix}.",
                AttributeMask = (ushort)(1 << (suffix - 'a')),
            });
        return Result(group, PartsProblem.None);
    }

    /// <summary>
    /// The Parts group of one gear model over the items of it a build writes, as <c>ModBuilder</c> makes it and the
    /// set-up shows it: the variants are those of the first item that writes them (else the first that read any), and
    /// with materials or an effect written, an item in an option (<paramref name="inOption"/>) holds the group back.
    /// <paramref name="taken"/> are the names other groups have; a group made adds its own.
    /// </summary>
    public static PartTogglePlan ForModel(EquipSlot slot, ushort setId, IReadOnlyList<ItemBuildRequest> items, IEnumerable<string> attributes,
        ISet<string> taken, int priority, Func<ItemBuildRequest, bool> inOption)
    {
        // Variants written for this model point at v0001 or name an effect, which the group's entry has to say too.
        bool forcesMaterial = items.Any(i => i.WritesImc);
        // Only an item that writes its variants matters: the group would show them with its option off.
        bool option = items.Any(i => i.WritesImc && inOption(i));
        var setup = SetupOf(items);
        var name = GroupName(setup, ItemNameOf(items[0]), taken);
        var plan = Plan(name, slot, setId, attributes,
            (items.FirstOrDefault(i => i.WritesImc) ?? items.FirstOrDefault(i => i.ImcOverrides != null))?.ImcOverrides,
            forcesMaterial, priority, option, setup);
        if (plan.Group != null)
            taken.Add(name);
        return plan;
    }

    /// <summary>The set-up the Parts group of a model's items follows: the first any of them has.</summary>
    public static PartToggleSetup? SetupOf(IEnumerable<ItemBuildRequest> items) => items.Select(i => i.Parts).FirstOrDefault(p => p != null);

    /// <summary>The name a group takes when its set-up gives it none.</summary>
    public static string DefaultName(string itemName) => $"{itemName} Parts";

    /// <summary>
    /// The item a gear model's Parts group is named after, among <paramref name="items"/> in order: the first of that slot and model
    /// with a model of its own (not a dummy), else the first of it; null when there is none. The same for every item of the model,
    /// so their saves give the group one name.
    /// </summary>
    public static PortItem? NamingItem(IEnumerable<PortItem> items, EquipSlot slot, ushort setId)
    {
        PortItem? first = null;
        foreach (var item in items)
        {
            if (item.Subject is not GearSubject gear || gear.Item.Slot != slot || gear.Item.ModelId != setId)
                continue;
            if (item.Models.Any(m => !m.UseDummy))
                return item;
            first ??= item;
        }
        return first;
    }

    /// <summary>The name of the <see cref="NamingItem"/> of a gear item's model among <paramref name="items"/>; the item's own when none is.</summary>
    public static string NamingName(IEnumerable<PortItem> items, PortItem item)
        => (item.Subject is GearSubject gear ? NamingItem(items, gear.Item.Slot, gear.Item.ModelId) ?? item : item).Subject.DisplayName;

    /// <summary>The item name a request's Parts group is named after: <see cref="ItemBuildRequest.PartsItemName"/>, else the item's own.</summary>
    public static string ItemNameOf(ItemBuildRequest request) => request.PartsItemName is { Length: > 0 } name ? name : request.Subject.DisplayName;

    /// <summary>The group's name: the set-up's, else <see cref="DefaultName"/>, with " (2)" and on while another group has it.</summary>
    public static string GroupName(PartToggleSetup? setup, string itemName, ISet<string> taken)
    {
        var stem = setup?.Name?.Trim() is { Length: > 0 } own ? own : DefaultName(itemName);
        var name = stem;
        for (int n = 2; taken.Contains(name); n++)
            name = $"{stem} ({n})";
        return name;
    }

    /// <summary>The option name of the part tagged with <paramref name="letter"/>: the set-up's, else the letter in upper case.</summary>
    public static string PartName(PartToggleSetup? setup, char letter)
        => setup?.Parts.GetValueOrDefault(letter.ToString())?.Name?.Trim() is { Length: > 0 } name ? name : char.ToUpperInvariant(letter).ToString();

    /// <summary>Whether the part tagged with <paramref name="letter"/> starts on.</summary>
    public static bool IsOn(PartToggleSetup? setup, char letter) => setup?.Parts.GetValueOrDefault(letter.ToString()) is not { Off: true };

    /// <summary>The letters of the slot's variant tags among <paramref name="attributes"/>, in order, and the variant tags of other slots.</summary>
    public static (IReadOnlyList<char> Letters, IReadOnlyList<string> OtherSlot) Tags(EquipSlot slot, IEnumerable<string> attributes)
    {
        var prefix = SlotInfo.VariantAttributePrefix(slot);
        var suffixes = new SortedSet<char>();
        var other = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            var match = VariantTag.Match(attribute);
            if (!match.Success)
                continue;
            if (attribute.StartsWith(prefix, StringComparison.Ordinal))
                suffixes.Add(match.Groups[1].Value[0]);
            else
                other.Add(attribute);
        }
        return (suffixes.ToList(), other.ToList());
    }

    /// <summary>
    /// Why a group can't carry the item's whole entry, or null. The group is always on and its entry goes to every
    /// variant, so the item can't be in an option and its variants have to agree on what the entry holds.
    /// </summary>
    public static string? CarryProblem(IReadOnlyList<ModImcOverride> variants, bool inOption) => Sentence(CarryKind(variants, inOption));

    private static PartsProblem CarryKind(IReadOnlyList<ModImcOverride> variants, bool inOption)
    {
        if (inOption)
            return PartsProblem.InOption;
        var entry = variants[0];
        return variants.Any(v => v.DecalId != entry.DecalId || v.VfxId != entry.VfxId || v.MaterialId != entry.MaterialId
                || v.MaterialAnimationId != entry.MaterialAnimationId || v.SoundId != entry.SoundId)
            ? PartsProblem.VariantsDiffer
            : PartsProblem.None;
    }

    /// <summary>The build report's sentence for a problem; null for none.</summary>
    private static string? Sentence(PartsProblem kind) => kind switch
    {
        PartsProblem.NoImc          => "the game has no IMC file for this item, so its parts can't be toggled",
        PartsProblem.InOption       => "the item is in an option, so a part toggle group would also affect the game's own gear. Set up the part toggles in Penumbra instead",
        PartsProblem.VariantsDiffer => "its variants differ in decals, effects or sounds, and a toggle group would undo that. Set up the part toggles in Penumbra instead",
        _                           => null,
    };

    /// <summary>The tag a part of another slot's family should have on this slot: atr_tv_b on a necklace is atr_nv_b.</summary>
    public static string Renamed(EquipSlot slot, string tag) => $"{SlotInfo.VariantAttributePrefix(slot)}{tag[^1]}";

    /// <summary>The id of the group a build makes for a slot of a set: how a mod's part toggle group is known as one made here.</summary>
    public static Guid IdFor(EquipSlot slot, ushort setId) => StableId(Key(slot, setId));

    private static string Key(EquipSlot slot, ushort setId) => $"parts|{SlotInfo.KeyMap[slot]}|{setId}";

    /// <summary>The same id for the same item every build, so Penumbra keeps what the player picked when the mod is built again.</summary>
    private static Guid StableId(string key) => new(MD5.HashData(Encoding.UTF8.GetBytes(key)));
}
