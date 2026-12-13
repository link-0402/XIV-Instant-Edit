using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services;

/// <summary>
/// The number an item's set-up effect is written under: its file goes to <see cref="GamePath"/> and the item's
/// IMC rows name the number. <paramref name="Rows"/> are the rows the item's place gives it today (the game's, in
/// an open mod under the mod's edits). <paramref name="Fixed"/>: the open mod's rows name the number already.
/// <paramref name="Problem"/> is why the effect can't be written, for the user.
/// </summary>
internal sealed record SetupEffectNumber(ItemEffectTarget Target, byte Number, ItemEffectRows? Rows, bool Fixed, string? Problem)
{
    /// <summary>Where the effect file goes: the set's effect folder, under the number.</summary>
    public string GamePath => Target.EffectPath(Number);
}

/// <summary>
/// Plans the effect an item's set-up gives it (see <see cref="ItemMeta.Effect"/>), the same for a build and for an
/// open mod: its number, its file and the item's IMC rows with the number in them. Dalamud-free.
/// </summary>
internal static class SetupEffectPlan
{
    public const string NoImc = "The game's IMC file for the item can't be read.";

    /// <summary>The set and slot a subject's effect belongs to; null for anything but gear.</summary>
    public static ItemEffectTarget? TargetOf(PortSubject subject)
        => subject is GearSubject ? ItemEffectTarget.FromModel(subject.ModelGamePath(RaceInfo.BaseFor(PlayerGender.Male))) : null;

    /// <summary>
    /// The number of every item with an effect, by item key. A number the open mod's rows name stays. The others
    /// are given per set across all the items, since a set's slots share one effect folder: an id the slot's rows
    /// use alone, else the lowest one no other slot of the set uses, in the game or among the items. Two items of
    /// one set and slot share a number. <paramref name="rowsOf"/> gives an item's rows, null when they can't be read.
    /// </summary>
    public static IReadOnlyDictionary<uint, SetupEffectNumber> Numbers(IEnumerable<PortItem> items, Func<PortItem, ItemEffectTarget, ItemEffectRows?> rowsOf)
    {
        var numbers = new Dictionary<uint, SetupEffectNumber>();
        var taken = new Dictionary<(ushort Set, bool Accessory), Dictionary<ItemEffectSlot, byte>>();
        Dictionary<ItemEffectSlot, byte> Slots(ItemEffectTarget target)
            => taken.TryGetValue((target.Set, target.IsAccessory), out var slots) ? slots : taken[(target.Set, target.IsAccessory)] = new();

        var wanted = new List<(PortItem Item, ItemEffectTarget Target)>();
        foreach (var item in items)
            if (item.Meta.Effect != null && TargetOf(item.Subject) is { } target && !wanted.Exists(w => w.Item.Key == item.Key))
                wanted.Add((item, target));

        foreach (var (item, target) in wanted)
        {
            if (item.Meta.Effect!.Number == 0)
                continue;
            var rows = rowsOf(item, target);
            numbers[item.Key] = new SetupEffectNumber(target, item.Meta.Effect.Number, rows, Fixed: true, rows == null ? NoImc : null);
            Slots(target).TryAdd(target.Slot, item.Meta.Effect.Number);
        }

        foreach (var (item, target) in wanted)
        {
            if (numbers.ContainsKey(item.Key))
                continue;
            if (rowsOf(item, target) is not { } rows)
            {
                numbers[item.Key] = new SetupEffectNumber(target, 0, null, Fixed: false, NoImc);
                continue;
            }
            var slots = Slots(target);
            if (!slots.TryGetValue(target.Slot, out var number))
            {
                try
                {
                    number = ItemEffectPlan.Id(rows with { OtherIds = rows.OtherIds.Concat(slots.Values).ToHashSet() });
                }
                catch (InvalidDataException e)
                {
                    numbers[item.Key] = new SetupEffectNumber(target, 0, rows, Fixed: false, e.Message);
                    continue;
                }
                slots[target.Slot] = number;
            }
            numbers[item.Key] = new SetupEffectNumber(target, number, rows, Fixed: false, null);
        }
        return numbers;
    }

    /// <summary>
    /// What an item's effect writes: its file, and the item's IMC rows with the number in them. With materials
    /// the rows are <paramref name="forced"/> (every variant of the game pointed at v0001) with the number and the
    /// place's other fields merged in (<see cref="KeepPlace"/>); without, the rows the place has, each variant keeping its own material folder, as the effect window
    /// writes them. The default row (variant 0) is the place's with the number. A number the mod's rows name
    /// already leaves every row's own number as it is, since its variants may show different effects. An effect
    /// that can't be written comes back with its problem and <paramref name="forced"/> as it was.
    /// <paramref name="readGame"/> reads a game effect's bytes for a build; without it the writer reads them.
    /// </summary>
    public static (ItemEffectBuild Effect, List<ModImcOverride>? Variants) Build(ItemEffectSetup effect, SetupEffectNumber number, EquipSlot slot,
        bool materials, List<ModImcOverride>? forced, Func<string, byte[]?>? readGame = null)
    {
        ItemEffectBuild Refused(string problem) => new()
        {
            Number   = number.Number,
            GamePath = number.Number == 0 ? string.Empty : number.GamePath,
            Problem  = problem,
            Label    = effect.DisplayName,
        };

        if (number.Problem is { } why)
            return (Refused(why), forced);
        if (number.Rows is not { } rows)
            return (Refused(NoImc), forced);
        bool fromFile = !string.IsNullOrWhiteSpace(effect.File);
        if (!fromFile && string.IsNullOrWhiteSpace(effect.GamePath))
            return (Refused("No effect file is set."), forced);
        byte[]? content = null;
        if (!fromFile && readGame != null && (content = readGame(effect.GamePath)) == null)
            return (Refused($"{Path.GetFileName(effect.GamePath)} can't be read."), forced);

        var place = new Dictionary<byte, ImcEntry>();
        foreach (var row in rows.Rows)
            place[row.Variant] = row.Entry;
        bool keeps = number.Fixed && rows.Rows.Any(row => row.Entry.VfxId == number.Number);
        byte Vfx(byte own) => keeps ? own : number.Number;
        ModImcOverride Row(byte variant, ImcEntry entry, byte material) => new()
        {
            Slot                = slot,
            SetId               = number.Target.Set,
            Variant             = variant,
            MaterialId          = material,
            DecalId             = entry.DecalId,
            VfxId               = Vfx(entry.VfxId),
            MaterialAnimationId = entry.MaterialAnimationId,
            AttributeMask       = entry.AttributeMask,
            SoundId             = entry.SoundId,
        };

        List<ModImcOverride> variants;
        if (materials && forced is { Count: > 0 })
            variants = KeepPlace(forced, rows, Vfx);
        else
            variants = rows.Rows.Where(row => row.Variant != 0)
                .Select(row => Row(row.Variant, row.Entry, materials ? (byte)1 : row.Entry.MaterialId)).ToList();

        var built = new ItemEffectBuild
        {
            Number     = number.Number,
            GamePath   = number.GamePath,
            SourcePath = fromFile ? effect.File : string.Empty,
            GameSource = fromFile ? string.Empty : effect.GamePath,
            Content    = content,
            Files      = new Dictionary<string, string>(effect.Files, StringComparer.OrdinalIgnoreCase),
            DefaultRow = place.TryGetValue(0, out var first) ? Row(0, first, first.MaterialId) : null,
            Label      = effect.DisplayName,
        };
        return (built, variants);
    }

    /// <summary>
    /// <paramref name="forced"/> (every variant of the game pointed at v0001) with the rest of each variant's row as
    /// <paramref name="rows"/> (the item's place) has it: an open mod's own decal, animation, part mask and sound stay,
    /// and only the material folder is the forced one. The effect number is the forced row's, or with
    /// <paramref name="vfx"/> what it makes of the place's. A variant the place has no row for stays as forced.
    /// </summary>
    public static List<ModImcOverride> KeepPlace(IEnumerable<ModImcOverride> forced, ItemEffectRows rows, Func<byte, byte>? vfx = null)
    {
        var place = new Dictionary<byte, ImcEntry>();
        foreach (var row in rows.Rows)
            place[row.Variant] = row.Entry;
        return forced.Select(row =>
        {
            bool own = place.TryGetValue(row.Variant, out var entry);
            return new ModImcOverride
            {
                Object              = row.Object,
                Slot                = row.Slot,
                SetId               = row.SetId,
                SecondaryId         = row.SecondaryId,
                Variant             = row.Variant,
                MaterialId          = row.MaterialId,
                DecalId             = own ? entry.DecalId : row.DecalId,
                VfxId               = vfx != null ? vfx(own ? entry.VfxId : row.VfxId) : row.VfxId,
                MaterialAnimationId = own ? entry.MaterialAnimationId : row.MaterialAnimationId,
                AttributeMask       = own ? entry.AttributeMask : row.AttributeMask,
                SoundId             = own ? entry.SoundId : row.SoundId,
            };
        }).ToList();
    }

    /// <summary>
    /// Whether a part toggle group made here could carry the whole entry of an effect given to an item: the rows the
    /// effect is written into (<see cref="Build"/>) agree on what the group writes to every variant, and the item is
    /// not in an option (<see cref="PartToggleGroups.CarryProblem"/>). True where the rows can't be worked out: the
    /// effect is refused for that on its own.
    /// </summary>
    public static bool PartsCarry(SetupEffectNumber number, EquipSlot slot, bool materials, List<ModImcOverride>? forced, bool inOption)
    {
        var (effect, variants) = Build(new ItemEffectSetup { GamePath = "probe" }, number, slot, materials, forced);
        return effect.Problem != null || variants is not { Count: > 0 } || PartToggleGroups.CarryProblem(variants, inOption) == null;
    }

    /// <summary>
    /// Why an open mod can't take an effect in an item's set-up, or null (<see cref="ItemEffectModWrite.Problem"/>).
    /// The item's part toggle group made here (<paramref name="ownGroup"/>) is no reason where it can carry the
    /// effect's whole entry, since the save rewrites it with the entry. Where it can't (<paramref name="partsCarry"/>),
    /// the group stays as it is and Penumbra puts the game's entry over the effect's rows, so it refuses the effect
    /// like any other IMC group (ruled 2026-12-09).
    /// </summary>
    public static string? ModProblem(PenumbraModMeta meta, OptionRef option, ItemEffectTarget target, Guid ownGroup, Func<bool> partsCarry)
    {
        // Asked every frame: where nothing refuses, the mod's groups are read once.
        if (ItemEffectModWrite.Problem(meta, option, target) is not { } any)
            return null;
        return ItemEffectModWrite.Problem(meta, option, target, ownGroup.ToString()) ?? (partsCarry() ? null : any);
    }
}
