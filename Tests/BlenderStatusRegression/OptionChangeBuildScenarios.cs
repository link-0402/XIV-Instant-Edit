using System.Text.Json.Nodes;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Options changing parts of the tree, built for real: a model copy, a texture change and a pasted material each land in
/// their option's part of meta.json beside the default files' own, and an option's own skeleton entry is written there,
/// unless a hair rig built for the option's model sets one. The builder logs through Dalamud's log (see <see cref="ModWriterScenarios.EnsureLog"/>).
/// </summary>
internal static class OptionChangeBuildScenarios
{
    private static readonly RaceGender MidF = new(PlayerRace.Midlander, PlayerGender.Female);

    private static readonly Func<RaceGender, ushort, ushort?> NoGameSkeleton = (_, _) => null;
    private static readonly Func<RaceGender, ushort, bool> AnySkeleton = (_, _) => true;

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-option-changes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await HairCopyGetsItsOwnSkeletonEntry(root);
            await MetaOnlyOptionIsBuilt(root);
            await RigSkeletonAndOwnRowInOneOption(root);
            await TextureChangedInAnOption(root);
            await ModelChangedInAnOption(root);
            await MaterialPastedIntoAnOptionIsBuiltThere(root);
            await SessionChangesAreBuilt(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private static PortSession Session() => new(null!, new DraftStore(new StudioSettings(), () => { }));

    /// <summary>A group "Model" with options 1 and 2, and the place of 2.</summary>
    private static (PackGroup Group, string Two) Options(PortSession session)
    {
        var group = session.AddGroup("Model", multi: false);
        session.AddOption(group, "1");
        return (group, PackPlace.Of(group.Id, session.AddOption(group, "2")!.Id));
    }

    private static GearSubject Top() => new(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });

    private static string Mdl(string root, string name, string material)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, ModCheckFixtures.Mdl([material]));
        return path;
    }

    private static string Png(string root, string name, byte red)
    {
        var path = Path.Combine(root, name);
        using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8, new SixLabors.ImageSharp.PixelFormats.Rgba32(red, 40, 40, 255));
        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);
        return path;
    }

    /// <summary>A gear material from the diffuse preset: <paramref name="diffuse"/> as its diffuse, placeholders for the rest.</summary>
    private static MaterialSetup GearMaterial(GearSubject subject, string diffuse)
    {
        var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), subject.DefaultMaterialName(1, MidF));
        foreach (var tex in material.Textures)
            if (tex.Type == TextureType.Diffuse) tex.SourcePath = diffuse; else tex.UseWhiteDummy = true;
        return material;
    }

    /// <summary>A hair's build request as the session makes it: models in their places, the item's skeleton entries, and each place's own.</summary>
    private static ItemBuildRequest HairRequest(PortSession session, PortItem item)
    {
        var models = item.Models.Select(m => { var model = m.Clone(); model.Option = session.PlaceOf(item, m); return model; }).ToList();
        var races = models.Select(m => m.RaceGender).Distinct().ToList();
        var hairId = ((FeatureSubject)item.Subject).Id;
        return new ItemBuildRequest
        {
            Option             = session.PlaceOf(item),
            Subject            = item.Subject,
            Models             = models,
            Materials          = new List<MaterialSetup>(),
            ModelMaterialSlots = new List<ModelMaterialSlot>(),
            NativeRaces        = races.ToHashSet(),
            EstOverrides       = races.Select(r => new ModEstOverride
            {
                RaceGender = r, SetId = hairId, SkeletonId = PortSession.EffectiveHairSkeleton(item, r, null, session.PlaceOf(item), NoGameSkeleton, AnySkeleton) ?? 0,
            }).ToList(),
            MetaInPlaces       = PortSession.MetaInPlaces(item, session.MetaPlacesOf(item), races,
                (race, place) => PortSession.EffectiveHairSkeleton(item, race, place, session.PlaceOf(item), NoGameSkeleton, AnySkeleton), vanillaEqp: null),
        };
    }

    private static async Task<(BuildReport Report, string Mod)> Build(string root, string name, PortSession session, ItemBuildRequest item,
        HairSkeletonBuild? skeletons = null)
    {
        var modRoot = Path.Combine(root, name);
        Directory.CreateDirectory(modRoot);
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Groups          = session.Groups.Select(g => g.Clone()).ToList(),
            Items           = [item],
            HairSkeletons   = skeletons,
        }).Task;
        Require(report.FatalError == null && report.Failed == 0,
            $"{name}: the build runs ({report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return (report, Path.Combine(modRoot, name));
    }

    private static JsonNode MetaOf(string mod) => JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;

    private static JsonNode? Defaults(JsonNode meta) => meta["DefaultData"];

    private static JsonNode? OptionOf(JsonNode meta, string option)
        => (meta["Groups"] as JsonArray)?.FirstOrDefault(g => (string?)g?["Name"] == "Model")?["Options"] is JsonArray options
            ? options.FirstOrDefault(o => (string?)o?["Name"] == option)
            : null;

    private static string? FileIn(JsonNode? container, string gamePath) => (string?)container?["Files"]?[gamePath];

    private static List<string> FilesIn(JsonNode? container) => (container?["Files"] as JsonObject)?.Select(f => f.Key).ToList() ?? [];

    private static List<int> HairEst(JsonNode? container)
        => (container?["Manipulations"] as JsonArray ?? new JsonArray())
            .Where(m => (string?)m?["Type"] == "Est" && (string?)m?["Manipulation"]?["Slot"] == "Hair")
            .Select(m => (int?)m?["Manipulation"]?["Entry"] ?? -1)
            .ToList();

    private static bool InOptionTwo(string? rel) => rel?.Replace('\\', '/').StartsWith("Model/2/", StringComparison.OrdinalIgnoreCase) == true;

    private static byte[] Bytes(string mod, string? rel) => rel == null ? [] : File.ReadAllBytes(Path.Combine(mod, rel.Replace('/', Path.DirectorySeparatorChar)));

    // ── Scenarios ────────────────────────────────────────────────────────────

    /// <summary>A hair copy in option 2 with the option's own skeleton entry: 2 writes its entry, the default files keep the item's.</summary>
    private static async Task HairCopyGetsItsOwnSkeletonEntry(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "hair.mdl", "/Hair.mtrl") });
        session.Items.Add(item);
        item.Meta.EstByRace[MidF.RaceCode] = 101;
        session.ChangeModelIn(item, 0, two, Mdl(root, "hair_long.mdl", "/Long.mtrl"));
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
            rows.EstByRace[MidF.RaceCode] = 202;

        var (_, mod) = await Build(root, "Hair Copy Skeleton", session, HairRequest(session, item));
        var meta = MetaOf(mod);
        var path = item.Subject.ModelGamePath(MidF);
        Require(FileIn(Defaults(meta), path) != null && FileIn(OptionOf(meta, "2"), path) != null,
            "option build: the default files and option 2 each write the hair model");
        Require(HairEst(Defaults(meta)) is [101] && HairEst(OptionOf(meta, "2")) is [202],
            $"option build: option 2 carries its own skeleton entry and the default files keep the item's ({string.Join(", ", HairEst(Defaults(meta)))} / {string.Join(", ", HairEst(OptionOf(meta, "2")))})");
    }

    /// <summary>An option holding only the hair's own skeleton entry is built, group and all, with that entry.</summary>
    private static async Task MetaOnlyOptionIsBuilt(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "hair_meta.mdl", "/Hair.mtrl") });
        session.Items.Add(item);
        item.Meta.EstByRace[MidF.RaceCode] = 101;
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
            rows.EstByRace[MidF.RaceCode] = 303;

        var (_, mod) = await Build(root, "Meta Only Option", session, HairRequest(session, item));
        var meta = MetaOf(mod);
        Require(OptionOf(meta, "2") is { } option && HairEst(option) is [303] && FilesIn(option).Count == 0 && HairEst(Defaults(meta)) is [101],
            $"option build: an option with only its own skeleton entry keeps its group and writes the entry ({HairEst(OptionOf(meta, "2")).Count})");
    }

    /// <summary>A hair rig built for option 2's model sets 2's skeleton entry: one entry for the race there, the rig's, over the option's own.</summary>
    private static async Task RigSkeletonAndOwnRowInOneOption(string root)
    {
        root = Path.Combine(root, "rig");
        var stashFolder = Path.Combine(root, "Stash", "Hair Mod");
        Directory.CreateDirectory(Path.Combine(stashFolder, "Blender"));
        var rigged = Path.Combine(stashFolder, "Blender", "Hair.mdl");
        File.WriteAllBytes(rigged, ModCheckFixtures.Mdl(["/Hair.mtrl"]));
        File.WriteAllText(Path.Combine(stashFolder, InstantEdit.Studio.Services.Stash.BlenderExports.FileName),
            """
            { "schema": "instant-edit.blender-exports", "version": 1, "models": [ { "file": "Blender/Hair.mdl", "sources": [], "hairSkeleton":
              { "race": "c0801", "bones": [
                { "name": "j_ex_hair_01_a", "parent": "j_kao", "model": [0, 1.6, 0, 0, 0, 0, 1, 1, 1, 1] },
                { "name": "j_ex_hair_01_b", "parent": "j_ex_hair_01_a", "model": [0, 1.5, 0, 0, 0, 0, 1, 1, 1, 1] } ],
                "chains": [ { "kind": "back", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"], "tip": [0, 1.44, 0] } ] } } ] }
            """);
        const int CustomSkeleton = 1234;
        var calls = new List<string>();
        var estStore = new InstantEdit.Services.EstEntryStore(Path.Combine(root, "config"));
        (int?, IReadOnlyList<string>) Skeletons(InstantEdit.Services.Skeletons.HairSkeletonRequest rig, string modFolder, string modDirectory, string model)
        {
            calls.Add(model);
            var warnings = InstantEdit.Services.PenumbraMods.EstEntryService.UpdateEstEntriesForRegression(modFolder, modDirectory, model,
                [new InstantEdit.Services.EstEntryRequest { Slot = "Hair", Entry = CustomSkeleton, Race = rig.Race }], estStore);
            return (CustomSkeleton, warnings);
        }

        var session = Session();
        var (_, two) = Options(session);
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MidF, 5));
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "plain.mdl", "/Hair.mtrl") });
        session.Items.Add(item);
        item.Meta.EstByRace[MidF.RaceCode] = 101;
        session.ChangeModelIn(item, 0, two, rigged);
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
            rows.EstByRace[MidF.RaceCode] = 202;

        var (_, mod) = await Build(root, "Rig In Option", session, HairRequest(session, item), Skeletons);
        var meta = MetaOf(mod);
        Require(calls.Count == 1 && calls[0].Replace('\\', '/').StartsWith("Model/2/", StringComparison.OrdinalIgnoreCase),
            $"option build: only option 2's model has a rig ({string.Join(", ", calls)})");
        Require(HairEst(OptionOf(meta, "2")) is [CustomSkeleton] && HairEst(Defaults(meta)) is [101],
            $"option build: option 2 has one skeleton entry for the race, the rig's, and the default files keep the item's ({string.Join(", ", HairEst(OptionOf(meta, "2")))} / {string.Join(", ", HairEst(Defaults(meta)))})");
    }

    /// <summary>
    /// A texture changed in option 2 is written there at the slot's game path from the change's file, through the slot's
    /// own way of writing it; the material is written once, in the default files. A change in a place the build doesn't
    /// have writes nothing.
    /// </summary>
    private static async Task TextureChangedInAnOption(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var subject = Top();
        var material = GearMaterial(subject, Png(root, "top_red.png", 200));
        var diffuse = material.Textures.First(t => t.Type == TextureType.Diffuse);
        var blue = Png(root, "top_blue.png", 20);
        diffuse.Changes.Add(new TextureChange { Place = two, SourcePath = blue });
        diffuse.Changes.Add(new TextureChange { Place = PackPlace.Of(Guid.Parse("0f7c2b9e-4a61-4d3b-8e25-c19a7f3d5b60"), Guid.Parse("a5e8d3c1-7b2f-4096-9d14-3e6c0b8f2a77")), SourcePath = blue });

        var request = new ItemBuildRequest
        {
            Subject            = subject,
            Models             = new List<RaceModelEntry> { new() { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "top.mdl", "/A.mtrl") } },
            Materials          = new List<MaterialSetup> { material },
            ModelMaterialSlots = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 } },
            NativeRaces        = new HashSet<RaceGender> { MidF },
        };
        var (_, mod) = await Build(root, "Texture Change", session, request);
        var meta = MetaOf(mod);
        var path = subject.TextureGamePath(MaterialNaming.ComposeTextureName(material.Name, diffuse.Postfix));
        string? own = FileIn(Defaults(meta), path), changed = FileIn(OptionOf(meta, "2"), path);
        Require(own != null && changed != null && own != changed && !Bytes(mod, own).SequenceEqual(Bytes(mod, changed)),
            $"option build: option 2 writes its own file at the diffuse's game path, and the default files keep theirs ({own}, {changed})");
        Require(InOptionTwo(changed) && !InOptionTwo(own), $"option build: the option's file is in the option's folder ({changed})");
        Require(FilesIn(OptionOf(meta, "2")).Count == 1 && FilesIn(Defaults(meta)).Any(f => f.EndsWith(".mtrl", StringComparison.Ordinal)),
            $"option build: the option writes only the texture; the material stays one, in the default files ({string.Join(", ", FilesIn(OptionOf(meta, "2")))})");
        Require(Directory.EnumerateFiles(mod, "*_base.tex", SearchOption.AllDirectories).Count() == 2,
            "option build: a change in a place the mod doesn't have writes nothing, and doesn't overwrite the default file");

        // The build window's Files view plans the same files, the option's from the change's image.
        var plan = BuildFilePlan.Plan([request], session.Groups.Select(g => g.Clone()).ToList(), MaterialPresetLibrary.FindPresetPath);
        var planned = plan.Where(f => f.Skip == null).Select(f => $"{f.Place}|{f.GamePath}").Order().ToList();
        var written = new[] { (Place: PackPlace.Default, Container: Defaults(meta)), (Place: two, Container: OptionOf(meta, "2")) }
            .SelectMany(p => FilesIn(p.Container).Select(gamePath => $"{p.Place}|{gamePath}")).Order().ToList();
        Require(planned.SequenceEqual(written, StringComparer.OrdinalIgnoreCase),
            $"option plan: the Files view plans what the build wrote ({string.Join(", ", planned)} / {string.Join(", ", written)})");
        var inTwo = plan.FirstOrDefault(f => f.Place == two && f.GamePath == path);
        var inDefault = plan.FirstOrDefault(f => f.Place == PackPlace.Default && f.GamePath == path);
        Require(inTwo?.Source == "top_blue.png" && inDefault?.Source == "top_red.png",
            $"option plan: option 2's texture is planned from the change's image, the default files' from the slot's ({inTwo?.Source}, {inDefault?.Source})");
    }

    /// <summary>The game data <c>PortSession.ItemRequest</c> reads, as a test has it: no game files, each race's materials its own.</summary>
    private static ItemRequestData NoGame(ulong vanillaEqp) => new(
        _ => vanillaEqp, (_, _) => null, _ => null, _ => null,
        (subject, models) => MaterialNaming.MaterialRaces(subject, models, race => race), (_, race) => race, (_, _, _) => null,
        _ => new HashSet<RaceGender>(), (_, _, _) => 0, NoGameSkeleton, AnySkeleton, (_, _) => null, _ => false, _ => null, _ => null, _ => []);

    /// <summary>
    /// The whole path a draft takes: option 2 gets its own model, normal and EQP entry through the session's own commands, the
    /// session makes the build request, and the build writes each in option 2 beside the default files' own.
    /// </summary>
    private static async Task SessionChangesAreBuilt(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var subject = Top();
        var item = new PortItem(subject);
        item.Models.Add(new RaceModelEntry { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "session_top.mdl", "/A.mtrl"), MaterialLinks = [0] });
        var material = GearMaterial(subject, Png(root, "session_red.png", 190));
        item.Materials.Add(material);
        session.Items.Add(item);
        item.Meta.SetEqp(0xAAAA);
        item.Meta.CoveredEqp[EquipSlot.Legs] = 0xCCCC;
        int diffuse = material.Textures.FindIndex(t => t.Type == TextureType.Diffuse);

        session.ChangeModelIn(item, 0, two, Mdl(root, "session_top_long.mdl", "/A.mtrl"));
        session.ChangeTextureIn(item, 0, diffuse, two, Png(root, "session_blue.png", 30));
        session.ChangeMetaIn(item, two);
        if (item.Meta.In(two) is { } rows)
        {
            Require(rows.CoveredEqp.GetValueOrDefault(EquipSlot.Legs) == 0xCCCC, "session build: option 2 starts from the item's flags for the legs it covers");
            rows.EqpEntry = 0xBBBB;
            rows.CoveredEqp[EquipSlot.Legs] = 0xDDDD;
        }

        var request = session.ItemRequest(item, NoGame(vanillaEqp: 0x1111));
        Require(request != null && request.MetaInPlaces is [{ Eqp.Entry: 0xBBBB } placed] && placed.Place == two,
            $"session build: the request carries option 2's own EQP entry ({request?.MetaInPlaces.Count})");
        var (_, mod) = await Build(root, "Session Changes", session, request!);
        var meta = MetaOf(mod);
        var model = subject.ModelGamePath(MidF);
        var texture = subject.TextureGamePath(MaterialNaming.ComposeTextureName(material.Name, material.Textures[diffuse].Postfix));
        Require(FileIn(Defaults(meta), model) is { } ownModel && FileIn(OptionOf(meta, "2"), model) is { } longModel && InOptionTwo(longModel) && !InOptionTwo(ownModel),
            $"session build: option 2 writes its own model, the default files theirs ({string.Join(", ", FilesIn(OptionOf(meta, "2")))})");
        Require(FileIn(Defaults(meta), texture) is { } ownTexture && FileIn(OptionOf(meta, "2"), texture) is { } blue && !Bytes(mod, ownTexture).SequenceEqual(Bytes(mod, blue)),
            $"session build: option 2 writes its own diffuse at the slot's game path ({texture})");
        string Eqp(JsonNode? place) => string.Join(" ", (place?["Manipulations"] as JsonArray ?? new JsonArray()).Where(m => (string?)m?["Type"] == "Eqp")
            .Select(m => $"{m?["Manipulation"]?["Slot"]}={(ulong?)m?["Manipulation"]?["Entry"]:X}"));
        Require(Eqp(Defaults(meta)) == "Body=AAAA Legs=CCCC" && Eqp(OptionOf(meta, "2")) == "Body=BBBB Legs=DDDD",
            $"session build: option 2 carries its own EQP entries, for the top and the legs it covers ({Eqp(Defaults(meta))}; {Eqp(OptionOf(meta, "2"))})");

        session.Items.Add(new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 77, Name = "Legs", ModelId = subject.Item.ModelId, Slot = EquipSlot.Legs })));
        var besideLegs = session.ItemRequest(item, NoGame(vanillaEqp: 0x1111));
        Require(besideLegs is { CoveredEqp.Count: 0, EqpOverride: not null } && besideLegs.MetaInPlaces.All(p => p.CoveredEqp.Count == 0),
            "session build: with a legs item of the set in the pack, that item sets the legs' flags");
    }

    /// <summary>A model changed in option 2 is written there from its own file, beside the default files' model.</summary>
    private static async Task ModelChangedInAnOption(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var subject = Top();
        var request = new ItemBuildRequest
        {
            Subject            = subject,
            Models             = new List<RaceModelEntry>
            {
                new() { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "top_own.mdl", "/A.mtrl") },
                new() { Race = MidF.Race, Gender = MidF.Gender, SourcePath = Mdl(root, "top_long.mdl", "/Long.mtrl"), Option = two },
            },
            Materials          = new List<MaterialSetup>(),
            ModelMaterialSlots = new List<ModelMaterialSlot>(),
            NativeRaces        = new HashSet<RaceGender> { MidF },
        };
        var (_, mod) = await Build(root, "Model Change", session, request);
        var meta = MetaOf(mod);
        var path = subject.ModelGamePath(MidF);
        string? own = FileIn(Defaults(meta), path), changed = FileIn(OptionOf(meta, "2"), path);
        Require(own != null && changed != null && !Bytes(mod, own).SequenceEqual(Bytes(mod, changed)) && InOptionTwo(changed) && !InOptionTwo(own),
            $"option build: option 2 writes its own model at the model's game path, in its folder, and the default files keep theirs ({own}, {changed})");
    }

    /// <summary>A material pasted into option 2 is written there at the same game path, reading the textures the default files write.</summary>
    private static async Task MaterialPastedIntoAnOptionIsBuiltThere(string root)
    {
        var session = Session();
        var (_, two) = Options(session);
        var subject = Top();
        var original = GearMaterial(subject, Png(root, "pasted_red.png", 180));
        var copy = MaterialCopy.IntoPlace(original, subject, two);
        var request = new ItemBuildRequest
        {
            Subject            = subject,
            Models             = new List<RaceModelEntry>(),
            Materials          = new List<MaterialSetup> { original, copy },
            ModelMaterialSlots = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 } },
            NativeRaces        = new HashSet<RaceGender> { MidF },
        };
        var (_, mod) = await Build(root, "Pasted Material", session, request);
        var meta = MetaOf(mod);
        var materials = FilesIn(Defaults(meta)).Where(f => f.EndsWith(".mtrl", StringComparison.Ordinal)).ToList();
        var inTwo = FilesIn(OptionOf(meta, "2"));
        Require(materials.Count == 1 && inTwo.SequenceEqual(materials) && InOptionTwo(FileIn(OptionOf(meta, "2"), materials[0])),
            $"option build: the pasted material's .mtrl is written in option 2's folder at the original's game path, and nothing else is ({string.Join(", ", inTwo)})");
        var textures = inTwo.Count == 1
            ? MtrlReader.Read(Bytes(mod, FileIn(OptionOf(meta, "2"), inTwo[0]))).TextureOffsets.Select(t => t.Path).ToList()
            : [];
        Require(textures.Count > 0 && textures.All(t => FileIn(Defaults(meta), t) != null),
            $"option build: it reads the textures the default files write ({string.Join(", ", textures)})");
    }
}
