using System;
using System.Linq;
using InstantEdit.Services.Physics;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services;

/// <summary>What the game itself has for a metadata entry, so a new one starts from it and only what is changed differs.</summary>
internal static class GameMetaValues
{
    public const string GmpPath = "chara/xls/equipmentparameter/gimmickparameter.gmp";

    /// <summary>The entry's value in the game, as meta.json would hold it; null when the game has none or it isn't read.</summary>
    public static JToken? Of(GameDataService game, JObject entry)
    {
        string Text(string path) => MetaEntryForm.Get(entry, path);
        ushort Id(string path) => ushort.TryParse(Text(path), out var id) ? id : (ushort)0;
        var race = RaceInfo.TryFromPenumbra(Text("Race"), Text("Gender"), out var code) ? RaceInfo.FromCode(code) : null;
        switch (MetaEntryForm.TypeOf(entry))
        {
            case MetaType.Eqp:
                return MetaEntryForm.Whole(game.VanillaEqp(Id("SetId")));
            case MetaType.Eqdp when race is { } worn && SlotInfo.TryFromPenumbra(Text("Slot"), out var slot):
                return (long)(game.VanillaEqdp(worn, SlotInfo.IsAccessory(slot), Id("SetId")) & EqdpInfo.Mask(slot));
            case MetaType.Est when race is { } wearer:
                return (long)(game.VanillaSkeleton(Text("Slot"), wearer, Id("SetId")) ?? 0);
            case MetaType.Gmp:
                return Visor(game.VanillaGmp(Id("SetId")));
            case MetaType.Rsp:
                int clan = MetaEntryForm.IndexOf(entry, "SubRace"), size = MetaEntryForm.IndexOf(entry, "Attribute");
                return clan >= 0 && size >= 0 && game.GetVanillaFileBytes(PhysicsPose.CharaMakeFile) is { } cmp && PhysicsPose.Size(cmp, clan + 1, size) is { } value
                    ? Math.Round((double)value, 6)
                    : null;
            case MetaType.Imc:
                return ImcPath(entry) is { } imc ? game.VanillaImc(imc.Path, imc.Part, Id("Variant")) : null;
            default:
                return null;
        }
    }

    /// <summary>The visor settings packed into a GMP entry: two flags, three rotations of 10 bits, two values of 4.</summary>
    internal static JObject Visor(ulong entry) => new()
    {
        ["Enabled"]   = (entry & 1) != 0,
        ["Animated"]  = (entry & 2) != 0,
        ["RotationA"] = (long)(entry >> 2 & 0x3FF),
        ["RotationB"] = (long)(entry >> 12 & 0x3FF),
        ["RotationC"] = (long)(entry >> 22 & 0x3FF),
        ["UnknownA"]  = (long)(entry >> 32 & 0xF),
        ["UnknownB"]  = (long)(entry >> 36 & 0xF),
    };

    /// <summary>The variant table an IMC entry is in and the part of it, or null when the entry names no model.</summary>
    internal static (string Path, int Part)? ImcPath(JObject entry)
    {
        string Number(string path) => MetaEntryForm.Get(entry, path).PadLeft(4, '0');
        var id = Number("PrimaryId");
        var body = Number("SecondaryId");
        int part = SlotInfo.TryFromPenumbra(MetaEntryForm.Get(entry, "EquipSlot"), out var slot) ? SlotInfo.ImcPartIndex(slot) : 0;
        return MetaEntryForm.Get(entry, "ObjectType") switch
        {
            "Equipment" => ($"chara/equipment/e{id}/e{id}.imc", part),
            "Accessory" => ($"chara/accessory/a{id}/a{id}.imc", part),
            "Weapon"    => ($"chara/weapon/w{id}/obj/body/b{body}/b{body}.imc", 0),
            "Monster"   => ($"chara/monster/m{id}/obj/body/b{body}/b{body}.imc", 0),
            "DemiHuman" => ($"chara/demihuman/d{id}/obj/equipment/e{body}/e{body}.imc", part),
            _           => null,
        };
    }
}
