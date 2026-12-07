namespace InstantEdit.Studio.Models;

/// <summary>Which sheet a <see cref="CreatureModel"/> comes from.</summary>
internal enum CreatureKind { Minion, Mount }

/// <summary>
/// One minion or mount model: its Companion or Mount row, name and icon, and the model it shows.
/// A monster model is one file (m8002b0001). A demihuman model (chocobos, magitek armour) is split
/// into parts like gear, and is listed once per part it has (<see cref="Part"/>).
/// <see cref="MaterialSet"/> is the material folder the minion's own IMC variant reads; the build
/// only uses it where Penumbra takes no IMC entries (see <see cref="CreatureNaming.TakesImc"/>).
/// </summary>
internal sealed record CreatureModel(CreatureKind Kind, uint RowId, string Name, uint Icon, bool Demihuman,
    ushort Id, ushort Body, ushort Variant, EquipSlot? Part, byte MaterialSet = 1)
{
    public string IdDisplay => Demihuman ? $"d{Id:D4}e{Body:D4}_{SlotInfo.KeyMap[Part ?? EquipSlot.Body]}" : $"m{Id:D4}b{Body:D4}";
}

/// <summary>
/// Game paths of minion and mount files: monsters in "chara/monster/m8002/obj/body/b0001",
/// demihumans in "chara/demihuman/d0001/obj/equipment/e0001", one model per part.
/// </summary>
internal static class CreatureNaming
{
    public static string Folder(CreatureModel c)
        => c.Demihuman ? $"chara/demihuman/d{c.Id:D4}/obj/equipment/e{c.Body:D4}" : $"chara/monster/m{c.Id:D4}/obj/body/b{c.Body:D4}";

    private static string Stem(CreatureModel c)
        => c.Demihuman ? $"d{c.Id:D4}e{c.Body:D4}_{SlotInfo.KeyMap[c.Part ?? EquipSlot.Body]}" : $"m{c.Id:D4}b{c.Body:D4}";

    public static string ModelGamePath(CreatureModel c) => $"{Folder(c)}/model/{Stem(c)}.mdl";

    public static string MaterialFolder(CreatureModel c, int set) => $"{Folder(c)}/material/v{System.Math.Max(set, 1):D4}";

    public static string TextureFolder(CreatureModel c) => $"{Folder(c)}/texture";

    public static string DefaultMaterialName(CreatureModel c, int letter)
        => $"mt_{Stem(c)}_{(char)('a' + System.Math.Max(letter, 1) - 1)}";

    public static string ImcGamePath(CreatureModel c) => $"{Folder(c)}/{(c.Demihuman ? 'e' : 'b')}{c.Body:D4}.imc";

    /// <summary>
    /// Whether Penumbra takes IMC entries for the model. It refuses monster ids in the weapon
    /// off-hand ranges (351-399, 1651-1699 and so on, see <see cref="WeaponNaming.ImcOwnerId"/>) as it
    /// does for weapons; a few mounts use such ids. Demihuman entries are always taken.
    /// </summary>
    public static bool TakesImc(CreatureModel c) => c.Demihuman || WeaponNaming.ImcOwnerId(c.Id) == c.Id;

    /// <summary>The name as the browser shows it: the sheets keep most names lower case ("cherry bomb").</summary>
    public static string DisplayName(string sheetName)
        => sheetName.Length == 0 ? sheetName : char.ToUpperInvariant(sheetName[0]) + sheetName[1..];
}
