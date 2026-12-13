using System;
using System.Collections.Generic;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

// The effect a gear item's set-up gives it (ItemMeta.Effect): written with the item's IMC rows, by a build or into an open mod.
internal sealed partial class PortSession
{
    /// <summary>
    /// The rows an item's place gives it today, null when they can't be read. An open mod sets it (the game's
    /// rows under the mod's edits in that place); the modpack reads the game's.
    /// </summary>
    public Func<PortItem, ItemEffectTarget, ItemEffectRows?>? EffectRows { get; set; }

    /// <summary>Why an item's place can't take an effect, or null. An open mod sets it.</summary>
    public Func<PortItem, ItemEffectTarget, string?>? EffectProblem { get; set; }

    /// <summary>Changes when <see cref="EffectRows"/> would answer differently without an edit here: an open mod's metadata changed.</summary>
    public Func<int>? EffectRowsStamp { get; set; }

    private IReadOnlyDictionary<uint, SetupEffectNumber>? _effectNumbers;
    private (int Revision, int Stamp) _effectNumbersAt;

    private ItemEffectRows? RowsOf(PortItem item, ItemEffectTarget target)
        => EffectRows != null ? EffectRows(item, target)
            : _host.GameData.VanillaFiles.TryReadBytes(target.ImcPath) is { } imc ? ItemEffectRows.From(target, imc, []) : null;

    /// <summary>
    /// The number an item's set-up effect is written under, with the rows it goes into and why it can't be written, if
    /// so; null for an item without one. Worked out across all the items once per edit (see <see cref="SetupEffectPlan.Numbers"/>).
    /// </summary>
    public SetupEffectNumber? EffectNumber(PortItem item)
    {
        if (item.Meta.Effect == null)
            return null;
        // What the mod has of an item (a read copy, compiled as the baseline of a save) stands on its own.
        if (!ReferenceEquals(FindItem(item.Key), item))
            return SetupEffectPlan.Numbers([item], RowsOf).GetValueOrDefault(item.Key);
        var at = (Revision, EffectRowsStamp?.Invoke() ?? 0);
        if (_effectNumbers == null || _effectNumbersAt != at)
        {
            _effectNumbers   = SetupEffectPlan.Numbers(Items, RowsOf);
            _effectNumbersAt = at;
        }
        return _effectNumbers.GetValueOrDefault(item.Key);
    }

    /// <summary>Why an item's place can't take an effect, for the user; null when it can, and for anything but gear.</summary>
    public string? EffectRefusal(PortItem item)
        => SetupEffectPlan.TargetOf(item.Subject) is { } target ? EffectProblem?.Invoke(item, target) : null;

    private readonly Dictionary<(uint Item, bool InOption), bool> _partsCarry = new();
    private (int Revision, int Stamp) _partsCarryAt;

    /// <summary>
    /// Whether the part toggle group made here for a gear item could carry an effect's whole entry: with the effect the
    /// item has, by the rows its save hands the group; without one, as if it were given one
    /// (<see cref="SetupEffectPlan.PartsCarry"/>); one left out (<see cref="PartsSetup"/>) is not made, so it carries. An open
    /// mod asks before it lets that group pass (<see cref="SetupEffectPlan.ModProblem"/>). Worked out once per edit.
    /// </summary>
    public bool PartsCarryEffect(PortItem item, bool inOption)
    {
        var at = (Revision, EffectRowsStamp?.Invoke() ?? 0);
        if (_partsCarryAt != at)
        {
            _partsCarry.Clear();
            _partsCarryAt = at;
        }
        // What the mod has of an item (a read copy) stands on its own, as for its number.
        bool mine = ReferenceEquals(FindItem(item.Key), item);
        if (mine && _partsCarry.TryGetValue((item.Key, inOption), out var known))
            return known;
        bool carries = Carries();
        if (mine)
            _partsCarry[(item.Key, inOption)] = carries;
        return carries;

        bool Carries()
        {
            // A group left out is not made, so nothing stands in the effect's way.
            if (PartsSetup(item) is { LeftOut: true })
                return true;
            if (item.Subject is not GearSubject gear || SetupEffectPlan.TargetOf(item.Subject) is not { } target || ItemRequest(item) is not { } request)
                return true;
            if (request.Effect != null)
                return request.Effect.Problem != null || request.ImcOverrides is not { Count: > 0 } rows || PartToggleGroups.CarryProblem(rows, inOption) == null;
            var number = new SetupEffectNumber(target, 1, RowsOf(item, target), Fixed: false, null);
            return SetupEffectPlan.PartsCarry(number, gear.Item.Slot, request.Materials.Count > 0, request.ImcOverrides, inOption);
        }
    }

    /// <summary>
    /// Gives a gear item <paramref name="effect"/> as its set-up's effect. The number an open mod's rows name for the item's
    /// effect stays, so only the file changes. False, with the reason as the status message, when the item's place can't take one.
    /// </summary>
    public bool SetEffect(PortItem item, ItemEffectSetup effect)
    {
        if (SetupEffectPlan.TargetOf(item.Subject) == null)
            return false;
        if (EffectRefusal(item) is { } problem)
        {
            Notify(problem, Severity.Warning);
            return false;
        }
        effect.Number    = item.Meta.Effect?.Number ?? 0;
        item.Meta.Effect = effect;
        MarkDirty();
        return true;
    }

    /// <summary>Takes an item's set-up effect out: the item shows the game's own again.</summary>
    public void RemoveEffect(PortItem item)
    {
        if (item.Meta.Effect == null)
            return;
        item.Meta.Effect = null;
        MarkDirty();
    }
}
