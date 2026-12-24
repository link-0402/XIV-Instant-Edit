using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using InstantEdit.Services.BodyParts;
using InstantEdit.Services.Heels;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Ui.Main;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Add body parts, on made-up models: finding what gear leaves out of a body, the body size it was made for and how far a part moves,
/// writing the parts into the model, and the on/off options they get.
/// </summary>
internal static class BodyPartScenarios
{
    private const string Skin = "/mt_c0201b0001_bibo.mtrl", Piercings = "/mt_c0201b0001_piercings.mtrl", Cloth = "/mt_c0201e0123_top_a.mtrl";
    private const string GamePath = "chara/equipment/e0123/model/c0201e0123_top.mdl";

    public static void Run(string testRoot)
    {
        CheckMaterialsAndRaces();
        CheckParts();
        CheckMatching();
        CheckReshaped();
        CheckWritten();
        CheckRefusals();
        CheckView();
        var root = Path.Combine(testRoot, "body-parts");
        CheckSizeFiles(Path.Combine(root, "sizes"));
        CheckToggles(Path.Combine(root, "toggles"));
        CheckTogglesBesideOthers(Path.Combine(root, "beside"));
        CheckToggleRefusal(Path.Combine(root, "refusal"));
    }

    private static void CheckMaterialsAndRaces()
    {
        Require(SharedMaterials.IsPiercings(Piercings) && SharedMaterials.IsPubes("bibopube.mtrl") && SharedMaterials.IsSkin(Skin) && SharedMaterials.IsSkin("a.mtrl") &&
                !SharedMaterials.IsSkin("piercings.mtrl") && !SharedMaterials.IsSkin("yafinger.mtrl") && !SharedMaterials.IsPubes(Skin),
            "body parts: a body material's name says whether it is skin, pubes, piercings or nails");
        Require(BodyPartRaces.Allowed(201) && BodyPartRaces.Allowed(1801) && new[] { 0, 1101, 1201, 1104, 204, 104, 9204 }.All(race => !BodyPartRaces.Allowed(race)),
            "body parts: Lalafell, children and NPC bodies never get any");
        Require(BodyPartRaces.OfPath(GamePath) == 201 && BodyPartRaces.OfPath("chara/human/c0201/obj/hair/h0001/model/c0201h0001_hir.mdl") is null,
            "body parts: the race of a gear model comes from its path");
    }

    private static void CheckParts()
    {
        var size = Size("Small", 0);
        Require(size.Parts.Select(part => part.Label).SequenceEqual(["Piercings, belly", "Piercings, chest left", "Piercings, chest right"]) &&
                size.Parts.Select(part => part.Attribute).SequenceEqual(["atrx_piercing_belly", "atrx_piercing_chest_left", "atrx_piercing_chest_right"]),
            "body parts: each piercing is a part, named after where it sits: " + string.Join("; ", size.Parts.Select(part => part.Label)));
        Require(size.Parts.All(part => part.Skin.Count > 0 && part.Triangles.Length == 12), "body parts: each part knows its triangles and the skin under it");
        var pubes = BodyPartFinder.ReadSize(Build([Grid(0), Tetra("/mt_c0201b0001_bibopube.mtrl", (0, 1.0f)), Tetra("/mt_c0201b0001_betterpube.mtrl", (0, 1.0f), (0.01f, 1.0f))]),
            "", true, legs: true);
        Require(pubes.Parts.Select(part => part.Label).SequenceEqual(["Pubes (bibopube)", "Pubes (betterpube)"]) && pubes.Parts[1].Triangles.Length == 24,
            "body parts: pubes are one part per material, whatever submeshes they have");
        Require(BodyPartFinder.ReadSize(Build([Grid(0)]), "", true, legs: false).Parts.Count == 0, "body parts: a body without any has none");
    }

    private static void CheckMatching()
    {
        BodySize small = Size("Small", 0), large = Size("Large", 0.008f);
        var gear = Worn(Build([Grid(0.008f), ClothMesh()]));
        var found = BodyPartFinder.Find([gear], [small, large]);
        Require(found.Count == 3 && found.All(match => match is { Present: false, Moves: null, Gear: 0 } && match.Size == large && match.Gap < 0.0001f),
            "body parts: gear with one size's skin gets that size's parts, unmoved");
        Require(BodyPartFinder.Find([Worn(Build([Grid(0.008f, maxY: 1.1f), ClothMesh()]))], [small, large]) is [{ Part.Label: "Piercings, belly" }],
            "body parts: a part whose skin the gear cuts away isn't offered");
        Require(BodyPartFinder.Find([Worn(Build([ClothMesh()]))], [small, large]).Count == 0 &&
                BodyPartFinder.Find([Worn(Build([Grid(0.008f) with { Material = "/mt_c0201b0001_gen3.mtrl" }]))], [small, large]).Count == 0,
            "body parts: gear without skin, or with another body's, gets none");
        var two = BodyPartFinder.Find([Worn(Build([Grid(0, maxY: 1.1f)])), Worn(Build([Grid(0, minY: 1.1f)]))], [small]);
        Require(two.Select(match => match.Gear).SequenceEqual([0, 1, 1]), "body parts: each part goes to the model that shows its skin");
        var worn = Build([Grid(0) with { Hidden = true }, ClothMesh()], attributes: ["atr_tv_a"]);
        Require(BodyPartFinder.Find([new WornGear(SkinModel.Read(worn, 0u, 0u), SkinModel.Read(worn))], [small]).Count == 0,
            "body parts: skin that is switched off now doesn't count");
    }

    private static void CheckReshaped()
    {
        BodySize small = Size("Small", 0), large = Size("Large", 0.008f);
        var found = BodyPartFinder.Find([Worn(Build([Grid(0.011f)]))], [small, large]);
        var chest = found.Single(match => match.Part.Label == "Piercings, chest left");
        Require(chest.Size == large && MathF.Abs(chest.Gap - 0.003f) < 0.0002f && chest.Moves is { } moves && moves.Count == 4 &&
                moves.Values.All(move => Vector3.Distance(move, new Vector3(0, 0, 0.003f)) < 0.0002f) && moves.Values.Distinct().Count() == 1,
            "body parts: on a reshaped chest the nearest size's part follows the skin, each piece as one");
        Require(found.Single(match => match.Part.Label == "Piercings, belly").Moves is null, "body parts: a part on unchanged skin stays as it is on the same gear");
        Require(BodyPartFinder.Find([Worn(Build([Grid(0.06f)]))], [small, large]).All(match => match.Part.Label == "Piercings, belly"),
            "body parts: skin too far off is another body, not a reshaped one");
    }

    private static void CheckWritten()
    {
        var size = Size("Small", 0);
        foreach (var lods in new[] { 1, 3 })
        {
            var before = Build([Grid(0), ClothMesh()], attributes: ["atr_tv_a"], lods: lods, bones: ["j_sebo_a", "n_root", "j_mune_l"]);
            var gear = Worn(before);
            var found = BodyPartFinder.Find([gear], [size]);
            var after = BodyPartModel.Append(before, BodyPartFinder.Meshes(found, attributes: false), 10);
            var model = SkinModel.Read(after);
            var added = model.Meshes[^1];
            Require(model.Meshes.Count == 3 && added.Material == Piercings && added.VertexCount == 12 && added.Triangles.Length == 36 &&
                    added.Positions.SequenceEqual(size.Skin.Meshes[1].Positions) && Weights(added).SequenceEqual(Weights(size.Skin.Meshes[1])),
                $"body parts: the parts are copied into one new mesh with their weights by bone name ({lods} LODs)");
            Require(gear.All.Meshes.Zip(model.Meshes).All(pair => pair.First.Material == pair.Second.Material && pair.First.Positions.SequenceEqual(pair.Second.Positions) &&
                        pair.First.Triangles.SequenceEqual(pair.Second.Triangles) && Weights(pair.First).SequenceEqual(Weights(pair.Second))),
                $"body parts: the gear's own meshes stay as they were ({lods} LODs)");
            Require(Enumerable.Range(0, lods).All(lod => LodPositions(before, lod).SequenceEqual(LodPositions(after, lod).Take(LodPositions(before, lod).Count))) &&
                    Enumerable.Range(1, lods - 1).All(lod => LodPositions(before, lod).Count == LodPositions(after, lod).Count),
                $"body parts: every other level of detail still finds its own meshes ({lods} LODs)");
            Require(BodyPartFinder.Find([Worn(after)], [size]).All(match => match.Present), $"body parts: added parts are found there ({lods} LODs)");
            Require(HeelsMeasure.Measure(HeelsModelTag.Apply(after, "heels_offset=0.02"), null, null, 0).ModelOffset?.Value == 0.02f,
                $"body parts: the heels fix still reads and writes the model ({lods} LODs)");
        }

        // One part of the three, moved, behind an attribute.
        var target = Build([Grid(0.003f), ClothMesh()], attributes: ["atr_tv_a"]);
        var left = BodyPartFinder.Find([Worn(target)], [size]).Single(match => match.Part.Label == "Piercings, chest left");
        var one = BodyPartModel.Append(target, BodyPartFinder.Meshes([left], attributes: true), 10);
        var shown = SkinModel.Read(one, 0b11u, 0u).Meshes[^1];
        Require(shown.VertexCount == 4 && MathF.Abs(shown.Positions[0].Z - 0.005f) < 0.0002f && new BodyPartModel(one).Attributes.SequenceEqual(["atr_tv_a", "atrx_piercing_chest_left"]),
            "body parts: only the picked part's vertices are written, where the gear's skin is, with its attribute");
        Require(shown.Triangles.Length == 12 && SkinModel.Read(one, 0b01u, 0u).Meshes[^1].Triangles.Length == 0, "body parts: the attribute switches the part");
        var rest = BodyPartFinder.Find([Worn(one)], [size]);
        Require(rest.Where(match => match.Present).Select(match => match.Part.Label).SequenceEqual(["Piercings, chest left"]), "body parts: the parts not added are still missing");
        var both = BodyPartModel.Append(one, BodyPartFinder.Meshes(rest.Where(match => !match.Present), attributes: true), 10);
        Require(new BodyPartModel(both).Materials.Count == 3 && new BodyPartModel(both).Attributes.Count == 4, "body parts: a second save uses the material already there");
    }

    private static void CheckRefusals()
    {
        var size = Size("Small", 0);
        var target = Build([Grid(0), ClothMesh()]);
        var parts = BodyPartFinder.Meshes(BodyPartFinder.Find([Worn(target)], [size]), attributes: true);
        Require(Refuses(() => BodyPartModel.Append(target, parts, 2)), "body parts: a model that would get more materials than the game loads is refused");
        var full = Build([Grid(0), ClothMesh()], attributes: [.. Enumerable.Range(0, 30).Select(i => $"atrx_{i}")]);
        Require(Refuses(() => BodyPartModel.Append(full, parts, 10)), "body parts: a model that would get more than 32 attributes is refused");
        var old = (byte[])target.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(old, 0x01000005);
        Require(Refuses(() => BodyPartModel.Append(old, parts, 10)), "body parts: a model from before Dawntrail is refused");
        Require(Refuses(() => BodyPartModel.Append(target[..^40], parts, 10)), "body parts: a cut-off model is refused");
    }

    private static void CheckView()
    {
        var size = Size("Small", 0);
        var bytes = Build([Grid(0), ClothMesh()]);
        WornBodyGear Gear(HeelsSlot slot, string? blocked) => new(slot, slot.ToString(), GamePath, "Ring Mod", null, bytes, blocked);
        WornBodyGear top = Gear(HeelsSlot.Top, null), legs = Gear(HeelsSlot.Legs, "This is a game file.");
        var found = BodyPartFinder.Find([Worn(bytes)], [size]);
        var check = new BodyPartsCheck(0, [top, legs],
            [new(top, found[0] with { Present = true }, null), new(top, found[1], null), new(top, found[2], "No material."), new(legs, found[1], null)], "Ring Body", true);
        Require(BodyPartsView.Missing(check, top).Count == 2 && BodyPartsView.Missing(check, legs).Count == 0 && BodyPartsView.Pickable(check).Single().Match == found[1],
            "body parts: the card offers what is missing on gear that can be written, with a material that loads");
    }

    private static void CheckSizeFiles(string mod)
    {
        const string body = "chara/equipment/e0000/model/c0201e0000_top.mdl";
        foreach (var file in new[] { "small.mdl", "large.mdl" })
            WriteFile(mod, "Files/" + file);
        WriteMod(mod, Sizes(body, ("Small", "Files\\small.mdl"), ("Large", "Files/large.mdl"), ("Again", "Files/large.mdl"), ("Gone", "Files/gone.mdl"), ("Out", "../out.mdl")));
        var files = BodyPartsService.BodySizeFiles(mod, body, Path.Combine(mod, "Files", "large.mdl"));
        Require(files.Select(file => (Path.GetFileName(file.File), file.Name)).SequenceEqual([("large.mdl", "Large"), ("small.mdl", "Small")]),
            "body parts: a body mod's sizes are the files its options have, the one in use first: " + string.Join("; ", files.Select(file => file.Name)));
    }

    private static readonly Dictionary<string, string> Two = new() { ["atrx_piercing_belly"] = "Piercings, belly", ["atrx_piercing_chest"] = "Piercings, chest" };

    private static void CheckToggles(string mod)
    {
        WriteMod(mod, Sizes(GamePath, ("On", "Files/top.mdl")));
        var before = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        var error = AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/top.mdl", Two, out var added);
        var group = Meta(mod)["Groups"]!.AsArray()[^1]!;
        Require(error is null && added is { Share: "c0201e0123_top.mdl", Tags.Count: 2 } && added.Group == (string?)group["Name"] &&
                Names(group).SequenceEqual(["Piercings, belly", "Piercings, chest"]) && added.Options.SequenceEqual(Names(group)) && group["DefaultSettings"]!.GetValue<int>() == 0b11,
            $"body parts: each part gets an option with its name, on by default ({error})");
        Require(Defaults(mod).SequenceEqual(["atrx_piercing_belly=False", "atrx_piercing_chest=False"]), "body parts: a part is off while its option is");
        Require(AttributeGroupService.ValidateAttributeGroups(mod, GamePath, ["atrx_scarf", .. Two.Keys], null) is null, "body parts: the model can still be exported with its options");
        Require(AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/top.mdl", Two, out var again) is null && again is { Tags.Count: 0, Options.Count: 0, Kept.Count: 2 } &&
                AttributeGroupService.RemoveAtrToggles(mod, again) is null && Names(Meta(mod)["Groups"]!.AsArray()[^1]!).Count == 2,
            "body parts: options that were there before aren't taken back with a later save");
        Require(AttributeGroupService.RemoveAtrToggles(mod, added!) is null && Meta(mod)["Groups"]!.AsArray().Count == before["Groups"]!.AsArray().Count && Defaults(mod).Count == 0,
            "body parts: undoing takes the options and their group out again");
    }

    private static void CheckTogglesBesideOthers(string mod)
    {
        // The item already has options from exports: this model's, another race's, and an IMC group.
        WriteMod(mod, Sizes(GamePath, ("Small", "Files/small.mdl"), ("Large", "Files/large.mdl")));
        const string other = "chara/equipment/e0123/model/c0401e0123_top.mdl";
        var imc = new JsonObject { ["MaterialId"] = 1, ["DecalId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0, ["AttributeMask"] = 1023, ["SoundId"] = 0 };
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mod, other, ["atrx_piercing_belly", "atrx_scarf", "atr_tv_a"], new Dictionary<string, int> { ["atr_tv_a"] = 1 },
            [], [(JsonObject)imc.DeepClone(), (JsonObject)imc.DeepClone()]) is null, "body parts: the other race's options are written");
        var groups = Meta(mod)["Groups"]!.AsArray().Count;
        var error = AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/large.mdl", Two, out var added);
        var group = AtrGroup(mod);
        Require(error is null && Meta(mod)["Groups"]!.AsArray().Count == groups && added!.Share == "c0201e0123_top.mdl@files/large.mdl" &&
                Names(group).SequenceEqual(["atrx_piercing_belly", "atrx_scarf", "Piercings, chest"]) && added.Options.SequenceEqual(["Piercings, chest"]) &&
                added.Kept.SequenceEqual(["atrx_piercing_belly"]) && group["DefaultSettings"]!.GetValue<int>() == 0b100,
            $"body parts: the item's other options and its IMC group stay as they are, only a new option is on ({error}; {string.Join(", ", Names(group))})");
        Require(AttributeGroupService.RemoveAtrToggles(mod, added!) is null && Names(AtrGroup(mod)).SequenceEqual(["atrx_piercing_belly", "atrx_scarf"]) &&
                Meta(mod)["Groups"]!.AsArray().Count == groups,
            "body parts: undoing leaves the options another race's model has");
        // Another size was exported before the parts and is exported again after them.
        bool Export(params string[] tags) => AttributeGroupService.WriteAttributeGroupsForRegression(mod, GamePath, tags, new Dictionary<string, int>(), [], []) is null;
        Require(Export("atrx_scarf") && AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/large.mdl", Two, out var large) is null &&
                large!.Share == "c0201e0123_top.mdl@files/large.mdl" && Export("atrx_ribbon") && Names(AtrGroup(mod)).Contains("Piercings, chest") &&
                Names(AtrGroup(mod)).Contains("atrx_ribbon"),
            "body parts: exporting another size keeps this size's options: " + string.Join(", ", Names(AtrGroup(mod))));
    }

    private static void CheckToggleRefusal(string mod)
    {
        var own = Sizes(GamePath, ("On", "Files/top.mdl"));
        own["Options"]![0]!["Manipulations"] = new JsonArray(new JsonObject
        {
            ["Type"] = "Atr",
            ["Manipulation"] = new JsonObject { ["Entry"] = true, ["Attribute"] = "atrx_piercing_belly", ["Slot"] = "Body", ["Id"] = 123, ["GenderRaceCondition"] = 0 },
        });
        WriteMod(mod, own);
        var before = File.ReadAllText(Path.Combine(mod, "meta.json"));
        Require(AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/top.mdl", Two, out var added) is not null && added is null &&
                File.ReadAllText(Path.Combine(mod, "meta.json")) == before,
            "body parts: a mod that switches the same attribute itself is left alone");
        Require(AttributeGroupService.AddAtrToggles(mod, GamePath, "Files/top.mdl", new Dictionary<string, string> { ["atrx_piercing_chest"] = "Piercings, chest" }, out _) is not null &&
                File.ReadAllText(Path.Combine(mod, "meta.json")) == before,
            "body parts: options an export of the item would refuse aren't added");
    }

    // The mod folders.

    private static JsonObject Sizes(string gamePath, params (string Name, string File)[] options) => new()
    {
        ["Id"] = Guid.NewGuid(),
        ["Type"] = "Single",
        ["Name"] = "Size",
        ["Options"] = new JsonArray([.. options.Select(option => new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = option.Name, ["Files"] = new JsonObject { [gamePath] = option.File },
        })]),
    };

    private static void WriteMod(string folder, params JsonObject[] groups)
    {
        Directory.CreateDirectory(folder);
        var meta = ModMetadata.CreateV4ModMetadata("Ring Mod", "Author", "", "1.0", new JsonObject());
        meta["Groups"] = new JsonArray([.. groups]);
        File.WriteAllText(Path.Combine(folder, "meta.json"), meta.ToJsonString());
    }

    private static void WriteFile(string folder, string relative)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, relative);
    }

    private static JsonNode Meta(string mod) => JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;

    private static JsonNode AtrGroup(string mod) => Meta(mod)["Groups"]!.AsArray().Single(group => (string?)group!["Type"] == "Multi")!;

    private static List<string> Names(JsonNode group) => [.. group["Options"]!.AsArray().Select(option => (string)option!["Name"]!)];

    private static List<string> Defaults(string mod)
        => [.. (Meta(mod)["DefaultData"]?["Manipulations"]?.AsArray() ?? []).Select(item => $"{item!["Manipulation"]!["Attribute"]}={item["Manipulation"]!["Entry"]!.GetValue<bool>()}")];

    private static bool Refuses(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or InvalidOperationException) { return true; }
        return false;
    }

    // The models: a sheet of skin standing in for the front of a body, small tetrahedra on it for the piercings, and a triangle of cloth.

    internal sealed record Vertex(Vector3 Position, Vector2 Uv, string Bone);

    internal sealed record Mesh(string Material, IReadOnlyList<Vertex> Vertices, IReadOnlyList<int[]> Submeshes)
    {
        /// <summary> Whether the mesh is behind the model's first attribute. </summary>
        public bool Hidden { get; init; }

        /// <summary> Each submesh's attributes, as bits; null for what <see cref="Hidden"/> says. </summary>
        public uint[]? Masks { get; init; }
    }

    private static BodySize Size(string name, float chest)
        => BodyPartFinder.ReadSize(Build([Grid(chest), Tetra(Piercings, chest, (0, 1.0f), (0.09f, 1.2f), (-0.09f, 1.2f))]), name, name == "Small", legs: false);

    private static WornGear Worn(byte[] bytes) => new(SkinModel.Read(bytes), SkinModel.Read(bytes));

    private static string BoneAt(float x, float y) => y < 1.1f ? "j_kosi" : x > 0 ? "j_mune_l" : "j_mune_r";

    /// <summary> Skin 24 cm wide and 28 cm high, with everything above 1.1 m <paramref name="chest"/> further out. </summary>
    private static Mesh Grid(float chest, float minY = 0, float maxY = 2)
    {
        const int columns = 49;
        var rows = Enumerable.Range(0, 57).Select(row => 0.96f + row * 0.005f).Where(y => y >= minY && y <= maxY).ToList();
        var vertices = rows.SelectMany(y => Enumerable.Range(0, columns).Select(column => -0.12f + column * 0.005f)
            .Select(x => new Vertex(new Vector3(x, y, y > 1.1f ? chest : 0), new Vector2(x + 0.5f, y - 0.5f), BoneAt(x, y)))).ToList();
        var indices = new List<int>();
        for (var row = 0; row + 1 < rows.Count; row++)
            for (var column = 0; column + 1 < columns; column++)
            {
                var at = row * columns + column;
                indices.AddRange([at, at + 1, at + columns, at + 1, at + columns + 1, at + columns]);
            }
        return new Mesh(Skin, vertices, [[.. indices]]);
    }

    private static Mesh Tetra(string material, params (float X, float Y)[] places) => Tetra(material, 0, places);

    /// <summary> A tetrahedron per place, 2 mm above the skin, each a submesh. </summary>
    private static Mesh Tetra(string material, float chest, params (float X, float Y)[] places)
    {
        var vertices = new List<Vertex>();
        var submeshes = new List<int[]>();
        foreach (var (x, y) in places)
        {
            var at = vertices.Count;
            var centre = new Vector3(x, y, 0.002f + (y > 1.1f ? chest : 0));
            foreach (var offset in new[] { Vector3.Zero, new Vector3(0.002f, 0, 0), new Vector3(0, 0.002f, 0), new Vector3(0, 0, 0.002f) })
                vertices.Add(new Vertex(centre + offset, new Vector2(offset.X, offset.Y), BoneAt(x, y)));
            submeshes.Add([at, at + 1, at + 2, at, at + 1, at + 3, at, at + 2, at + 3, at + 1, at + 2, at + 3]);
        }
        return new Mesh(material, vertices, submeshes);
    }

    private static Mesh ClothMesh() => new(Cloth,
        [new(new Vector3(0, 0.9f, 0.1f), Vector2.Zero, "j_kosi"), new(new Vector3(0.1f, 0.9f, 0.1f), Vector2.UnitX, "j_kosi"), new(new Vector3(0, 1, 0.1f), Vector2.UnitY, "j_mune_l")],
        [[0, 1, 2]]);

    private static List<(string Bone, float Weight)> Weights(SkinMesh mesh)
        => [.. Enumerable.Range(0, mesh.BlendWeights.Length).Where(i => mesh.BlendWeights[i] > 0).Select(i => (mesh.Bones[mesh.BlendIndices[i]], mesh.BlendWeights[i]))];

    /// <summary> The positions of one level of detail's meshes in order, read the way the game finds them: by its LOD entry and mesh table. </summary>
    private static List<Vector3> LodPositions(byte[] bytes, int lod)
    {
        ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
        int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        var block = 68 + I32(4);
        var lods = block + 8 + I32(block + 4) + 56;
        var positions = new List<Vector3>();
        for (var mesh = U16(lods + lod * 60); mesh < U16(lods + lod * 60) + U16(lods + lod * 60 + 2); mesh++)
        {
            var at = lods + 180 + mesh * 36;
            for (var v = 0; v < U16(at); v++)
            {
                var start = I32(16 + lod * 4) + I32(at + 20) + v * bytes[at + 32];
                positions.Add(new Vector3(BitConverter.ToSingle(bytes, start), BitConverter.ToSingle(bytes, start + 4), BitConverter.ToSingle(bytes, start + 8)));
            }
        }
        return positions;
    }

    /// <summary> A Dawntrail model of these meshes; further levels of detail hold its last mesh alone, shifted by a metre each. </summary>
    /// <param name="bones">The first bones of the model's bone list, so its bone numbers differ from another model's.</param>
    /// <param name="shapes">Shapes of LOD 0, each changing one mesh: at which of its indices another vertex is drawn.</param>
    internal static byte[] Build(IReadOnlyList<Mesh> meshes, IReadOnlyList<string>? attributes = null, int lods = 1, IReadOnlyList<string>? bones = null,
        IReadOnlyList<(string Name, int Mesh, (int Index, int Vertex)[] Values)>? shapes = null)
    {
        attributes ??= [];
        shapes ??= [];
        var levels = Enumerable.Range(0, lods).Select(lod => lod == 0 ? meshes
            : [meshes[^1] with { Vertices = [.. meshes[^1].Vertices.Select(v => v with { Position = v.Position + new Vector3(lod, 0, 0) })] }]).ToList();
        var all = levels.SelectMany(level => level).ToList();
        var materials = all.Select(mesh => mesh.Material).Distinct().ToList();
        var boneNames = (bones ?? []).Concat(all.SelectMany(mesh => mesh.Vertices.Select(vertex => vertex.Bone))).Distinct().ToList();

        var strings = new MemoryStream();
        List<uint> Names(IEnumerable<string> names)
        {
            var offsets = new List<uint>();
            foreach (var name in names)
            {
                offsets.Add((uint)strings.Length);
                strings.Write(Encoding.UTF8.GetBytes(name + "\0"));
            }
            return offsets;
        }
        List<uint> attributeNames = Names(attributes), boneOffsets = Names(boneNames), materialNames = Names(materials), shapeNames = Names(shapes.Select(shape => shape.Name));
        while (strings.Length % 4 != 0)
            strings.WriteByte(0);

        var buffers = new List<(byte[] Vertices, byte[] Indices)>();
        var places = new List<(uint Stream0, uint Stream1, uint Index)>();
        foreach (var level in levels)
        {
            MemoryStream vertices = new(), indices = new();
            foreach (var mesh in level)
            {
                byte[] first = new byte[mesh.Vertices.Count * 20], second = new byte[mesh.Vertices.Count * 20];
                for (var v = 0; v < mesh.Vertices.Count; v++)
                {
                    var vertex = mesh.Vertices[v];
                    Floats(first, v * 20, vertex.Position.X, vertex.Position.Y, vertex.Position.Z);
                    first[v * 20 + 12] = 255;
                    first[v * 20 + 16] = (byte)boneNames.IndexOf(vertex.Bone);
                    Floats(second, v * 20, 0, 0, 1, vertex.Uv.X, vertex.Uv.Y);
                }
                places.Add(((uint)vertices.Length, (uint)(vertices.Length + first.Length), (uint)(indices.Length / 2)));
                vertices.Write(first);
                vertices.Write(second);
                foreach (var index in mesh.Submeshes.SelectMany(submesh => submesh))
                    indices.Write(BitConverter.GetBytes((ushort)index));
            }
            while (indices.Length % 16 != 0)
                indices.WriteByte(0);
            buffers.Add((vertices.ToArray(), indices.ToArray()));
        }

        var declarations = new byte[all.Count * 136];
        byte[][] elements = [[0, 0, 2, 0], [0, 12, 8, 1], [0, 16, 5, 2], [1, 0, 2, 3], [1, 12, 1, 4]];
        for (var mesh = 0; mesh < all.Count; mesh++)
        {
            for (var e = 0; e < elements.Length; e++)
                elements[e].CopyTo(declarations, mesh * 136 + e * 8);
            declarations[mesh * 136 + elements.Length * 8] = 0xFF;
        }

        var block = new MemoryStream();
        var w = new BinaryWriter(block);
        w.Write((ushort)(attributes.Count + boneNames.Count + materials.Count + shapes.Count)); w.Write((ushort)0); w.Write((int)strings.Length); w.Write(strings.ToArray());
        w.Write(1f);
        foreach (var count in new[] { all.Count, attributes.Count, all.Sum(mesh => mesh.Submeshes.Count), materials.Count, boneNames.Count, 1, shapes.Count, shapes.Count, shapes.Sum(shape => shape.Values.Length) })
            w.Write((ushort)count);
        w.Write((byte)lods); w.Write(new byte[5]); w.Write(0f); w.Write(0f); w.Write(new byte[8]);
        // The bone table's words, then no neck morphs and no face data.
        w.Write((ushort)(boneNames.Count + boneNames.Count % 2)); w.Write(new byte[10]);
        var lodAt = (int)block.Position;
        w.Write(new byte[180]);
        var submesh = 0;
        for (var i = 0; i < all.Count; i++)
        {
            w.Write((uint)all[i].Vertices.Count); w.Write((uint)all[i].Submeshes.Sum(part => part.Length));
            w.Write((ushort)materials.IndexOf(all[i].Material)); w.Write((ushort)submesh); w.Write((ushort)all[i].Submeshes.Count); w.Write((ushort)0);
            w.Write(places[i].Index); w.Write(places[i].Stream0); w.Write(places[i].Stream1); w.Write(0u);
            w.Write([20, 20, 0, 2]);
            submesh += all[i].Submeshes.Count;
        }
        foreach (var offset in attributeNames)
            w.Write(offset);
        for (var i = 0; i < all.Count; i++)
        {
            var start = places[i].Index;
            foreach (var (part, number) in all[i].Submeshes.Select((part, number) => (part, number)))
            {
                w.Write(start); w.Write((uint)part.Length); w.Write(all[i].Masks?[number] ?? (all[i].Hidden ? 1u : 0u)); w.Write((ushort)0); w.Write((ushort)boneNames.Count);
                start += (uint)part.Length;
            }
        }
        foreach (var offset in materialNames.Concat(boneOffsets))
            w.Write(offset);
        w.Write((ushort)1); w.Write((ushort)boneNames.Count);
        for (var bone = 0; bone < boneNames.Count + boneNames.Count % 2; bone++)
            w.Write((ushort)(bone < boneNames.Count ? bone : 0));
        for (var shape = 0; shape < shapes.Count; shape++)
        {
            w.Write(shapeNames[shape]);
            foreach (var value in new[] { shape, 0, 0, 1, 0, 0 })
                w.Write((ushort)value);
        }
        for (var shape = 0; shape < shapes.Count; shape++)
        {
            w.Write(places[shapes[shape].Mesh].Index); w.Write((uint)shapes[shape].Values.Length); w.Write((uint)shapes.Take(shape).Sum(other => other.Values.Length));
        }
        foreach (var (index, vertex) in shapes.SelectMany(shape => shape.Values))
        {
            w.Write((ushort)index); w.Write((ushort)vertex);
        }
        w.Write((uint)boneNames.Count * 2);
        for (var bone = 0; bone < boneNames.Count; bone++)
            w.Write((ushort)bone);
        var padding = (int)(8 - (68 + declarations.Length + block.Position + 1) % 8) % 8;
        w.Write((byte)padding); w.Write(new byte[padding]);
        w.Write(new byte[(4 + boneNames.Count) * 32]);

        var body = block.ToArray();
        var header = new byte[68];
        void Header(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(at), value);
        Header(0, 0x01000006); Header(4, declarations.Length); Header(8, body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)all.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)materials.Count);
        header[64] = (byte)lods;
        int data = 68 + declarations.Length + body.Length, meshAt = 0;
        for (var lod = 0; lod < lods; lod++)
        {
            var (vertices, indices) = buffers[lod];
            var entry = body.AsSpan(lodAt + lod * 60, 60);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)meshAt);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], (ushort)levels[lod].Count);
            foreach (var (at, value) in new[] { (32, data + vertices.Length), (44, vertices.Length), (48, indices.Length), (52, data), (56, data + vertices.Length) })
                BinaryPrimitives.WriteInt32LittleEndian(entry[at..], value);
            Header(16 + lod * 4, data); Header(28 + lod * 4, data + vertices.Length); Header(40 + lod * 4, vertices.Length); Header(52 + lod * 4, indices.Length);
            data += vertices.Length + indices.Length;
            meshAt += levels[lod].Count;
        }
        return [.. header, .. declarations, .. body, .. buffers.SelectMany(buffer => buffer.Vertices.Concat(buffer.Indices))];
    }

    private static void Floats(byte[] bytes, int at, params float[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at + i * 4), values[i]);
    }
}
