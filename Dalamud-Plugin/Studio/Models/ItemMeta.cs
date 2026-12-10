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
    public ulong? EqpToBuild(ulong vanilla, bool hasWork)
        => EqpEntry is { } entry && entry != vanilla && (hasWork || !EqpIsDefault) ? entry : null;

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

    public bool IsEmpty => EqpEntry == null && EstByRace.Count == 0 && string.IsNullOrEmpty(Option) && VanillaModelsOff.Count == 0 && Effect == null;

    public ItemMeta Clone() => new()
    {
        Effect           = Effect?.Clone(),
        EqpEntry         = EqpEntry,
        EqpIsDefault     = EqpIsDefault,
        EstByRace        = EstByRace.ToDictionary(kv => kv.Key, kv => kv.Value),
        Option           = Option,
        VanillaModelsOff = new HashSet<string>(VanillaModelsOff),
        ModHairSkeletons = new HashSet<(string Race, ushort Id)>(ModHairSkeletons),
    };
}
