using System.Buffers.Binary;
using System.Text.Json.Nodes;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The item effect editor's plan: which gear model a path names, the slot's rows read from an IMC file with the collection's or
/// mod's edits over them, the effect id a new effect goes under, and the IMC edits and files a change writes for every variant.
/// </summary>
internal static class ItemEffectScenarios
{
    public static void Run(string testRoot)
    {
        CheckTargets();
        CheckRows();
        CheckIds();
        CheckWrites();
        CheckModWrites(testRoot);
        CheckSaveMod(testRoot);
    }

    /// <summary>
    /// The mod a save goes into first: the one the shown effect comes from when it isn't the gear's, else the one a save made, on the
    /// option with the effect's file; a second save there replaces the first.
    /// </summary>
    private static void CheckSaveMod(string testRoot)
    {
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        var rows = new ItemEffectRows(body, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 2, 0, 0))], new HashSet<byte>());
        var gameImc = Imc(Row((1, 0, 2), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0)));
        var none = new Dictionary<string, byte[]>();
        var root = Path.Combine(testRoot, "ItemEffectSaveMods");
        var folder = Path.Combine(root, "Aura Top");
        Directory.CreateDirectory(folder);
        ItemEffectModWrite.CreateMod(folder, "Aura Top", "Someone", "Effect for a top.", ItemEffectPlan.Write(rows, new ItemEffectChange([7, 7], false, none, null)));
        var meta = PenumbraModMeta.Load(folder);
        var effect = body.EffectPath(1);
        var file = ItemEffectModWrite.MappedFile(folder, meta, OptionRef.Default, effect)!;

        var mods = new Dictionary<string, string> { ["Ring Mod"] = "Ring Mod", ["aura top"] = "Aura Top (renamed)" };
        var shown = ItemEffectMod.Of(file, root, mods);
        Require(shown is { Directory: "aura top", Name: "Aura Top (renamed)" } && File.Exists(Path.Combine(shown.Folder, shown.RelPath)),
            "item effect: the shown effect's file names the installed mod it comes from");
        Require(ItemEffectMod.Of(effect, root, mods) == null && ItemEffectMod.Of(Path.Combine(testRoot, "cache", "ve0001.avfx"), root, mods) == null &&
                ItemEffectMod.Of(Path.Combine(root, "Other", "ve0001.avfx"), root, mods) == null && ItemEffectMod.Of(file, null, mods) == null,
            "item effect: a game file, or a file outside the installed mods, comes from no mod");

        var made = new ItemEffectMod("Glow Top", "Glow Top", Path.Combine(root, "Glow Top"));
        Require(ItemEffectMod.Above(shown, null, "Ring Mod") == shown && ItemEffectMod.Above(shown, made, "Ring Mod") == shown &&
                ItemEffectMod.Above(shown, null, null) == shown,
            "item effect: a save is offered into the mod the shown effect comes from when it isn't the gear's");
        Require(ItemEffectMod.Above(shown, null, "Aura Top") == null && ItemEffectMod.Above(null, null, "Ring Mod") == null,
            "item effect: the gear's own mod is offered once");
        Require(ItemEffectMod.Above(null, made, "Ring Mod") == made && ItemEffectMod.Above(shown, made, "Aura Top") == made,
            "item effect: a mod just saved without an effect file is still offered");

        Require(InstantEdit.Studio.ModHandoffCopies.Options(meta, [effect], shown!.RelPath, (_, _) => false) is [{ UsesSource: true, Key: var key }] &&
                OptionRef.Parse(key) == OptionRef.Default,
            "item effect: the option with the effect's file is the one a save starts on");
        ItemEffectModWrite.Apply(folder, meta, OptionRef.Default,
            new ItemEffectSave(rows with { Rows = [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 2, 1, 0))] }, new ItemEffectChange([8, 8], false, none, null, Own: 1), gameImc),
            new HashSet<string>());
        Require(File.ReadAllBytes(ItemEffectModWrite.MappedFile(folder, meta, OptionRef.Default, effect)!) is [8, 8] &&
                meta.Manipulations(OptionRef.Default).Count() == 1,
            "item effect: a second save into the mod of the first replaces what it shows");
    }

    /// <summary>An IMC file of five parts: <paramref name="rows"/>[variant][part] as (material, vfx, sound).</summary>
    internal static byte[] Imc(params (byte Material, byte Vfx, byte Sound)[][] rows)
    {
        var bytes = new byte[4 + rows.Length * 5 * 6];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(rows.Length - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 0x1F);
        for (var v = 0; v < rows.Length; v++)
            for (var p = 0; p < 5; p++)
            {
                var at = 4 + (v * 5 + p) * 6;
                var (material, vfx, sound) = rows[v][p];
                bytes[at] = material;
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at + 2), (ushort)(0x3FF | (sound << 10)));
                bytes[at + 4] = vfx;
            }
        return bytes;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    internal static (byte, byte, byte)[] Row(params (byte, byte, byte)[] parts) => parts;

    private static void CheckTargets()
    {
        Require(ItemEffectTarget.FromModel("chara/equipment/e0002/model/c0101e0002_top.mdl") is { Set: 2, Slot: ItemEffectSlot.Body, IsAccessory: false, Part: 1, EquipSlot: 4, HasSound: true } &&
                ItemEffectTarget.FromModel("chara/accessory/a0087/model/c0201a0087_ear.mdl") is { Set: 87, Slot: ItemEffectSlot.Ears, IsAccessory: true, Part: 0, EquipSlot: 9, HasSound: false } &&
                ItemEffectTarget.FromModel("chara/equipment/e0408/model/c1801e0408_sho.mdl") is { Slot: ItemEffectSlot.Feet, Part: 4, EquipSlot: 8 },
            "item effect: a gear model path names its set and slot");
        Require(ItemEffectTarget.FromModel("chara/accessory/a0016/model/c0101a0016_nek.mdl") is { Slot: ItemEffectSlot.Neck, Part: 1, EquipSlot: 10 } &&
                ItemEffectTarget.FromModel("chara/accessory/a0016/model/c0101a0016_wrs.mdl") is { Set: 16, Slot: ItemEffectSlot.Wrists, IsAccessory: true, Part: 2, EquipSlot: 11, HasSound: false } &&
                ItemEffectTarget.FromModel("chara/accessory/a0016/model/c0101a0016_rir.mdl") is { Slot: ItemEffectSlot.RFinger, IsAccessory: true, Part: 3, EquipSlot: 12 } &&
                ItemEffectTarget.FromModel("chara/accessory/a0016/model/c0101a0016_ril.mdl") is { Slot: ItemEffectSlot.LFinger, IsAccessory: true, Part: 4, EquipSlot: 14 },
            "item effect: neck, wrist and ring model paths name their accessory slot");
        Require(ItemEffectTarget.FromModel("chara/equipment/e0016/model/c0101e0016_wrs.mdl") == null &&
                ItemEffectTarget.FromModel("chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl") == null &&
                ItemEffectTarget.FromModel("chara/equipment/e0002/material/v0001/mt_c0101e0002_top_a.mtrl") == null,
            "item effect: weapons and other files aren't offered");
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        var neck = new ItemEffectTarget(16, ItemEffectSlot.Neck);
        Require(body.EffectPath(1) == "chara/equipment/e0002/vfx/eff/ve0001.avfx" && neck.EffectPath(12) == "chara/accessory/a0016/vfx/eff/va0012.avfx" &&
                body.ImcPath == "chara/equipment/e0002/e0002.imc" && neck.ImcPath == "chara/accessory/a0016/a0016.imc",
            "item effect: the effect and IMC paths follow the set's folder");
    }

    private static void CheckRows()
    {
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        var file = Imc(
            Row((1, 0, 0), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 1)),
            Row((1, 3, 0), (2, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 1)),
            Row((1, 0, 0), (3, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 1)));
        var rows = ItemEffectRows.From(body, file, []);
        Require(rows is { Rows: [{ Variant: 0 }, { Variant: 1, Entry.MaterialId: 2 }, { Variant: 2, Entry.MaterialId: 3 }], Ids: [], Sound: 2 } &&
                rows.OtherIds.SetEquals([3]),
            "item effect: the slot's rows are every variant from the default row on; the other slots' effect ids are kept apart");

        JsonNode Edit(string type, string slot, int set, int variant, int vfx, int sound, int material = 1) => new JsonObject
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JsonObject
            {
                ["Entry"] = new JsonObject
                {
                    ["MaterialId"] = material, ["DecalId"] = 0, ["VfxId"] = vfx, ["MaterialAnimationId"] = 0, ["AttributeMask"] = 1023, ["SoundId"] = sound,
                },
                ["PrimaryId"] = set, ["SecondaryId"] = 0, ["Variant"] = variant, ["ObjectType"] = type, ["EquipSlot"] = slot, ["BodySlot"] = "Unknown",
            },
        };
        var edited = ItemEffectRows.From(body, file, [
            Edit("Equipment", "Body", 2, 1, 5, 1, material: 7), Edit("Equipment", "Body", 2, 4, 5, 1),
            Edit("Equipment", "Body", 3, 1, 9, 0), Edit("Accessory", "Neck", 2, 1, 9, 0), Edit("Equipment", "Legs", 2, 2, 6, 0),
            JsonNode.Parse("""{"Type":"Eqp","Manipulation":{}}"""), null]);
        Require(edited is { Rows: [{ Variant: 0, Entry.VfxId: 0 }, { Variant: 1, Entry: { VfxId: 5, MaterialId: 7, SoundId: 1 } }, { Variant: 2 }, { Variant: 4, Entry.VfxId: 5 }] } &&
                edited.OtherIds.SetEquals([3, 6]) && edited.Ids is [5] && edited.Sound == null,
            "item effect: edits for the set's slot replace rows, a variant past the file's adds one, other sets, kinds and slots stay apart");
        Require(ItemEffectRows.From(body, [1, 2], []) == null, "item effect: an IMC file that can't be read gives no rows");
    }

    private static void CheckIds()
    {
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        ItemEffectRows Rows(byte[] ids, params byte[] others) => new(body, [.. ids.Select((id, i) => new ItemEffectRow((byte)i, new ImcEntry(1, 0, 0x3FF, 0, id, 0)))],
            others.ToHashSet());
        Require(ItemEffectPlan.Id(Rows([0, 0])) == 1, "item effect: an item without an effect gets the lowest id");
        Require(ItemEffectPlan.Id(Rows([0, 4], 1)) == 4, "item effect: an id the slot already uses alone is kept");
        Require(ItemEffectPlan.Id(Rows([0, 1], 1, 2)) == 3, "item effect: an id another slot shares isn't reused, the lowest free one is taken");
        Require(ItemEffectPlan.Id(Rows([3, 2], 2)) == 3, "item effect: of the slot's own ids, the lowest one no other slot uses is kept");
    }

    private static void CheckWrites()
    {
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        var rows = new ItemEffectRows(body, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 2, 0, 0)), new ItemEffectRow(1, new ImcEntry(4, 2, 0x155, 2, 0, 3))],
            new HashSet<byte> { 1 });
        var texture = new Dictionary<string, byte[]> { ["vfx/instant_edit/aura_1.atex"] = [9] };
        var added = ItemEffectPlan.Write(rows, new ItemEffectChange([7, 7], false, texture, null));
        Require(added is { VfxId: 2, Imc: [{ Variant: 0, VfxId: 2, MaterialId: 1, SoundId: 2 }, { Variant: 1, VfxId: 2, MaterialId: 4, DecalId: 2, AttributeMask: 0x155, MaterialAnimationId: 3 }] } &&
                added.Imc.All(m => m is { Set: 2, ObjectType: ImcManipulation.Equipment, EquipSlot: 4, Body: 0 }) &&
                added.Files.Count == 2 && added.Files["chara/equipment/e0002/vfx/eff/ve0002.avfx"] is [7, 7] && added.Files.ContainsKey("vfx/instant_edit/aura_1.atex"),
            "item effect: a new effect goes on every variant row under a free id, the rows' other fields kept, with its file and the library's");

        var removed = ItemEffectPlan.Write(rows with { Rows = [.. rows.Rows.Select(r => r with { Entry = r.Entry with { VfxId = 5 } })] },
            new ItemEffectChange(null, true, texture, null));
        Require(removed is { VfxId: 0, Files.Count: 0, Imc: [{ VfxId: 0 }, { VfxId: 0, MaterialId: 4 }] }, "item effect: removing sets every row's effect to 0 and writes no file");

        var sound = ItemEffectPlan.Write(rows, new ItemEffectChange(null, false, texture, 5));
        Require(sound is { Files.Count: 0, Imc: [{ SoundId: 5, VfxId: 0 }, { SoundId: 5, VfxId: 0 }] }, "item effect: a sound change alone keeps the effect and writes no file");
        Require(ItemEffectPlan.Write(rows, new ItemEffectChange(null, false, texture, null)).IsEmpty, "item effect: no change writes nothing");

        var ears = new ItemEffectRows(new ItemEffectTarget(87, ItemEffectSlot.Ears), [new ItemEffectRow(1, new ImcEntry(1, 0, 0x3FF, 0, 0, 0))], new HashSet<byte>());
        var ear = ItemEffectPlan.Write(ears, new ItemEffectChange([1], false, new Dictionary<string, byte[]>(), 5));
        Require(ear is { Imc: [{ SoundId: 0, VfxId: 1, ObjectType: ImcManipulation.Accessory, EquipSlot: 9 }] } &&
                ear.Files.ContainsKey("chara/accessory/a0087/vfx/eff/va0001.avfx"),
            "item effect: an accessory gets its effect as an Accessory edit and never a sound");
        var leftRing = new ItemEffectTarget(16, ItemEffectSlot.LFinger);
        var ring = ItemEffectPlan.Write(new ItemEffectRows(leftRing, [new ItemEffectRow(1, new ImcEntry(1, 0, 0x3FF, 0, 0, 0))], new HashSet<byte>()),
            new ItemEffectChange([3], false, new Dictionary<string, byte[]>(), null));
        var ringBack = ItemEffectRows.From(leftRing, Imc(Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)), Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0))),
            InstantEdit.Services.Animations.AnimationMetadata.Decode(PenumbraMetaEncoder.Encode([], ring.Imc)));
        var rightRing = ItemEffectRows.From(leftRing with { Slot = ItemEffectSlot.RFinger }, Imc(Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)),
            Row((1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0))), InstantEdit.Services.Animations.AnimationMetadata.Decode(PenumbraMetaEncoder.Encode([], ring.Imc)));
        Require(ring is { Imc: [{ VfxId: 1, ObjectType: ImcManipulation.Accessory, EquipSlot: 14 }] } && ring.Files.ContainsKey("chara/accessory/a0016/vfx/eff/va0001.avfx") &&
                ringBack is { Ids: [1] } && rightRing is { Ids: [] } && rightRing.OtherIds.SetEquals([1]),
            "item effect: a left ring's edit reads back as the left ring's rows only");
        var encoded = InstantEdit.Services.Animations.AnimationMetadata.Decode(PenumbraMetaEncoder.Encode([], added.Imc));
        var back = ItemEffectRows.From(body, Imc(Row((1, 0, 2), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0)), Row((1, 0, 0), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0))), encoded);
        Require(back is { Ids: [2], Rows: [{ Entry.VfxId: 2 }, { Entry: { VfxId: 2, MaterialId: 4 } }] },
            "item effect: the written edits read back from the collection's meta as the slot's rows");
        // The item's own effect edited: only the rows using it change, under its own id, or a free one when another slot shares it.
        var mixed = new ItemEffectRows(body, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 0, 2, 0)), new ItemEffectRow(1, new ImcEntry(1, 0, 0x3FF, 0, 2, 0)),
            new ItemEffectRow(2, new ImcEntry(1, 0, 0x3FF, 0, 5, 0))], new HashSet<byte> { 1 });
        var moved = ItemEffectPlan.Write(mixed, new ItemEffectChange([8], false, texture, null, Own: 2));
        Require(moved is { VfxId: 2, Imc: [{ Variant: 0, VfxId: 2 }, { Variant: 1, VfxId: 2 }] } && moved.Files.ContainsKey(body.EffectPath(2)),
            "item effect: the item's own effect edited changes only the rows that show it");
        var shared = ItemEffectPlan.Write(mixed with { OtherIds = new HashSet<byte> { 1, 2 } }, new ItemEffectChange([8], false, texture, null, Own: 2));
        Require(shared is { VfxId: 3, Imc: [{ Variant: 0, VfxId: 3 }, { Variant: 1, VfxId: 3 }] } && shared.Files.ContainsKey(body.EffectPath(3)),
            "item effect: the item's own effect another slot shares moves to an id nothing of the set uses");
        var withSound = ItemEffectPlan.Write(mixed, new ItemEffectChange([8], false, texture, 4, Own: 2));
        Require(withSound is { Imc: [{ VfxId: 2, SoundId: 4 }, { VfxId: 2, SoundId: 4 }, { Variant: 2, VfxId: 5, SoundId: 4 }] },
            "item effect: a sound change still goes on every row, the other effect kept");

        // Saved into a place of a mod: the fields the change doesn't set come from that place's rows, not the collection's.
        var place = new ItemEffectRows(body, [new ItemEffectRow(0, new ImcEntry(6, 1, 0x0F0, 3, 7, 2))], new HashSet<byte>());
        var rebased = ItemEffectPlan.Write(rows, new ItemEffectChange([7, 7], false, texture, null), place);
        Require(rebased is { Imc: [{ Variant: 0, VfxId: 2, MaterialId: 6, DecalId: 1, AttributeMask: 0x0F0, SoundId: 3, MaterialAnimationId: 2 },
                { Variant: 1, VfxId: 2, MaterialId: 4, DecalId: 2, AttributeMask: 0x155 }] },
            "item effect: a save keeps the place's own fields; a variant the place lacks keeps the item's");

        Require(ItemEffectPlan.SoundPath(0) == "sound/foot/dev/6999.scd" && ItemEffectPlan.SoundPath(1) == "sound/foot/dev/6994.scd" &&
                ItemEffectPlan.SoundPath(5) == "sound/foot/dev/6998.scd",
            "item effect: a Body sound id plays the movement sound measured for it");
    }

    private static void CheckModWrites(string testRoot)
    {
        var body = new ItemEffectTarget(2, ItemEffectSlot.Body);
        // The collection shows variant 1 with material 9 (another mod's edit); the mod itself gives it material 4.
        var rows = new ItemEffectRows(body, [new ItemEffectRow(0, new ImcEntry(1, 0, 0x3FF, 2, 0, 0)), new ItemEffectRow(1, new ImcEntry(9, 0, 0x3FF, 2, 0, 0))],
            new HashSet<byte>());
        var gameImc = Imc(Row((1, 0, 2), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0)), Row((1, 0, 0), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0)));
        var effect = body.EffectPath(1);
        var change = new ItemEffectChange([7, 7], false, new Dictionary<string, byte[]> { ["vfx/instant_edit/aura_1.atex"] = [9] }, 3);
        var save = new ItemEffectSave(rows, change, gameImc);
        var write = ItemEffectPlan.Write(rows, change);
        Require(save.Paths.Count == 2 && save.Paths.Contains(effect) &&
                new ItemEffectSave(rows, new ItemEffectChange(null, false, new Dictionary<string, byte[]>(), 3), gameImc).Paths is [var imcPath] && imcPath == body.ImcPath,
            "item effect: a save is checked on the paths it writes, or the IMC file's for edits alone");

        // Into an option of a mod: new files there, the IMC edits replacing the option's edits of the same rows, other edits kept.
        var root = Path.Combine(testRoot, "ItemEffectMod");
        Directory.CreateDirectory(root);
        var meta = PenumbraModMeta.Parse("""
            {"FileVersion":4,"Name":"Ring Mod","DefaultData":{"Files":{},"FileSwaps":{},"Manipulations":[]},"Groups":[]}
            """);
        var old = Newtonsoft.Json.Linq.JObject.Parse(ImcManipulation.Gear(2, 1, false, 4, 4, 0, 0x3FF, 0, 9, 0).Json());
        var other = Newtonsoft.Json.Linq.JObject.Parse(ImcManipulation.Gear(2, 1, false, 7, 1, 0, 0x3FF, 0, 9, 0).Json());
        meta.UpsertManipulation(OptionRef.Default, old);
        meta.UpsertManipulation(OptionRef.Default, other);
        var written = ItemEffectModWrite.Apply(root, meta, OptionRef.Default, save, new HashSet<string>());
        var manipulations = meta.Manipulations(OptionRef.Default).ToList();
        Require(written.Count == 2 && written.All(file => File.Exists(file.DiskPath)) && meta.TryGetFile(OptionRef.Default, effect, out var rel) &&
                File.ReadAllBytes(PathNormalizer.ToDiskPath(root, rel)) is [7, 7] &&
                manipulations.Count == 3 && manipulations.Count(m => (string?)m["Manipulation"]?["EquipSlot"] == "Body") == 2 &&
                manipulations.Any(m => (string?)m["Manipulation"]?["EquipSlot"] == "Legs" && (int?)m["Manipulation"]?["Entry"]?["VfxId"] == 9) &&
                manipulations.All(m => (string?)m["Manipulation"]?["EquipSlot"] != "Body" || (int?)m["Manipulation"]?["Entry"]?["VfxId"] == 1),
            "item effect: a save into an option writes its files there and replaces the option's edits of the same rows, keeping the rest");
        Require(manipulations.Any(m => (string?)m["Manipulation"]?["EquipSlot"] == "Body" && (int?)m["Manipulation"]?["Variant"] == 1 &&
                                       (int?)m["Manipulation"]?["Entry"]?["MaterialId"] == 4),
            "item effect: a save into a mod keeps the mod's own material, not the one another mod shows");
        var overrides = ItemEffectModWrite.Overrides(meta, OptionRef.Default);
        Require(ItemEffectRows.From(body, Imc(Row((1, 0, 2), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0)), Row((1, 0, 0), (1, 0, 2), (1, 0, 0), (1, 0, 0), (1, 0, 0))),
                    overrides) is { Ids: [1], Sound: 3, OtherIds.Count: 1 } &&
                ItemEffectModWrite.MappedFile(root, meta, OptionRef.Default, effect) is { } mapped && File.Exists(mapped),
            "item effect: a mod's edits and effect file read back as the item's rows and effect");

        // The item's set-up shows that effect as a node: the file the rows name, the mod's own or only the game's.
        const string topModel = "chara/equipment/e0002/model/c0101e0002_top.mdl";
        Require(SetupEffects.OfMod(meta, OptionRef.Default, topModel, _ => gameImc) is { FromGame: false } shown && shown.GamePath == effect,
            "item effect: a set-up shows the effect file the mod's rows name as the mod's own");
        var plain = PenumbraModMeta.Parse("""
            {"FileVersion":4,"Name":"Ring Mod","DefaultData":{"Files":{},"FileSwaps":{},"Manipulations":[]},"Groups":[]}
            """);
        var glowing = Imc(Row((1, 0, 0), (1, 3, 0), (1, 0, 0), (1, 0, 0), (1, 0, 0)));
        Require(SetupEffects.OfMod(plain, OptionRef.Default, topModel, _ => glowing) is { FromGame: true } games && games.GamePath == body.EffectPath(3),
            "item effect: an effect only the game has is shown as the game's");
        Require(SetupEffects.OfMod(plain, OptionRef.Default, topModel, _ => gameImc) == null
                && SetupEffects.OfMod(meta, OptionRef.Default, topModel, _ => null) == null
                && SetupEffects.OfMod(meta, OptionRef.Default, "chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl", _ => gameImc) == null,
            "item effect: an item without an effect, without an IMC file, or a weapon shows none");

        Require(Throws<InvalidOperationException>(() => ItemEffectModWrite.Apply(root, meta, OptionRef.Parse("option:7d5c1e2a-3b4f-4c6d-8e9f-0a1b2c3d4e5f:1f2e3d4c-5b6a-4978-8695-a4b3c2d1e0f9"),
                save, new HashSet<string>())),
            "item effect: a save into an option the mod no longer has is refused");
        CheckCompeting(body, save);

        // As a mod of its own: the files in the default files at their game paths, and the edits.
        var own = Path.Combine(testRoot, "ItemEffectOwnMod");
        Directory.CreateDirectory(own);
        ItemEffectModWrite.CreateMod(own, "Aura Top", "Someone", "Effect for a top.", write);
        var created = PenumbraModMeta.Load(own);
        Require(created.TryGetFile(OptionRef.Default, effect, out var ownRel) && File.ReadAllBytes(PathNormalizer.ToDiskPath(own, ownRel)) is [7, 7] &&
                created.TryGetFile(OptionRef.Default, "vfx/instant_edit/aura_1.atex", out _) && created.Manipulations(OptionRef.Default).Count() == 2,
            "item effect: a new mod holds the files at their game paths and the IMC edits");
    }

    /// <summary>
    /// Places that edit the item's rows too are refused, whichever applies first: options of other groups at any priority (the save's
    /// whole rows would hide a lower one's edits) and IMC groups for the item; an option of the same single-choice group never is.
    /// </summary>
    private static void CheckCompeting(ItemEffectTarget body, ItemEffectSave save)
    {
        PenumbraModMeta Meta(string extraGroup = "") => PenumbraModMeta.Parse($$"""
            {"FileVersion":4,"Name":"Ring Mod","DefaultData":{"Files":{},"FileSwaps":{},"Manipulations":[]},"Groups":[
              {"Name":"Colour","Type":"Single","Priority":0,"Options":[
                {"Name":"Red","Files":{},"FileSwaps":{},"Manipulations":[]},{"Name":"Blue","Files":{},"FileSwaps":{},"Manipulations":[]}]},
              {"Name":"Extras","Type":"Multi","Priority":5,"Options":[{"Name":"Glow","Files":{},"FileSwaps":{},"Manipulations":[]}]}{{extraGroup}}]}
            """);
        var red = OptionRef.Parse("#0/#0");
        var blue = OptionRef.Parse("#0/#1");
        var glow = OptionRef.Parse("#1/#0");
        var edit = Newtonsoft.Json.Linq.JObject.Parse(ImcManipulation.Gear(2, 1, false, 4, 3, 0, 0x3FF, 0, 0, 0).Json());
        var legs = Newtonsoft.Json.Linq.JObject.Parse(ImcManipulation.Gear(2, 1, false, 7, 3, 0, 0x3FF, 0, 0, 0).Json());

        var plain = Meta();
        plain.UpsertManipulation(blue, edit);
        plain.UpsertManipulation(glow, legs);
        Require(ItemEffectModWrite.Problem(plain, red, body) == null && ItemEffectModWrite.Problem(plain, blue, body) == null,
            "item effect: a sibling of a single-choice group and another slot's edits don't block a save");
        Require(ItemEffectModWrite.Problem(plain, glow, body) is { } overLower && overLower.Contains("Blue"),
            "item effect: a lower-priority group's edits of the item's rows block a save its whole rows would hide them under");
        Require(ItemEffectModWrite.Problem(plain, OptionRef.Default, body) is { } overDefault && overDefault.Contains("Blue"),
            "item effect: an option editing the item's rows blocks a save into the default files");
        var rings = Meta();
        rings.UpsertManipulation(blue, Newtonsoft.Json.Linq.JObject.Parse(ImcManipulation.Gear(2, 1, true, 14, 3, 0, 0x3FF, 0, 0, 0).Json()));
        Require(ItemEffectModWrite.Problem(rings, OptionRef.Default, new ItemEffectTarget(2, ItemEffectSlot.LFinger)) is { } overRing && overRing.Contains("Blue") &&
                ItemEffectModWrite.Problem(rings, OptionRef.Default, new ItemEffectTarget(2, ItemEffectSlot.RFinger)) == null &&
                ItemEffectModWrite.Problem(rings, OptionRef.Default, body) == null,
            "item effect: an option's left ring edit blocks only a left ring save");
        Require(Throws<InvalidOperationException>(() => ItemEffectModWrite.Apply(Path.GetTempPath(), plain, OptionRef.Default, save, new HashSet<string>())),
            "item effect: a blocked save writes nothing");

        var imcGroup = Meta("""
            ,{"Name":"Parts","Type":"Imc","Priority":10,"Identifier":{"PrimaryId":2,"SecondaryId":0,"Variant":1,"ObjectType":"Equipment","EquipSlot":"Body","BodySlot":"Unknown"},
              "DefaultEntry":{"MaterialId":1,"DecalId":0,"VfxId":0,"MaterialAnimationId":0,"AttributeMask":1023,"SoundId":0},"Options":[]}
            """);
        Require(ItemEffectModWrite.Problem(imcGroup, glow, body) is { } overGlow && overGlow.Contains("Parts"),
            "item effect: an IMC group for the item at a higher priority blocks a save");
        var lowImcGroup = Meta("""
            ,{"Name":"Parts","Type":"Imc","Priority":0,"Identifier":{"PrimaryId":2,"SecondaryId":0,"Variant":1,"ObjectType":"Equipment","EquipSlot":"Body","BodySlot":"Unknown"},
              "DefaultEntry":{"MaterialId":1,"DecalId":0,"VfxId":0,"MaterialAnimationId":0,"AttributeMask":1023,"SoundId":0},"Options":[]}
            """);
        Require(ItemEffectModWrite.Problem(lowImcGroup, glow, body) is { } underGlow && underGlow.Contains("Parts"),
            "item effect: an IMC group for the item at a lower priority blocks a save too");

        var ownFile = Meta();
        ownFile.SetFile(OptionRef.Default, body.ImcPath, "e0002.imc");
        Require(ItemEffectModWrite.Problem(ownFile, red, body) != null, "item effect: a mod with its own IMC file for the item is refused");
    }
}
