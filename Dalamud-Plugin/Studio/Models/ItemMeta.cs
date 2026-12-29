using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Models;

/// <summary>
/// The Penumbra metadata a port sets beside its files, per item. Everything here is an override
/// of what the game ships: a null or missing value means "leave the vanilla value alone", so no
/// manipulation is written for it.
///
/// Eqdp is not here: it follows the configured race models (and <see cref="VanillaModelsOff"/>)
/// and is derived at build time.
/// </summary>
[Serializable]
public class ItemMeta
{
    /// <summary>
    /// Equipment parameters for the item's slot (gear): the full 64-bit entry the port wants.
    /// Null while it matches the game's own entry.
    /// </summary>
    public ulong? EqpEntry { get; set; }

    /// <summary>
    /// Whether <see cref="EqpEntry"/> is still the Show-all a new gear item starts with, not a value the user set:
    /// the build writes it only once the item has work.
    /// </summary>
    public bool EqpIsDefault { get; set; }

    /// <summary>
    /// EQP entries of the item's set for other slots it covers (a top without Show legs takes the legs' flags from its own
    /// set, see <see cref="EqpInfo.Covered"/>): each is written beside the item's own. A slot not listed keeps the game's.
    /// </summary>
    public Dictionary<EquipSlot, ulong> CoveredEqp { get; set; } = new();

    /// <summary>Takes a place's own EQP entries as the item's.</summary>
    internal void TakeEqp(PlaceMeta rows)
        => (EqpEntry, EqpIsDefault, CoveredEqp) = (rows.EqpEntry, rows.EqpIsDefault, new(rows.CoveredEqp));

    /// <summary>The EQP entry the user chose (null for the game's own): written whether or not the item has work.</summary>
    public void SetEqp(ulong? entry)
    {
        EqpEntry     = entry;
        EqpIsDefault = false;
    }

    /// <summary>
    /// The EQP entry a build writes over <paramref name="vanilla"/>: null when it matches the game's, and the starting
    /// Show-all only for an item with work (<paramref name="hasWork"/>).
    /// </summary>
    public ulong? EqpToBuild(ulong vanilla, bool hasWork) => EqpToBuild(EqpEntry, EqpIsDefault, vanilla, hasWork);

    /// <summary>
    /// Whether a build writes metadata the user set here, for an item with <paramref name="models"/>: an EQP entry other than the
    /// starting Show-all, a race's own model switched off, or a skeleton for a race it has. An effect isn't counted.
    /// </summary>
    public bool WritesRows(IReadOnlyCollection<RaceModelEntry> models)
    {
        bool Has(string race) => models.Any(m => m.RaceGender.RaceCode == race);
        return EqpEntry != null && !EqpIsDefault
               || CoveredEqp.Count > 0
               || VanillaModelsOff.Any(race => !Has(race))
               || EstByRace.Any(row => row.Value != 0 && Has(row.Key))
               || InPlaces.Exists(p => p.OwnEqp && (!p.EqpIsDefault || p.CoveredEqp.Count > 0) || p.EstByRace.Keys.Any(Has));
    }

    /// <summary>
    /// Extra skeleton ids for hair, by race code ("0101"). A race listed here gets an Est
    /// manipulation; races not listed keep whatever the game has.
    /// </summary>
    public Dictionary<string, ushort> EstByRace { get; set; } = new();

    /// <summary>
    /// Where the item goes in the built mod (see <see cref="PackPlace"/>): its files, unless one of them
    /// is put elsewhere, and its metadata. Null or empty for the mod's default files.
    /// </summary>
    public string? Option { get; set; }

    /// <summary>
    /// Races (by race code, "0801") whose own vanilla model of this gear is switched off, so they
    /// fall back to another race's model - the one this port writes. Ignored for a race the port
    /// writes a model for itself.
    /// </summary>
    public HashSet<string> VanillaModelsOff { get; set; } = new();

    /// <summary>
    /// Hair skeletons the open mod maps itself, by race code ("0101") and id: read from its files in
    /// Edit mode, so an entry pointing at one counts as loadable. Not saved.
    /// </summary>
    [Newtonsoft.Json.JsonIgnore]
    public HashSet<(string Race, ushort Id)> ModHairSkeletons { get; set; } = new();

    /// <summary>Whether the open mod maps this race's hair skeleton of this id.</summary>
    public bool ShipsHairSkeleton(RaceGender race, ushort id) => ModHairSkeletons.Contains((race.RaceCode, id));

    /// <summary>The effect the set-up gives a gear item, written with its IMC rows; null for the game's own.</summary>
    public ItemEffectSetup? Effect { get; set; }

    /// <summary>How the Parts group a build makes for a gear item's model is set up; null for the group as made by default.</summary>
    public PartToggleSetup? Parts { get; set; }

    /// <summary>
    /// The EQP and EST rows an option (or the default files, for an item in an option) sets for this item itself, in
    /// place of <see cref="EqpEntry"/> and <see cref="EstByRace"/>: one per place, written into that place.
    /// </summary>
    public List<PlaceMeta> InPlaces { get; set; } = new();

    /// <summary>The rows <paramref name="place"/> sets itself, or null when it has none.</summary>
    public PlaceMeta? In(string? place) => InPlaces.Find(p => string.Equals(p.Place, place ?? string.Empty, StringComparison.OrdinalIgnoreCase));

    public bool IsEmpty => EqpEntry == null && CoveredEqp.Count == 0 && EstByRace.Count == 0 && string.IsNullOrEmpty(Option) && VanillaModelsOff.Count == 0 && Effect == null
                           && Parts == null && InPlaces.Count == 0;

    public ItemMeta Clone() => new()
    {
        Effect           = Effect?.Clone(),
        Parts            = Parts?.Clone(),
        EqpEntry         = EqpEntry,
        EqpIsDefault     = EqpIsDefault,
        CoveredEqp       = new(CoveredEqp),
        EstByRace        = EstByRace.ToDictionary(kv => kv.Key, kv => kv.Value),
        Option           = Option,
        VanillaModelsOff = new HashSet<string>(VanillaModelsOff),
        ModHairSkeletons = new HashSet<(string Race, ushort Id)>(ModHairSkeletons),
        InPlaces         = InPlaces.Select(p => p.Clone()).ToList(),
    };

    /// <summary>The EQP entry a build writes from <paramref name="entry"/> over <paramref name="vanilla"/> (see <see cref="ItemMeta.EqpToBuild"/>).</summary>
    internal static ulong? EqpToBuild(ulong? entry, bool isDefault, ulong vanilla, bool hasWork)
        => entry is { } set && set != vanilla && (hasWork || !isDefault) ? set : null;
}

/// <summary>
/// The metadata one place of the mod sets for an item itself (see <see cref="ItemMeta.InPlaces"/>): the same fields as the
/// item's own, read first there. A race missing from <see cref="EstByRace"/> takes the item's row.
/// </summary>
[Serializable]
public class PlaceMeta
{
    /// <summary>The place (see <see cref="PackPlace"/>): an option, or the default files for an item in an option.</summary>
    public string Place { get; set; } = string.Empty;

    /// <summary>The EQP entry this place writes, as <see cref="ItemMeta.EqpEntry"/>; only with <see cref="OwnEqp"/>.</summary>
    public ulong? EqpEntry { get; set; }

    /// <summary>As <see cref="ItemMeta.EqpIsDefault"/>.</summary>
    public bool EqpIsDefault { get; set; }

    /// <summary>
    /// Whether the place has an EQP entry of its own (read from its row, or made by "Change in this option"): only then is
    /// <see cref="EqpEntry"/> written there. Otherwise the item's applies underneath.
    /// </summary>
    public bool OwnEqp { get; set; }

    /// <summary>As <see cref="ItemMeta.CoveredEqp"/>; only with <see cref="OwnEqp"/>. A slot not listed takes the item's.</summary>
    public Dictionary<EquipSlot, ulong> CoveredEqp { get; set; } = new();

    /// <summary>Takes a copy of the item's EQP entries as this place's own.</summary>
    internal void TakeEqp(ItemMeta item)
        => (EqpEntry, EqpIsDefault, OwnEqp, CoveredEqp) = (item.EqpEntry, item.EqpIsDefault, true, new(item.CoveredEqp));

    /// <summary>Skeleton ids for hair by race code, as <see cref="ItemMeta.EstByRace"/>.</summary>
    public Dictionary<string, ushort> EstByRace { get; set; } = new();

    /// <summary>The EQP entry this place builds over <paramref name="vanilla"/>, as <see cref="ItemMeta.EqpToBuild(ulong, bool)"/>.</summary>
    public ulong? EqpToBuild(ulong vanilla, bool hasWork) => ItemMeta.EqpToBuild(EqpEntry, EqpIsDefault, vanilla, hasWork);

    public PlaceMeta Clone() => new()
    {
        Place        = Place,
        EqpEntry     = EqpEntry,
        EqpIsDefault = EqpIsDefault,
        OwnEqp       = OwnEqp,
        CoveredEqp   = new(CoveredEqp),
        EstByRace    = EstByRace.ToDictionary(kv => kv.Key, kv => kv.Value),
    };
}
