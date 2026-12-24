using InstantEdit.Services;
using InstantEdit.Services.Materials;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// On Screen's refresh: when the list has to be made again (what the game has loaded differs from what the list was
/// made of), and which item and texture slot a row belongs to, read from the item sheets, the paths and the loaded
/// materials, since asking Penumbra for them stops the game for 200 to 350 ms.
/// </summary>
internal static class OnScreenRefreshScenarios
{
    public static void Run()
    {
        Freshness();
        Names();
        SafePaths();
    }

    private static void Freshness()
    {
        const long sample = SnapshotFreshness.SampleMs;
        var state = new SnapshotFreshness();
        Check(!state.Due(0, new(1, true), 1, false), "a list made of what is loaded stays");
        Check(!state.Due(sample, new(2, true), 1, false), "a change waits to settle");
        Check(state.Due(2 * sample, new(2, true), 1, false), "a settled change refreshes the list");
        Check(!state.Due(3 * sample, new(2, true), 2, false), "the new list matches");

        state = new SnapshotFreshness();
        Check(!state.Due(0, new(5, true), null, false) && state.Due(sample, new(5, true), null, false), "without a list one is made");

        // Files arriving one after another: a refresh while they load, and one more for what came after it.
        state = new SnapshotFreshness();
        ulong? captured = 0;
        var refreshes = new List<long>();
        for (long now = 0; now <= 6000; now += sample)
        {
            var loaded = (ulong)Math.Min(now / sample, 14) + 1;
            if (!state.Due(now, new(loaded, true), captured, false))
                continue;
            refreshes.Add(now);
            captured = loaded;
        }
        Check(refreshes[0] <= SnapshotFreshness.MaxWaitMs, "steady changes don't hold the list back past the longest wait");
        Check(captured == 15 && refreshes[^1] <= 14 * sample + 2 * sample, "what loads after a capture is caught soon after");

        state = new SnapshotFreshness();
        Check(!state.Due(0, new(2, false), 1, false) && !state.Due(1000, new(2, false), 1, false), "a character still loading waits");
        Check(state.Due(SnapshotFreshness.MaxWaitMs, new(2, false), 1, false), "one that never finishes loading is listed anyway");

        state = new SnapshotFreshness();
        Check(!state.Due(0, new(2, true), 1, false) && !state.Due(sample, new(1, true), 1, false), "a change that went back needs no refresh");
        Check(!state.Due(2 * sample, new(2, true), 1, false), "and the next change settles on its own time");

        state = new SnapshotFreshness();
        Check(!state.Due(0, new(1, true), 1, true), "a changed mod setting settles too");
        Check(state.Due(sample, new(1, true), 1, false), "and refreshes a list whose files are the same");
        Check(!state.Due(2 * sample, new(1, true), 1, false), "once");
    }

    private static void Names()
    {
        Check(ShaderPackages.All.SelectMany(package => package.Samplers).All(sampler => ResourceNames.Sampler(sampler.Id) == sampler.ShpkName),
            "every texture slot of the character shaders has its name");

        const nint shirt = 1, ring = 2, book = 3, skin = 10, cloth = 11, normal = 20, mask = 21, odd = 22;
        var worn = new WornNames(
            new Dictionary<nint, WornModel>
            {
                [shirt] = new(GameModelKind.Equipment, 1, 0, 3, EquipSlot.Body, "Body"),
                [ring] = new(GameModelKind.Accessory, 7, 0, 1, EquipSlot.RingLeft, "Finger"),
                [book] = new(GameModelKind.Weapon, 1735, 1, 5, null, "Mainhand"),
            },
            new Dictionary<nint, IReadOnlyList<(nint, uint)>>
            {
                // One texture in two slots, and one in a slot no name is known for.
                [cloth] = [(normal, ResourceNames.Crc("g_SamplerNormal")), (mask, ResourceNames.Crc("g_SamplerMask")),
                    (normal, ResourceNames.Crc("g_SamplerFlow")), (odd, 0x12345678)],
            });

        var imc = Node(ResourceType.Imc, "chara/equipment/e0001/e0001.imc");
        var textures = new[] { normal, mask, normal, odd }.Select(handle => Node(ResourceType.Tex, "chara/equipment/e0001/texture/x.tex", handle: handle)).ToArray();
        var skinRow = Node(ResourceType.Mtrl, "chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_a.mtrl", skin);
        var clothRow = Node(ResourceType.Mtrl, "chara/equipment/e0001/material/v0001/mt_c0201e0001_top_a.mtrl", cloth, children: textures);
        var shirtRow = Node(ResourceType.Mdl, "chara/equipment/e0001/model/c0201e0001_top.mdl", shirt, children: [skinRow, clothRow]);
        var ringRow = Node(ResourceType.Mdl, "chara/accessory/a0007/model/c0101a0007_ril.mdl", ring);
        var bookRow = Node(ResourceType.Mdl, "chara/weapon/w1735/obj/body/b0001/model/w1735b0001.mdl", book);
        var bookBones = Node(ResourceType.Sklb, "chara/weapon/w1735/skeleton/base/b0001/skl_w1735b0001.sklb");

        string? Item(WornModel model) => model switch { { Set: 1, Variant: 3 } => "Shirt", { Set: 7 } => "Band", { Set: 1735 } => "Book", _ => null };
        var names = ResourceNames.Of(Tree(imc, shirtRow, ringRow, bookRow, bookBones), worn, Item, null);
        Check(names[shirtRow] == ("Shirt", "Body") && names[imc].Name.Contains("Shirt", StringComparison.Ordinal), "a gear model and its IMC file take the item of the worn variant");
        Check(names[ringRow].Name.Contains("Band", StringComparison.Ordinal), "a ring takes its item");
        Check(names[bookRow] == ("Book", "Mainhand") && names[bookBones] == ("Book", "Mainhand"), "a weapon and its skeleton take the item");
        Check(textures.Select(row => names[row].Name).SequenceEqual(["g_SamplerNormal", "g_SamplerMask", "g_SamplerFlow", ""]),
            "textures take their slots in order, and an unknown slot leaves the file name");
        Check(ResourceNames.Of(Tree(shirtRow), worn, _ => null, null)[shirtRow] == ("", "Body"), "without an item the row falls back to its file name");

        var wings = Node(ResourceType.Mdl, "chara/monster/m0001/obj/body/b0001/model/m0001b0001.mdl");
        var wingBones = Node(ResourceType.Sklb, "chara/monster/m0001/skeleton/base/b0001/skl_m0001b0001.sklb");
        names = ResourceNames.Of(Tree(wings, wingBones), WornNames.None, _ => null, "Small Bird");
        Check(names[wings].Name == "Small Bird" && names[wingBones].Name == "Small Bird", "a minion's files carry its name");
    }

    private static void SafePaths()
    {
        Check(ModPaths.IsSafeGamePath("chara/equipment/e0001/model/c0101e0001_top.mdl"), "a game model path is safe");
        Check(!ModPaths.IsSafeGamePath("chara/equipment//c0101e0001_top.mdl"), "an empty segment is not safe");
        Check(!ModPaths.IsSafeGamePath("chara/../c0101e0001_top.mdl"), "a parent segment is not safe");
        Check(!ModPaths.IsSafeGamePath("chara/e0001/c0101e0001_top.tex"), "another extension is not safe");
        Check(!ModPaths.IsSafeGamePath("chara/e0001/c0101e0001:top.mdl"), "an invalid file name character is not safe");
        Check(!ModPaths.IsSafeGamePath("chara\\e0001\\c0101e0001_top.mdl"), "a backslash is not safe");
    }

    private static ResourceTreeDto Tree(params ResourceNodeDto[] nodes) => new() { Name = "Player", RaceCode = 801, Nodes = [.. nodes] };

    private static ResourceNodeDto Node(ResourceType type, string gamePath, nint address = 0, nint handle = 0, ResourceNodeDto[]? children = null)
        => new()
        {
            Type = type,
            Icon = default,
            Name = null,
            GamePath = gamePath,
            ActualPath = gamePath,
            ObjectAddress = address,
            ResourceHandle = handle,
            Children = [.. children ?? []],
        };
}
