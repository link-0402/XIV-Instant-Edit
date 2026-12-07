using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// The Eqdp entries an item needs, from what it claims per place and race: for each race, what the game
/// already grants for the slot plus what the item adds. A race the game already covers needs no entry,
/// which is why the entry is compared against the game's own, and why anything the game grants for the
/// slot is carried over rather than replaced.
///
/// The default files' entry holds what they claim; an option's entry replaces it while the option is
/// picked, so it holds the default files' claims as well as its own, and is only written where it adds
/// something. A race whose vanilla model is switched off starts from nothing for the slot instead of
/// what the game grants, so its default entry is written even though it claims nothing.
/// </summary>
internal static class ItemEqdp
{
    /// <summary>Each entry with the place it goes into (see <see cref="PackPlace"/>), default files first.</summary>
    public static List<(string Place, ModEqdpOverride Entry)> Overrides(ItemBuildRequest item,
        IReadOnlyDictionary<string, Dictionary<RaceGender, ushort>> claims)
    {
        var result = new List<(string Place, ModEqdpOverride Entry)>();
        if (item.Subject is not GearSubject gear || claims.Count == 0)
            return result;

        var slot = gear.Item.Slot;
        var always = claims.GetValueOrDefault(PackPlace.Default) ?? new Dictionary<RaceGender, ushort>();
        foreach (var (place, placeClaims) in claims.OrderBy(c => c.Key.Length == 0 ? 0 : 1))
        {
            foreach (var (race, claimed) in placeClaims.OrderBy(c => c.Key.RaceCode, System.StringComparer.Ordinal))
            {
                ushort vanilla  = Vanilla(item, race);
                ushort game     = (ushort)(item.VanillaEqdp.GetValueOrDefault(race.RaceCode) & EqdpInfo.Mask(slot));
                ushort baseline = place.Length == 0 ? game : (ushort)(vanilla | always.GetValueOrDefault(race));
                ushort entry    = (ushort)((place.Length == 0 ? vanilla : baseline) | claimed);
                if (entry == baseline)
                    continue;   // the game (or the default files) already say this race has them

                result.Add((place, new ModEqdpOverride
                {
                    RaceGender = race,
                    Slot       = slot,
                    SetId      = gear.Item.ModelId,
                    Entry      = entry,
                }));
            }
        }
        return result;
    }

    /// <summary>What a race starts from for the item's slot: the game's own bits, or none when its vanilla model is switched off.</summary>
    public static ushort Vanilla(ItemBuildRequest item, RaceGender race)
    {
        if (item.Subject is not GearSubject gear || item.VanillaModelsOff.Contains(race))
            return 0;
        return (ushort)(item.VanillaEqdp.GetValueOrDefault(race.RaceCode) & EqdpInfo.Mask(gear.Item.Slot));
    }
}
