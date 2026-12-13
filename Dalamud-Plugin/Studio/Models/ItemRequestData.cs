using System;
using System.Collections.Generic;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Models;

/// <summary>
/// The game data <see cref="PortSession.ItemRequest(PortItem)"/> reads, as delegates named after the
/// <see cref="GameDataService"/> calls they stand for: the game's in play, a stand-in offline.
/// </summary>
internal sealed record ItemRequestData(
    Func<ushort, ulong> VanillaEqp,
    Func<EquipSlot, ushort, List<ModImcOverride>?> GetImcOverridesForcingV1,
    Func<WeaponModel, List<ModImcOverride>?> GetWeaponImcOverridesForcingV1,
    Func<CreatureModel, List<ModImcOverride>?> GetCreatureImcOverridesForcingV1,
    Func<PortSubject, IReadOnlyList<RaceModelEntry>, IReadOnlyList<RaceGender?>> MaterialRaces,
    Func<PortSubject, RaceGender, RaceGender> MaterialRaceFor,
    Func<PortSubject, string, RaceGender?, (string GamePath, MtrlInfo Material)?> FindVanillaMaterial,
    Func<PortSubject, HashSet<RaceGender>> GetNativeRaces,
    Func<RaceGender, bool, ushort, ushort> VanillaEqdp,
    Func<RaceGender, ushort, ushort?> VanillaHairSkeleton,
    Func<RaceGender, ushort, bool> HasHairSkeleton,
    Func<RaceGender, ushort, ushort?> HairUsingSkeleton,
    Func<string, bool> Exists,
    Func<string, VanillaModelInfo?> VanillaModel,
    Func<string, byte[]?> ReadVanilla,
    Func<string, IReadOnlyList<string>> PartAttributes)
{
    /// <summary>The game's own data, and the part tags of model files as <paramref name="models"/> reads them.</summary>
    public static ItemRequestData From(GameDataService game, ModelFileCache models) => new(
        game.VanillaEqp, game.GetImcOverridesForcingV1, game.GetWeaponImcOverridesForcingV1, game.GetCreatureImcOverridesForcingV1,
        game.MaterialRaces, game.MaterialRaceFor, game.FindVanillaMaterial, game.GetNativeRaces, game.VanillaEqdp,
        game.VanillaHairSkeleton, game.HasHairSkeleton, game.HairUsingSkeleton, game.Exists,
        path => game.GetVanillaModel(path, out _), game.VanillaFiles.TryReadBytes, path => models.Read(path).Attributes);
}
