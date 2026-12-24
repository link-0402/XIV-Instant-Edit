using System.Text.RegularExpressions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Services.GameFiles;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using Lumina.Excel.Sheets;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using RenderMaterial = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material;

namespace InstantEdit.Services;

/// <summary> The gear or weapon one loaded model shows, which its path alone doesn't tell: the variant picks the item. </summary>
internal readonly record struct WornModel(GameModelKind Kind, ushort Set, ushort Body, int Variant, EquipSlot? Slot, string Icon);

/// <summary> What naming a tree needs from the running game: gear by model address, and per material address its textures' handles with their sampler's CRC. </summary>
internal sealed record WornNames(IReadOnlyDictionary<nint, WornModel> Models, IReadOnlyDictionary<nint, IReadOnlyList<(nint Texture, uint Sampler)>> Samplers)
{
    public static WornNames None { get; } = new(new Dictionary<nint, WornModel>(), new Dictionary<nint, IReadOnlyList<(nint, uint)>>());
}

/// <summary>
/// The names and icons of On Screen's rows. Penumbra can add them to its trees, but reads the character's shader
/// packages from the game's data for that: 200 to 350 ms on the framework thread and 93 MB, for every new outfit.
/// So the trees are asked for without names, and named here from the item sheets, the paths and the loaded materials.
/// </summary>
internal static partial class ResourceNames
{
    /// <summary> The slot icons, by name as <see cref="Ui.ResourceViews.NormalizeSlotIcon"/> reads them. </summary>
    private static readonly (EquipSlot Slot, string Icon)[] GearSlots =
    [
        (EquipSlot.Head, "Head"), (EquipSlot.Body, "Body"), (EquipSlot.Hands, "Hands"), (EquipSlot.Legs, "Legs"), (EquipSlot.Feet, "Feet"),
        (EquipSlot.Earring, "Ears"), (EquipSlot.Neck, "Neck"), (EquipSlot.Wrists, "Wrists"),
        (EquipSlot.RingRight, "Finger"), (EquipSlot.RingLeft, "Finger"),
    ];

    /// <summary> The model slot of a person's facewear. </summary>
    private const int GlassesSlot = 16;

    private const string Unknown = "Unknown", Customization = "Customization";

    /// <summary> The texture slots the game's character, weapon and monster shaders name, by the CRC the loaded shader package keeps. </summary>
    private static readonly Dictionary<uint, string> SamplerNames = new[]
    {
        "g_SamplerNormal", "g_SamplerNormal2", "g_SamplerMask", "g_SamplerIndex", "g_SamplerDiffuse", "g_SamplerSpecular", "g_SamplerFlow",
        "g_SamplerWrinklesMask", "g_SamplerCatchlight", "g_SamplerTable", "g_SamplerEnvMap", "g_SamplerSphereMap", "g_SamplerReflectionArray",
        "g_SamplerReflection", "g_SamplerDecal", "g_SamplerTileNormal", "g_SamplerTileOrb", "g_SamplerColorMap0", "g_SamplerColorMap1",
        "g_SamplerNormalMap0", "g_SamplerNormalMap1", "g_SamplerSpecularMap0", "g_SamplerSpecularMap1", "g_SamplerWaveMap", "g_SamplerWaveMap1",
    }.ToDictionary(Crc);

    /// <summary> The sampler a CRC names, or null for one not known. </summary>
    internal static string? Sampler(uint crc) => SamplerNames.GetValueOrDefault(crc);

    /// <summary> A shader name's id: CRC-32 with no inversion before or after. </summary>
    internal static uint Crc(string name)
    {
        var crc = 0u;
        foreach (var c in name)
        {
            crc ^= (byte)c;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return crc;
    }

    /// <summary> Every node's name (empty when only its file name describes it) and icon. </summary>
    /// <param name="itemName">The item that shows a model, or null.</param>
    /// <param name="creature">The minion's, mount's or summon's own name; null for a person.</param>
    public static IReadOnlyDictionary<ResourceNodeDto, (string Name, string Icon)> Of(ResourceTreeDto tree, WornNames worn,
        Func<WornModel, string?> itemName, string? creature)
    {
        var names = new Dictionary<ResourceNodeDto, (string, string)>(ReferenceEqualityComparer.Instance);
        var roots = tree.Nodes ?? [];
        // Each set's item, for the IMC file and skeleton that come with its model.
        var bySet = new Dictionary<string, (string Name, string Icon)>(StringComparer.Ordinal);
        foreach (var root in roots.Where(root => root.Type == ResourceType.Mdl))
        {
            var name = worn.Models.TryGetValue(root.ObjectAddress, out var model)
                ? (Item(model) ?? string.Empty, model.Icon)
                : FromPath(root) ?? (creature ?? string.Empty, Unknown);
            names[root] = name;
            if (SetFolder(root.GamePath) is { } set)
                bySet.TryAdd(set, name);
            Below(root, name);
        }

        var loose = 0;
        foreach (var root in roots.Where(root => root.Type != ResourceType.Mdl))
        {
            var item = SetFolder(root.GamePath) is { } set && bySet.TryGetValue(set, out var known) ? known : ((string Name, string Icon)?)null;
            names[root] = root.Type switch
            {
                ResourceType.Imc => item is { Name.Length: > 0 } ? ($"IMC: {item.Value.Name}", item.Value.Icon) : ("IMC", item?.Icon ?? Unknown),
                // A person's own two: the face paint, then the crest or tattoo on the body.
                ResourceType.Tex => (loose++ == 0 ? "Face Decal" : "Legacy Body Decal", Unknown),
                ResourceType.Pbd => ("Racial Deformer", Unknown),
                _ => item ?? FromPath(root) ?? (creature is null ? Kind(root) : $"{creature} ({Kind(root)})", Unknown),
            };
            Below(root, names[root]);
        }
        return names;

        string? Item(WornModel model)
        {
            var name = itemName(model);
            return name is null ? null : model.Slot switch
            {
                EquipSlot.RingRight => "R: " + name,
                EquipSlot.RingLeft => "L: " + name,
                _ => name,
            };
        }

        void Below(ResourceNodeDto parent, (string Name, string Icon) named)
        {
            var materials = 0;
            var samplers = worn.Samplers.GetValueOrDefault(parent.ObjectAddress)?.ToList();
            foreach (var child in parent.Children ?? [])
            {
                names[child] = child.Type switch
                {
                    ResourceType.Mtrl => Material(child, named, materials++),
                    ResourceType.Tex when parent.Type == ResourceType.Mtrl => (SamplerOf(samplers, child.ResourceHandle) ?? string.Empty, Unknown),
                    ResourceType.Tex => (DecalPath().Match(child.GamePath ?? string.Empty) is { Success: true } decal
                        ? $"Equipment Decal {int.Parse(decal.Groups[1].Value)}" : "Decal", Unknown),
                    ResourceType.Shpk => ("Shader Package", Unknown),
                    _ => FromPath(child) ?? (Kind(child), Unknown),
                };
                Below(child, names[child]);
            }
        }
    }

    private static (string Name, string Icon) Material(ResourceNodeDto node, (string Name, string Icon) model, int index)
    {
        // The body's skin is named after the race it is made for; the rest by their place in the model.
        if (FeaturePath().Match(node.GamePath ?? string.Empty) is { Success: true } feature)
        {
            if (feature.Groups[2].Value == "body")
                return ($"{Race(feature)} Skin", Unknown);
            var file = feature.Groups[4].Value;
            var part = file.Contains("_iri_") ? "Iris" : file.Contains("_etc_") ? "Etc" : file.Contains("_acc_") ? "Accessory" : null;
            if (part is not null)
                return ($"{Race(feature)} {Part(feature)} ({part})", Customization);
        }
        return ($"Material #{index}", model.Icon);
    }

    /// <summary> The first use of a texture in its material that hasn't named a row yet: a texture can fill two slots. </summary>
    private static string? SamplerOf(List<(nint Texture, uint Sampler)>? samplers, nint texture)
    {
        var index = samplers?.FindIndex(sampler => sampler.Texture == texture) ?? -1;
        if (index < 0)
            return null;
        var name = Sampler(samplers![index].Sampler);
        samplers.RemoveAt(index);
        return name;
    }

    /// <summary> The name of a person's own model or skeleton: "Female Miqo'te Hair 4". </summary>
    private static (string Name, string Icon)? FromPath(ResourceNodeDto node)
    {
        if (FeaturePath().Match(node.GamePath ?? string.Empty) is not { Success: true } match)
            return null;
        var file = node.Type == ResourceType.Mdl ? string.Empty : $" ({Kind(node)})";
        return ($"{Race(match)} {Part(match)} {int.Parse(match.Groups[3].Value)}{file}", match.Groups[2].Value is "body" or "base" ? Unknown : Customization);
    }

    private static string Race(Match feature) => GameRaces.Label(ushort.Parse(feature.Groups[1].Value));

    private static string Part(Match feature) => feature.Groups[2].Value switch
    {
        "face" => "Face",
        "hair" => "Hair",
        "tail" => "Tail",
        "zear" => "Ears",
        "met" => "Headgear",
        "top" => "Top",
        _ => "Body",
    };

    private static string Kind(ResourceNodeDto node) => node.Type switch
    {
        ResourceType.Sklb => (node.GamePath ?? string.Empty).EndsWith("skl_material.sklb", StringComparison.Ordinal) ? "Material Animation Skeleton" : "Skeleton",
        ResourceType.Skp => "Skeleton Parameters",
        ResourceType.Phyb => "Physics",
        ResourceType.Eid => "Attach Points",
        ResourceType.Pap => "Animation",
        ResourceType.Kdb => "KineDriver Module",
        _ => node.Type.ToString(),
    };

    /// <summary> The folder every file of a gear set, weapon or creature is in ("chara/equipment/e6003/"), or null for other paths. </summary>
    private static string? SetFolder(string? gamePath)
        => SetPath().Match(gamePath ?? string.Empty) is { Success: true } match ? match.Value : null;

    [GeneratedRegex(@"^chara/human/c(\d{4})/(?:obj|skeleton)/([a-z]+)/[a-z](\d{4})/(.*)$")]
    private static partial Regex FeaturePath();

    [GeneratedRegex("^chara/(?:equipment|accessory|weapon|monster|demihuman)/[a-z][0-9]{4}/")]
    private static partial Regex SetPath();

    [GeneratedRegex(@"decal_equip/.*?(\d+)\.tex$")]
    private static partial Regex DecalPath();

    /// <summary> Reads what a tree's names need from the draw object it was made of, in the same framework visit. </summary>
    public static unsafe WornNames Read(ResourceTreeDto tree, CharacterBase* drawObject)
    {
        if (drawObject == null)
            return WornNames.None;
        var models = new Dictionary<nint, WornModel>();
        if (drawObject->GetModelType() == CharacterBase.ModelType.Human)
        {
            var human = (Human*)drawObject;
            var gear = &human->Head;
            for (var slot = 0; slot < GearSlots.Length; slot++)
                AddModel(slot, GameModelKindOf(GearSlots[slot].Slot), gear[slot].Id, gear[slot].Variant, GearSlots[slot].Slot, GearSlots[slot].Icon);
            // Facewear has no gear slot of its own, and its names come from another sheet.
            AddModel(GlassesSlot, GameModelKind.Equipment, human->Glasses0.Id, human->Glasses0.Variant, null, "Head");
        }

        var weapons = 0;
        foreach (var child in drawObject->DrawObject.Object.ChildObjects)
        {
            if (child->GetObjectType() != ObjectType.CharacterBase || ((CharacterBase*)child)->GetModelType() != CharacterBase.ModelType.Weapon)
                continue;
            var weapon = (Weapon*)child;
            var held = &weapon->CharacterBase;
            var icon = weapons++ == 0 ? "Mainhand" : "Offhand";
            for (var slot = 0; held->Models != null && slot < held->SlotCount; slot++)
                if (held->Models[slot] != null)
                    models.TryAdd((nint)held->Models[slot], new WornModel(GameModelKind.Weapon, weapon->ModelSetId, weapon->SecondaryId, weapon->Variant, null, icon));
        }

        var samplers = new Dictionary<nint, IReadOnlyList<(nint, uint)>>();
        AddSamplers(tree.Nodes);
        return new WornNames(models, samplers);

        void AddModel(int slot, GameModelKind kind, ushort set, byte variant, EquipSlot? equipSlot, string icon)
        {
            if (drawObject->Models != null && slot < drawObject->SlotCount && drawObject->Models[slot] != null)
                models.TryAdd((nint)drawObject->Models[slot], new WornModel(kind, set, 0, variant, equipSlot, icon));
        }

        void AddSamplers(List<ResourceNodeDto>? nodes)
        {
            foreach (var node in nodes ?? [])
            {
                // A material node's object is the loaded render material.
                if (node.Type == ResourceType.Mtrl && node.ObjectAddress != nint.Zero && !samplers.ContainsKey(node.ObjectAddress))
                    samplers[node.ObjectAddress] = SamplersOf((RenderMaterial*)node.ObjectAddress);
                AddSamplers(node.Children);
            }
        }
    }

    private static GameModelKind GameModelKindOf(EquipSlot slot) => SlotInfo.IsAccessory(slot) ? GameModelKind.Accessory : GameModelKind.Equipment;

    private static unsafe IReadOnlyList<(nint, uint)> SamplersOf(RenderMaterial* material)
    {
        var handle = material->MaterialResourceHandle;
        var package = handle == null || handle->ShaderPackageResourceHandle == null ? null : handle->ShaderPackageResourceHandle->ShaderPackage;
        if (package == null || package->Textures == null || material->Textures == null)
            return [];
        var found = new List<(nint, uint)>(material->TextureCount);
        for (var i = 0; i < material->TextureCount; i++)
        {
            var texture = material->Textures[i];
            if (texture.Texture == null)
                continue;
            for (var slot = 0; slot < package->TextureCount; slot++)
                if (package->Textures[slot].Id == texture.Id)
                {
                    found.Add(((nint)texture.Texture, package->Textures[slot].CRC));
                    break;
                }
        }
        return found;
    }
}

/// <summary> The item names <see cref="ResourceNames"/> shows, from the game's sheets. Any thread; the first name reads the sheets. </summary>
internal sealed class WornItemNames(GameDataService gameData, IDataManager data)
{
    private readonly Lazy<IReadOnlyDictionary<(ushort Set, int Variant), string>> _facewear = new(() =>
    {
        var names = new Dictionary<(ushort, int), string>();
        foreach (var row in data.GetExcelSheet<Glasses>())
            if (row.Model != 0 && row.Name.ExtractText() is { Length: > 0 } name)
                names.TryAdd(((ushort)row.Model, (byte)(row.Model >> 16)), name);
        return names;
    });

    public string? Of(WornModel model)
        => gameData.Names(model.Kind, model.Set, model.Body, model.Slot, model.Variant) is [var name, ..] ? name
            : model is { Kind: GameModelKind.Equipment, Slot: null or EquipSlot.Head } ? _facewear.Value.GetValueOrDefault((model.Set, model.Variant))
            : null;
}
