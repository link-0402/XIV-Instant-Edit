using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Project;
using InstantEdit.TestSupport;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// An item compiled to the recipes live saving writes: the paths, places and kinds a build of the
/// same item would write, with the paths the mod already has kept for what was read from it.
/// </summary>
internal static class LiveCompileScenarios
{
    private static readonly GearSubject Top = new(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });
    private static readonly RaceGender HyurM   = new(PlayerRace.Midlander, PlayerGender.Male);
    private static readonly RaceGender ElezenM = new(PlayerRace.Elezen, PlayerGender.Male);

    private const string TopModel  = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string TopNormal = "chara/equipment/e6000/texture/v01_c0101e6000_top_n.tex";
    private const string Material  = "mt_c0101e6000_top_a";

    private static readonly Guid GroupId = Guid.Parse("3b9e4d2a-7c61-4f08-9e35-1a2b3c4d0001");
    private static readonly Guid OptionA = Guid.Parse("3b9e4d2a-7c61-4f08-9e35-1a2b3c4d0002");
    private static readonly Guid OptionB = Guid.Parse("3b9e4d2a-7c61-4f08-9e35-1a2b3c4d0003");

    public static void Run()
    {
        Scenarios.Run(PlainModelRecipe);
        Scenarios.Run(DummyRecipe);
        Scenarios.Run(TextureAtSlotPath);
        Scenarios.Run(MaterialPointsAtTextures);
        Scenarios.Run(ReadPathsKept);          // Review Focus 5
        Scenarios.Run(ReadMaterialClones);
        Scenarios.Run(VariantFiles);
        Scenarios.Run(VariantFilesMovedTogether);
        Scenarios.Run(UnplacedHeld);
        Scenarios.Run(RepeatedVariantNames);
        Scenarios.Run(FingerprintStable);
        Scenarios.Run(FingerprintMoves);
        Scenarios.Run(FingerprintFollowsSharedDyeable);
        Scenarios.Run(EditSetsRecipe);
        Scenarios.Run(RevertClearsReplacement);   // Review Focus 2
        Scenarios.Run(MaterialEditLeavesTextures); // Review Focus 3
        Scenarios.Run(TexturesKeepTheirMaterialsReading);
        Scenarios.Run(RecolorTextureEdit);
        Scenarios.Run(NoModelCopiesKept);
        Scenarios.Run(RenamedMaterialAgrees);
        Scenarios.Run(RenamedRecolorKept);
        Scenarios.Run(RenamedMaterialKeepsFolder);
        Scenarios.Run(RaceOwnCopyRenamed);
        Scenarios.Run(RemovedPartRemoves);
        Scenarios.Run(UnplacedPartKept);
        Scenarios.Run(SharedKeyKept);              // Review Focus 4
        Scenarios.Run(HoldKeepsEditUntilReadCatchesUp);   // Review Focus 1
        Scenarios.Run(RevertFlickers);
        Scenarios.Run(HoldKeepsPending);
        Scenarios.Run(HoldRechecksProblems);
        Scenarios.Run(EqpCompiles);
        Scenarios.Run(EstCompiles);
        Scenarios.Run(EqdpCompiles);
        Scenarios.Run(UnchangedMetaWritesNothing);
        Scenarios.Run(PartToggleGroupCompiles);
        Scenarios.Run(PartSetupCompiles);
        Scenarios.Run(HeldPartWritesNothing);
        Scenarios.Run(WeaponRecipe);
        Scenarios.Run(EmoteRecipe);
        Scenarios.Run(DyeableRecipes);
        Scenarios.Run(DyeableEditRebuildsTheThree);
        Scenarios.Run(PastedCopyOfADyeable);
        Scenarios.Run(PastedReadMaterial);
        Scenarios.Run(TextureChangeRecipe);
        Scenarios.Run(UseUnderneathRemoves);
        Scenarios.Run(MadeFilesNeedNoSource);
        Scenarios.Run(ProvidedMaterialWritesOnlyTextures);
        Scenarios.Run(BodyModSkinPaths);
    }

    /// <summary> The mod editor's check leaves out what the update makes on its own, and still checks what it makes from a file. </summary>
    private static void MadeFilesNeedNoSource()
    {
        var compile = Compile(DyeableRequest());
        var placeholders = compile.Files.Values.Where(r => r.Generated?.Slot is { UseWhiteDummy: true }).ToList();
        Require(placeholders.Count > 0 && placeholders.All(ReplacementValidator.MadeWithoutFile),
            "mod check: a placeholder texture needs no file of the user's");
        Require(DyeableAt(compile, TextureType.Index) is { } index && ReplacementValidator.MadeWithoutFile(index),
            "mod check: a dyeable's index needs no file of the user's");
        Require(DyeableAt(compile, TextureType.Normal) is { } normal && !ReplacementValidator.MadeWithoutFile(normal),
            "mod check: a slot with an image is still checked as a file");
        Require(compile.Files.Values.SingleOrDefault(r => r.Generated?.Kind == GeneratedKind.Model) is { } model && !ReplacementValidator.MadeWithoutFile(model),
            "mod check: a model is still checked as a file");
        Require(ReplacementValidator.MadeWithoutFile(new ResourceReplacement { Removes = true })
                && ReplacementValidator.MadeWithoutFile(new ResourceReplacement { Generated = new GeneratedFile { Kind = GeneratedKind.DummyModel } }),
            "mod check: a removal and a dummy model need no file");
        Require(!ReplacementValidator.MadeWithoutFile(new ResourceReplacement
            {
                Generated = new GeneratedFile { Kind = GeneratedKind.Texture, Slot = new TextureSlot { Type = TextureType.Normal } },
            }),
            "mod check: a set-up slot with no image is still named as skipped");
    }

    // ── Make dyeable ─────────────────────────────────────────────────────────

    private const string DyeableDiffuse = @"C:\made\up\top_d.png";
    private const string DyeableModel   = @"C:\made\up\top.mdl";

    /// <summary> The top's Hyur model with a "Gear with Diffuse" material made dyeable from its diffuse: a normal image, the rest placeholders. </summary>
    private static ItemBuildRequest DyeableRequest(float grouping = InstantEdit.Services.Materials.DyeableParts.DefaultSlider)
    {
        var mat = MaterialSetup.FromPreset(MaterialPresets.All.Single(p => p.Name == "Gear with Diffuse"), Material);
        mat.Option = PackPlace.Default;
        foreach (var tex in mat.Textures)
        {
            tex.Option        = PackPlace.Default;
            tex.UseWhiteDummy = true;
        }
        var diffuse = mat.Textures.Single(t => t.Type == TextureType.Diffuse);
        diffuse.UseWhiteDummy   = false;
        diffuse.SourcePath      = DyeableDiffuse;
        diffuse.DyeableGrouping = grouping;
        DyeableSetup.Enable(mat, diffuse);
        var normal = mat.Textures.Single(t => t.Type == TextureType.Normal);
        normal.UseWhiteDummy = false;
        normal.SourcePath    = @"C:\made\up\top_n.png";
        return Request([Model(HyurM, DyeableModel)], [mat]);
    }

    /// <summary> The recipe a dyeable request compiles to at a slot's texture path. </summary>
    private static ResourceReplacement? DyeableAt(LiveCompile compile, TextureType type)
        => compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default,
            PathNormalizer.GamePath(Top.TextureGamePath(MaterialNaming.ComposeTextureName(Material, MaterialNaming.DefaultPostfix(type))))));

    private static void DyeableRecipes()
    {
        var compile = Compile(DyeableRequest());
        Require(DyeableAt(compile, TextureType.Diffuse) == null, $"live compile: a dyeable diffuse makes no texture ({string.Join(", ", compile.Files.Keys)})");
        var material = compile.Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(material?.Authored != null && material.Authored.Textures.Where(t => t.Type == TextureType.Diffuse).All(t => !t.IsShared),
            "live compile: the dyeable material points at no diffuse, so it stays in the Default texture mode");
        var index = DyeableAt(compile, TextureType.Index)?.Generated?.Dyeable;
        var mask  = DyeableAt(compile, TextureType.Mask)?.Generated?.Dyeable;
        var made  = material?.Dyeable;
        Require(made != null && index != null && mask != null && index.Key() == made.Key() && mask.Key() == made.Key(),
            "live compile: the index, the mask and the material are made from one dyeable source");
        Require(made is { DiffusePath: DyeableDiffuse, MaterialIndex: 0 } && made.Models.Count == 1 && made.Models[0].Path == DyeableModel
                && made.Models[0].Written.SequenceEqual(["/mt_c0101e6000_top_a.mtrl"]),
            "live compile: the source reads the diffuse and the model with the names the build writes");
        Require(DyeableAt(compile, TextureType.Normal)?.Generated is { Dyeable: null, OpacityFrom: DyeableDiffuse },
            "live compile: the normal takes its opacity from the dyeable diffuse");

        var back = Newtonsoft.Json.JsonConvert.DeserializeObject<ResourceReplacement>(Newtonsoft.Json.JsonConvert.SerializeObject(material));
        Require(made != null && back?.Dyeable?.Key() == made.Key(), "live compile: a material recipe saved and read back keeps its dyeable source");

        // The diffuse and the model are files of the user's own: every recipe made from them is let go of once written.
        const string modFolder = @"C:\Mods\Some Mod";
        var dyeRecipes = compile.Files.Values.Where(r => (r.Dyeable ?? r.Generated?.Dyeable) != null || r.Generated?.OpacityFrom.Length > 0).ToList();
        Require(dyeRecipes.Count == 4 && dyeRecipes.All(r => SourceLinks.LinksOutside(r, modFolder)),
            "live compile: the material, the index, the mask and the normal made from the dyeable diffuse are each let go of once written");

        var project = new StudioProject();
        project.Replacements.AddRange(compile.Files.Values.Select(r => r.Clone()));
        SourceLinks.ForSidecar(project, modFolder);
        var kept = project.Replacements.Select(r => r.Dyeable ?? r.Generated?.Dyeable).OfType<DyeableBuildSource>().ToList();
        Require(kept.Count == 3 && kept.All(s => s.DiffusePath == "top_d.png" && s.Models.All(m => m.Path == "top.mdl"))
                && project.Replacements.Any(r => r.Generated?.OpacityFrom == "top_d.png"),
            "live compile: until then, the sidecar keeps the dyeable diffuse's and the model's file names only");
    }

    private static readonly GearSubject Coat = new(new GameDataService.GameItem { RowId = 2, Name = "Coat", ModelId = 6001, Slot = EquipSlot.Body });

    /// <summary>
    /// The top and a coat whose material is the top's pasted with Keep texture paths, before or after the top's is made
    /// dyeable (with no Index slot of its own then), and the coat's request as the builder makes it.
    /// </summary>
    private static (PortItem Top, PortItem Coat, ItemBuildRequest Request) PastedCoat(bool dyeableFirst)
    {
        var mat = MaterialSetup.FromPreset(MaterialPresets.All.Single(p => p.Name == "Gear with Diffuse"), Material);
        mat.Option = PackPlace.Default;
        foreach (var tex in mat.Textures)
        {
            tex.Option        = PackPlace.Default;
            tex.UseWhiteDummy = true;
        }
        var diffuse = mat.Textures.Single(t => t.Type == TextureType.Diffuse);
        diffuse.UseWhiteDummy = false;
        diffuse.SourcePath    = DyeableDiffuse;
        var top = new PortItem(Top);
        top.Models.Add(Model(HyurM, DyeableModel));
        top.Materials.Add(mat);
        var coat = new PortItem(Coat);
        coat.Models.Add(Model(HyurM, @"C:\made\up\coat.mdl"));
        if (dyeableFirst)
            DyeableSetup.Enable(mat, diffuse);
        else
            mat.Textures.RemoveAll(t => t.Type == TextureType.Index);
        coat.Materials.Add(MaterialCopy.For(mat, Top, Coat, [], shareTextures: true));
        if (!dyeableFirst)
            DyeableSetup.Enable(mat, diffuse);

        // What PortSession.ItemRequest does for the coat.
        var materials = coat.Materials.Select(m => m.Clone()).ToList();
        var shared = new Dictionary<int, DyeableBuildSource>();
        DyeableSetup.TakePasted([top, coat], materials, shared, _ => race => race);
        return (top, coat, new ItemBuildRequest
        {
            Subject             = Coat,
            Models              = coat.Models.Select(m => m.Clone()).ToList(),
            Materials           = materials,
            ModelMaterialSlots  = [new ModelMaterialSlot { MaterialIndex = 0 }],
            NativeRaces         = new HashSet<RaceGender>(),
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            SharedDyeables      = shared,
        });
    }

    private static void PastedCopyOfADyeable()
    {
        string TopPath(TextureType type) => PathNormalizer.GamePath(Top.TextureGamePath(MaterialNaming.ComposeTextureName(Material, MaterialNaming.DefaultPostfix(type))));
        foreach (var dyeableFirst in new[] { true, false })
        {
            var when = dyeableFirst ? "pasted after Make dyeable" : "pasted before Make dyeable";
            var (top, _, request) = PastedCoat(dyeableFirst);
            var material = Compile(request).Files.Values.SingleOrDefault(r => r.Authored != null);
            var original = DyeableSetup.SourceFor(top, 0, race => race);
            Require(original != null && material?.Dyeable?.Key() == original.Key(),
                $"live compile: a copy {when} with Keep texture paths takes the original's dyeable source");
            Require(material?.Authored != null && material.Authored.Textures.Where(t => t.Type == TextureType.Diffuse).All(t => !t.IsShared),
                $"live compile: a copy {when} points at no diffuse, which the original never writes");
            Require(material?.Authored?.Textures.SingleOrDefault(t => t.Type == TextureType.Index)?.SharedGamePath == TopPath(TextureType.Index),
                $"live compile: a copy {when} points at the index the original makes");
        }

        var (plainTop, plainCoat, plain) = PastedCoat(dyeableFirst: true);
        var topMat = plainTop.Materials[0];
        var topDiffuse = topMat.Textures.Single(t => t.Type == TextureType.Diffuse);
        Require(!PortValidator.WritesTexture(topMat, topDiffuse) && PortValidator.WritesTexture(topMat, topMat.Textures.Single(t => t.Type == TextureType.Normal))
                && !PortValidator.WritesTexture(plainCoat.Materials[0], plainCoat.Materials[0].Textures.Single(t => t.Type == TextureType.Normal)),
            "validator: a dyeable diffuse and a shared slot are not written files, the original's normal is");

        // The coat's fingerprint follows the top's Make dyeable, and stays as it was while the top is not dyeable.
        string Print() => ItemFingerprint.Of(plainCoat, plainCoat.IdentitySlots(), _ => null, ItemFingerprint.PastedDyeables([plainTop, plainCoat]));
        var dyeable = Print();
        topDiffuse.DyeableGrouping = 0.5f;
        var regrouped = Print();
        Require(regrouped != dyeable, "live fingerprint: a new grouping on the original changes the pasted copy's item");
        DyeableSetup.Disable(topDiffuse);
        Require(Print() != regrouped && Print() == ItemFingerprint.Of(plainCoat, plainCoat.IdentitySlots(), _ => null),
            "live fingerprint: with the original not dyeable, the pasted copy's item prints as before");
        Require(plain.SharedDyeables.Count == 1, "live compile: only the pasted copy takes a source");
    }

    private static void DyeableEditRebuildsTheThree()
    {
        var baseline = Compile(DyeableRequest());
        var edited   = Compile(DyeableRequest(grouping: 0.5f));
        string? KeyAt(LiveCompile c, TextureType type) => DyeableAt(c, type)?.Generated?.Dyeable?.Key();
        string? MaterialKey(LiveCompile c) => c.Files.Values.SingleOrDefault(r => r.Authored != null)?.Dyeable?.Key();
        Require(KeyAt(baseline, TextureType.Index) != KeyAt(edited, TextureType.Index) && KeyAt(baseline, TextureType.Mask) != KeyAt(edited, TextureType.Mask)
                && MaterialKey(baseline) != MaterialKey(edited) && MaterialKey(edited) != null,
            "live compile: a new grouping changes the index's, the mask's and the material's source");
        Require(DyeableAt(baseline, TextureType.Normal) is { } before && DyeableAt(edited, TextureType.Normal) is { } after && LiveReconciler.Same(before, after),
            "live compile: a new grouping leaves the normal's recipe as it was");

        var plan = LiveReconciler.Plan(baseline, edited, NoneBefore, NoneApplied, NoneShared);
        var set = plan.Set.Select(r => r.Generated?.Slot?.Type.ToString() ?? (r.Authored != null ? "Material" : r.GamePath)).Order(StringComparer.Ordinal).ToList();
        Require(set.SequenceEqual(["Index", "Mask", "Material"]), $"live reconcile: a new grouping rewrites the index, the mask and the material only ({string.Join(", ", set)})");
    }

    // ── Weapons and animations ───────────────────────────────────────────────

    private static readonly WeaponSubject Sword = new(new WeaponModel(3, "Sword", 0, "Gladiator's Arm", 201, 1, 1, false));

    private static void WeaponRecipe()
    {
        var mat = Mat(Slot(TextureType.Normal, "n.png"));
        mat.Name = "mt_w0201b0001_a";
        var imc = new ModImcOverride
        {
            Object = ImcObject.MainHand, SetId = 201, SecondaryId = 1, Variant = 1, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        };
        var request = new ItemBuildRequest
        {
            Subject            = Sword,
            Models             = [Model(HyurM, "sword.mdl")],
            Materials          = [mat],
            ModelMaterialSlots = [new ModelMaterialSlot { MaterialIndex = 0 }],
            NativeRaces        = new HashSet<RaceGender>(),
            MaterialRaces      = [null],
            ImcOverrides       = [imc],
        };
        var compile = Compile(request);
        var texture = PathNormalizer.GamePath(Sword.TextureGamePath(MaterialNaming.ComposeTextureName(mat.Name, MaterialNaming.DefaultPostfix(TextureType.Normal))));
        var paths = compile.Files.Values.Select(r => r.GamePath).Order(StringComparer.Ordinal).ToList();
        Require(paths.SequenceEqual(new[]
                {
                    "chara/weapon/w0201/obj/body/b0001/material/v0001/mt_w0201b0001_a.mtrl",
                    "chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl",
                    texture,
                }.Order(StringComparer.Ordinal)),
            $"live compile: a weapon's model, material and texture go to the weapon's paths ({string.Join(", ", paths)})");
        Require(SameJsons(compile.Manipulations, ModMetaWriter.ManipulationJsons([], [imc], [], [])) && compile.Manipulations.All(m => m.Option.IsDefault),
            $"live compile: and its IMC entry, since it makes materials ({compile.Manipulations.Count})");

        var bare = new ItemBuildRequest
        {
            Subject = Sword, Models = request.Models, Materials = [], ModelMaterialSlots = [], NativeRaces = request.NativeRaces,
            MaterialRaces = [null], ImcOverrides = [imc],
        };
        Require(Compile(bare).Manipulations.Count == 0, "live compile: a weapon with no materials writes no IMC entry");
    }

    private static readonly AnimationSubject Dance = new(new AnimationTarget(AnimationSubject.EmoteTag | 900, "Fake Dance", 0, "/fakedance",
        [new AnimationTimelineRef(1, "emote/fake_dance", "Loop", true, null)]));

    private static void EmoteRecipe()
    {
        var setup = AnimationSetup.For(Dance.Target);
        setup.Timelines[0].PapSource = @"C:\made\up\dance.pap";
        setup.Timelines[0].TmbSource = @"C:\made\up\dance.tmb";
        setup.Races = ["0101"];
        ItemBuildRequest Request(string place) => new()
        {
            Option             = place,
            Subject            = Dance,
            Models             = [],
            Materials          = [],
            ModelMaterialSlots = [],
            NativeRaces        = new HashSet<RaceGender>(),
            AnimationFiles     = InstantEdit.Studio.Services.Animation.AnimationPathPlanner.Plan(setup, ["0101", "0201"], path => path),
        };

        var compile = Compile(Request(PackPlace.Default));
        const string pap = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance.pap";
        const string tmb = "chara/action/emote/fake_dance.tmb";
        Require(compile.Files.Keys.Order(StringComparer.Ordinal).SequenceEqual(new[] { WriteConflict.KeyFor(OptionRef.Default, pap), WriteConflict.KeyFor(OptionRef.Default, tmb) }.Order(StringComparer.Ordinal)),
            $"live compile: an emote's pap goes to the race's bt_common path and its tmb to chara/action ({string.Join(", ", compile.Files.Keys)})");
        Require(compile.Files.Values.All(r => r.Generated == null && r.Authored == null)
                && compile.Files.Values.Select(r => Path.GetFileName(r.SourcePath)).Order(StringComparer.Ordinal).SequenceEqual(["dance.pap", "dance.tmb"]),
            "live compile: each is a plain copy of its file");

        var unplaced = Compile(Request(PackPlace.Of(GroupId, OptionA)));
        Require(unplaced.Files.Count == 0 && unplaced.Unplaced.Count == 2, "live compile: an emote whose option the mod doesn't have yet makes nothing");

        var held = LiveCompiler.Compile(Request(PackPlace.Default), Inputs(null, [], held: new Dictionary<Target, string> { [new Target(TargetKind.Item, Dance.Key)] = "Fake Dance: wrong skeleton." }));
        Require(held.Files.Count == 0 && held.HeldWhole, "live compile: an emote with a problem is held back whole");
    }

    // ── Metadata ─────────────────────────────────────────────────────────────

    private static ModEqpOverride Eqp(ulong entry) => new() { Slot = EquipSlot.Body, SetId = 6000, Entry = entry };

    private static List<ModImcOverride> Variants() => [Variant(1), Variant(2)];

    private static ModImcOverride Variant(byte variant) => new()
    {
        Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
    };

    private static bool SameJsons(IEnumerable<LiveManipulation> made, IReadOnlyList<string> expected)
    {
        var a = made.Select(m => m.Json).ToList();
        return a.Count == expected.Count && a.Zip(expected).All(p => Newtonsoft.Json.Linq.JToken.DeepEquals(p.First, Newtonsoft.Json.Linq.JObject.Parse(p.Second)));
    }

    private static ItemBuildRequest MetaRequest(ModEqpOverride? eqp = null, bool elezen = false, IReadOnlyCollection<string>? parts = null, bool materials = false,
        PartToggleSetup? setup = null)
    {
        var models = new List<RaceModelEntry> { Model(HyurM, @"C:\made\up\mod\top.mdl") };
        if (elezen)
            models.Add(Model(ElezenM, @"C:\made\up\mod\top_elezen.mdl"));
        var mats = materials ? new List<MaterialSetup> { Mat(Slot(TextureType.Normal, "n.png")) } : new List<MaterialSetup>();
        var eqdp = new Dictionary<string, ushort> { [HyurM.RaceCode] = 0x3FF };
        var (races, byModel) = MaterialRaces(models, eqdp);
        return new ItemBuildRequest
        {
            Subject             = Top,
            Models              = models,
            Materials           = mats,
            ModelMaterialSlots  = Enumerable.Range(0, mats.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces         = new HashSet<RaceGender> { HyurM },
            MaterialRaces       = races,
            MaterialRaceByModel = byModel,
            VanillaEqdp         = eqdp,
            EqpOverride         = eqp,
            ImcOverrides        = Variants(),
            PartAttributes      = parts ?? [],
            Parts               = setup,
        };
    }

    private static void EqpCompiles()
    {
        var compile = Compile(MetaRequest(Eqp(0x3F)));
        Require(compile.Manipulations.Count == 1 && compile.Manipulations[0].Option == OptionRef.Default
                && SameJsons(compile.Manipulations, ModMetaWriter.ManipulationJsons([], [], [Eqp(0x3F)], []))
                && compile.Manipulations[0].Label == "Top",
            $"live compile: an item's Eqp entry is one manipulation, as a build writes it ({compile.Manipulations.Count})");
    }

    private static void EstCompiles()
    {
        var hair = new FeatureSubject(SubjectKind.Hair, HyurM, 205);
        var est = new ModEstOverride { RaceGender = HyurM, SetId = 205, SkeletonId = 12 };
        var compile = LiveCompiler.Compile(new ItemBuildRequest
        {
            Subject            = hair,
            Models             = [],
            Materials          = [],
            ModelMaterialSlots = [],
            NativeRaces        = [],
            EstOverrides       = [est],
        }, Inputs(null, []));
        Require(SameJsons(compile.Manipulations, ModMetaWriter.ManipulationJsons([], [], [], [est])),
            $"live compile: a hair item's skeleton entry is one manipulation, as a build writes it ({compile.Manipulations.Count})");
    }

    private static void EqdpCompiles()
    {
        var compile = Compile(MetaRequest(elezen: true));
        var expected = new ModEqdpOverride { RaceGender = ElezenM, Slot = EquipSlot.Body, SetId = 6000, Entry = EqdpInfo.Model(EquipSlot.Body) };
        Require(SameJsons(compile.Manipulations, ModMetaWriter.ManipulationJsons([expected], [], [], [])),
            $"live compile: a model for a race the game has none for claims the model bit, as a build does ({string.Join(", ", compile.Manipulations.Select(m => m.Identity))})");

        var materials = Compile(MetaRequest(materials: true));
        Require(materials.Manipulations.Count(m => m.Identity.Contains("imc", StringComparison.OrdinalIgnoreCase)) == 2
                && Compile(MetaRequest()).Manipulations.Count == 0,
            "live compile: the item's variants point at v0001 only when it makes materials");
    }

    private static void UnchangedMetaWritesNothing()
    {
        var same = LiveReconciler.Plan(Compile(MetaRequest(Eqp(0x3F), elezen: true)), Compile(MetaRequest(Eqp(0x3F), elezen: true)), NoneBefore, NoneApplied, NoneShared);
        Require(same.Write.Count == 0 && same.Unwrite.Count == 0 && same.IsEmpty, "live reconcile: metadata as read writes nothing");

        var changed = LiveReconciler.Plan(Compile(MetaRequest(Eqp(0x3F))), Compile(MetaRequest(Eqp(0x0F))), NoneBefore, NoneApplied, NoneShared);
        Require(changed.Write.Count == 1 && changed.Write[0].Json["Manipulation"]?["Entry"]?.ToObject<ulong>() == 0x0F && changed.Unwrite.Count == 0,
            "live reconcile: a changed Eqp entry is written");

        var baseline = Compile(MetaRequest(Eqp(0x3F)));
        var key = ModMetaMerger.ManipulationKey(OptionRef.Default, baseline.Manipulations[0].Identity);
        var notHeld = LiveReconciler.Plan(baseline, Compile(MetaRequest()), NoneBefore, NoneApplied, NoneShared);
        var held = LiveReconciler.Plan(baseline, Compile(MetaRequest()), NoneBefore, NoneApplied, NoneShared,
            new LiveMetaState { Holds = new HashSet<string> { key } });
        Require(notHeld.IsEmpty && held.Write.SingleOrDefault() is { Removes: true },
            "live reconcile: a dropped entry is taken out only when the mod has it");

        var applied = new LiveMetaState { Applied = new Dictionary<string, (OptionRef, string)> { [key] = (OptionRef.Default, baseline.Manipulations[0].Identity) } };
        var reverted = LiveReconciler.Plan(baseline, Compile(MetaRequest(Eqp(0x3F))), NoneBefore, NoneApplied, NoneShared, applied);
        Require(reverted.Write.Count == 0 && reverted.Unwrite.SequenceEqual([(OptionRef.Default, baseline.Manipulations[0].Identity)]),
            "live reconcile: an entry set back to how it was read takes the edit out");
    }

    private static void PartToggleGroupCompiles()
    {
        var compile = Compile(MetaRequest(parts: ["atr_tv_a", "atr_tv_b"]));
        Require(compile.Groups.SingleOrDefault() is { Imc: not null } group && group.Name == "Top Parts" && group.Options.Count == 2,
            $"live compile: a model's part tags make the toggle group a build makes ({compile.Groups.Count})");
        Require(Compile(MetaRequest()).Groups.Count == 0, "live compile: no part tags, no group");

        var same = LiveReconciler.Plan(compile, Compile(MetaRequest(parts: ["atr_tv_a", "atr_tv_b"])), NoneBefore, NoneApplied, NoneShared);
        var more = LiveReconciler.Plan(compile, Compile(MetaRequest(parts: ["atr_tv_a", "atr_tv_b", "atr_tv_c"])), NoneBefore, NoneApplied, NoneShared);
        Require(same.IsEmpty && more.SetGroups.SingleOrDefault() is { Label: "Top" } set && set.Id == compile.Groups[0].Id.ToString(),
            "live reconcile: the group is written only when its parts change");

        var own = LiveCompiler.Compile(MetaRequest(parts: ["atr_tv_a"]), new LiveCompileInputs
        {
            OptionOf    = p => p == PackPlace.Default ? OptionRef.Default : null,
            PresetPath  = _ => null,
            PartToggles = new Dictionary<uint, string> { [Top.Key] = "made-in-penumbra" },
        });
        Require(own.Groups.Count == 0, "live compile: an item whose toggle group is the mod's own makes none");
    }

    private static void PartSetupCompiles()
    {
        string[] tags = ["atr_tv_a", "atr_tv_b"];
        var setup = new PartToggleSetup { Name = "Layers", Parts = { ["b"] = new PartSetup { Name = "Jacket", Off = true } } };
        var compile = Compile(MetaRequest(parts: tags, setup: setup));
        Require(compile.Groups.SingleOrDefault() is { Name: "Layers", DefaultSettings: 1 } group && group.Options.Select(o => o.Name).SequenceEqual(["A", "Jacket"]),
            $"live compile: the part set-up names the group and its options and says which start on ({compile.Groups.Count})");

        var baseline = Compile(MetaRequest(parts: tags));
        var renamed = LiveReconciler.Plan(baseline, Compile(MetaRequest(parts: tags, setup: new PartToggleSetup { Name = "Layers" })), NoneBefore, NoneApplied, NoneShared);
        Require(renamed.SetGroups.SingleOrDefault() is { } set && set.Id == baseline.Groups[0].Id.ToString() && set.Json.Contains("\"Layers\"", StringComparison.Ordinal)
                && renamed.Write.Count == 0 && renamed.Set.Count == 0,
            "live reconcile: a rename alone writes the group again, under its id");

        Require(Compile(MetaRequest(parts: tags, setup: new PartToggleSetup { LeftOut = true })).Groups.Count == 0,
            "live compile: a group left out is not compiled");
    }

    // ── Hold ─────────────────────────────────────────────────────────────────

    private static void HoldKeepsEditUntilReadCatchesUp()
    {
        var hold = new LiveHold();
        hold.Saved(1, "B");
        Require(hold.Keeps(1, "B", "A"), "live hold: a saved item stays while a read from before its write comes in");
        hold.Settled();
        Require(hold.Keeps(1, "C", "B"), "live hold: an item edited again since its save stays, even once the save is read back");
        hold.Saved(1, "C");
        hold.Settled();
        Require(!hold.Keeps(1, "C", "C"), "live hold: once the read says what the item says, the read is shown");
    }

    private static void RevertFlickers()
    {
        var hold = new LiveHold();
        hold.Saved(1, "A");
        Require(hold.Keeps(1, "A", "B"), "live hold: a revert stays while a read from before its write still has the edit");
        hold.Settled();
        Require(!hold.Keeps(1, "A", "A"), "live hold: the revert read back is shown");
        hold.Settled();
        Require(!hold.Keeps(1, "A", "B"), "live hold: once the write is read back, the mod wins");
    }

    private static void HoldKeepsPending()
    {
        var hold = new LiveHold();
        hold.Pending(1, true);
        hold.Settled();
        Require(hold.Keeps(1, "A", "B"), "live hold: an item with parts not saved stays, whatever the read says");
        hold.Pending(1, false);
        Require(!hold.Keeps(1, "A", "B"), "live hold: with nothing held back, the read is shown");
    }

    /// <summary>An item held back for a problem is compiled again once the problem changes, though it was not edited.</summary>
    private static void HoldRechecksProblems()
    {
        var hold = new LiveHold();
        hold.Saved(1, "A");
        hold.Pending(1, true, "Model/1/-1: model file not found.");
        Require(!hold.Moved(1, "A") && !hold.Recheck(1, "Model/1/-1: model file not found."),
            "live hold: a held item whose problems stay the same is not saved again");
        Require(hold.Recheck(1, string.Empty) && hold.Moved(1, "A") && hold.Keeps(1, "A", "B"),
            "live hold: once its problem clears, the next save compiles it again, and it is still kept");
        Require(!hold.Recheck(1, string.Empty), "live hold: the change is taken once");
        hold.Pending(2, false);
        hold.Accept(2, "A");
        Require(!hold.Recheck(2, "Item/-1/-1: wrong") && !hold.Moved(2, "A"), "live hold: an item with nothing held back is left alone");
    }

    // ── Fingerprints ─────────────────────────────────────────────────────────

    private static readonly Guid OtherItemMaterial = Guid.Parse("3b9e4d2a-7c61-4f08-9e35-1a2b3c4d0004");
    private static readonly Guid OtherItemMaterialReread = Guid.Parse("3b9e4d2a-7c61-4f08-9e35-1a2b3c4d0005");

    /// <summary>The top as one read of the mod gives it: fresh material ids, a mesh set to another item's material.</summary>
    private static (PortItem Item, Func<Guid, string?> MaterialRef) ReadTop(Guid otherMaterial)
    {
        var item = new PortItem(Top);
        var model = Model(HyurM, "top.mdl");
        model.SetSharedLink(-1, 1, 2, otherMaterial);
        item.Models.Add(model);
        var normal = Slot(TextureType.Normal, @"C:\made\up\mod\n.tex");
        normal.GamePath = TopNormal;
        normal.Compression = TextureCompression.Bc7;
        item.Materials.Add(Mat(normal));
        item.Meta.VanillaModelsOff.Add("0801");
        return (item, id => id == otherMaterial ? "2:0" : null);
    }

    private static void FingerprintStable()
    {
        var (first, firstRef) = ReadTop(OtherItemMaterial);
        var (second, secondRef) = ReadTop(OtherItemMaterialReread);
        Require(first.Materials[0].Id != second.Materials[0].Id
                && ItemFingerprint.Of(first, first.IdentitySlots(), firstRef) == ItemFingerprint.Of(second, second.IdentitySlots(), secondRef),
            "live fingerprint: two reads of the same mod are the same, whatever ids they were given");
    }

    private static void FingerprintMoves()
    {
        var (item, materialRef) = ReadTop(OtherItemMaterial);
        var was = ItemFingerprint.Of(item, item.IdentitySlots(), materialRef);
        item.Materials[0].Textures[0].Compression = TextureCompression.Bc5;
        Require(ItemFingerprint.Of(item, item.IdentitySlots(), materialRef) != was, "live fingerprint: a changed compression changes it");
    }

    /// <summary> A coat whose mesh is set to the top's material: its fingerprint follows the top material's Make dyeable. </summary>
    private static void FingerprintFollowsSharedDyeable()
    {
        var topRequest = DyeableRequest();
        var top = new PortItem(Top);
        top.Models.AddRange(topRequest.Models);
        top.Materials.AddRange(topRequest.Materials);
        var material = top.Materials[0];
        var coat = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 2, Name = "Coat", ModelId = 6001, Slot = EquipSlot.Body }));
        var model = Model(HyurM, "coat.mdl");
        model.SetSharedLink(-1, 0, top.Key, material.Id);
        coat.Models.Add(model);
        string Print() => ItemFingerprint.Of(coat, coat.IdentitySlots(), id => id == material.Id ? ItemFingerprint.MaterialRef(top, 0) : null);

        var dyeable = Print();
        material.Textures.Single(t => t.Type == TextureType.Diffuse).DyeableGrouping = 0.5f;
        var regrouped = Print();
        Require(regrouped != dyeable, "live fingerprint: a new grouping on the shared material changes the copy's item");
        DyeableSetup.Disable(material.Textures.Single(t => t.Type == TextureType.Diffuse));
        Require(Print() != regrouped, "live fingerprint: turning Make dyeable off on the shared material changes the copy's item");
        Require(ItemFingerprint.MaterialRef(top, 0) == $"{top.Key}:0", "live fingerprint: a shared material not made dyeable is named by its item and position only");
    }

    // ── Reconcile ────────────────────────────────────────────────────────────

    private static readonly IReadOnlyDictionary<string, ResourceReplacement?> NoneBefore = new Dictionary<string, ResourceReplacement?>();
    private static readonly IReadOnlyDictionary<string, (OptionRef Option, string GamePath)> NoneApplied = new Dictionary<string, (OptionRef Option, string GamePath)>();
    private static readonly IReadOnlySet<string> NoneShared = new HashSet<string>();

    /// <summary>A top as read from the mod: its model, a material of the mod's and its normal, both the mod's files.</summary>
    private static ItemBuildRequest ReadRequest(TextureCompression normal = TextureCompression.Bc7, ShaderType shader = ShaderType.Character,
        bool elezen = true, bool mask = true)
    {
        const string materialPath = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        var models = new List<RaceModelEntry> { Model(HyurM, @"C:\made\up\mod\top.mdl") };
        if (elezen)
            models.Add(Model(ElezenM, @"C:\made\up\mod\top_elezen.mdl"));
        var slots = new List<TextureSlot> { ReadSlot(TextureType.Normal, TopNormal, normal) };
        if (mask)
            slots.Add(ReadSlot(TextureType.Mask, "chara/equipment/e6000/texture/v01_c0101e6000_top_m.tex", TextureCompression.Bc7));
        var mat = Mat(slots.ToArray());
        mat.ShaderType = shader;
        mat.ModShader = ShaderType.Character;
        mat.FromMod = materialPath;
        mat.ModPaths["0101"] = materialPath;
        return Request(models, [mat]);
    }

    private static TextureSlot ReadSlot(TextureType type, string gamePath, TextureCompression compression)
    {
        var slot = Slot(type, $@"C:\made\up\mod\{Path.GetFileName(gamePath)}");
        slot.GamePath = gamePath;
        slot.Compression = compression;
        return slot;
    }

    private static void EditSetsRecipe()
    {
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(TextureCompression.Bc5)), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 1 && plan.Set[0].GamePath == TopNormal && plan.Clear.Count == 0
                && plan.Set[0].Generated?.Slot?.Compression == TextureCompression.Bc5,
            $"live reconcile: an edit to one texture sets that texture's recipe only ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
    }

    private static void RevertClearsReplacement()
    {
        var key = WriteConflict.KeyFor(OptionRef.Default, TopNormal);
        var applied = new Dictionary<string, (OptionRef Option, string GamePath)> { [key] = (OptionRef.Default, TopNormal) };
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest()), NoneBefore, applied, NoneShared);
        Require(plan.Set.Count == 0 && plan.Clear.SequenceEqual([(OptionRef.Default, TopNormal)]),
            "live reconcile: an edit set back to how the mod has it takes its replacement out");

        var mine = new ResourceReplacement { GamePath = TopNormal, SourcePath = @"C:\made\up\earlier.png" };
        var restored = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest()),
            new Dictionary<string, ResourceReplacement?> { [key] = mine }, applied, NoneShared);
        Require(restored.Clear.Count == 0 && restored.Set.SingleOrDefault()?.SourcePath == mine.SourcePath,
            "live reconcile: one the sidecar had before the window opened is put back");

        var gone = LiveReconciler.Plan(Compile(ReadRequest(mask: false)), Compile(ReadRequest(mask: false)), NoneBefore,
            new Dictionary<string, (OptionRef Option, string GamePath)> { ["default|chara/made/up.tex"] = (OptionRef.Default, "chara/made/up.tex") }, NoneShared);
        Require(gone.Clear.SequenceEqual([(OptionRef.Default, "chara/made/up.tex")]),
            "live reconcile: a part an earlier save added and the item no longer has is taken out");
    }

    /// <summary>A recolor as read from the mod: its normal over the game's material, which the mod doesn't have; the mask is the game's.</summary>
    private static ItemBuildRequest RecolorRequest(TextureCompression normal = TextureCompression.Bc7, ShaderType shader = ShaderType.Character)
    {
        const string materialPath = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        var mask = new TextureSlot
        {
            Type = TextureType.Mask, Postfix = MaterialNaming.DefaultPostfix(TextureType.Mask),
            SharedGamePath = "chara/equipment/e6000/texture/v01_c0101e6000_top_m.tex",
        };
        var mat = Mat(ReadSlot(TextureType.Normal, TopNormal, normal), mask);
        mat.ShaderType = shader;
        mat.ModShader = ShaderType.Character;
        mat.FromGame = materialPath;
        mat.ModPaths["0101"] = materialPath;
        return Request([], [mat]);
    }

    private static void RecolorTextureEdit()
    {
        const string materialPath = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        var baseline = Compile(RecolorRequest());
        Require(baseline.Files.Values.SingleOrDefault(r => r.Authored != null) is { CloneGameMaterial: true, CloneModMaterial: false, TemplatePath: "", GamePath: materialPath },
            "live compile: a recolor's material is made from the game's own while its shader stays");
        var plan = LiveReconciler.Plan(baseline, Compile(RecolorRequest(TextureCompression.Bc5)), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 1 && plan.Set[0].GamePath == TopNormal && plan.Clear.Count == 0,
            $"live reconcile: a texture edit on a recolor writes only the texture, not the game's material ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
        var changed = Compile(RecolorRequest(shader: ShaderType.Skin)).Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(changed is { CloneGameMaterial: false, CloneModMaterial: false },
            "live compile: a recolor's material whose shader changed is made like a new one");
    }

    /// <summary>An item with no models has no material race: each copy the mod has of a read material is written where it is.</summary>
    private static void NoModelCopiesKept()
    {
        const string male   = "chara/equipment/e6000/material/v0002/mt_c0101e6000_top_a.mtrl";
        const string female = "chara/equipment/e6000/material/v0002/mt_c0201e6000_top_a.mtrl";
        ItemBuildRequest Copies(ShaderType shader = ShaderType.Character, bool both = true)
        {
            var request = RecolorRequest(shader: shader);
            var mat = request.Materials[0];
            mat.FromGame = both ? male : female;
            mat.ModPaths.Clear();
            if (both)
                mat.ModPaths["0101"] = male;
            mat.ModPaths["0201"] = female;
            return request;
        }
        static List<string> Materials(LiveCompile compile)
            => compile.Files.Values.Where(r => r.Authored != null).Select(r => r.GamePath).Order(StringComparer.Ordinal).ToList();

        var baseline = Compile(Copies());
        Require(Copies().MaterialRaces.SequenceEqual([null]) && Materials(baseline).SequenceEqual([male, female])
                && baseline.Files.Values.Where(r => r.Authored != null).All(r => r is { CloneGameMaterial: true, TemplatePath: "" }),
            $"live compile: with no models, a read material is written at each path the mod has a copy at ({string.Join(", ", Materials(baseline))})");
        var shader = LiveReconciler.Plan(baseline, Compile(Copies(ShaderType.Skin)), NoneBefore, NoneApplied, NoneShared);
        Require(shader.Set.Select(r => r.GamePath).Order(StringComparer.Ordinal).SequenceEqual([male, female]),
            $"live reconcile: a material edit writes both copies ({string.Join(", ", shader.Set.Select(r => r.GamePath))})");
        Require(Materials(Compile(Copies(both: false))).SequenceEqual([female]),
            "live compile: a material read from its female copy alone stays at that copy's path");
    }

    /// <summary>A read material renamed in the inspector: the model and the material agree on the new name.</summary>
    private static void RenamedMaterialAgrees()
    {
        const string was     = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        const string renamed = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_z.mtrl";
        var edited = ReadRequest(elezen: false);
        edited.Materials[0].Name = "mt_c0101e6000_top_z";
        var compile = Compile(edited);
        var model = compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, TopModel));
        var material = compile.Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(model?.Generated?.WrittenNames.SequenceEqual(["/mt_c0101e6000_top_z.mtrl"]) == true
                && material is { GamePath: renamed, CloneModMaterial: true } && material.TemplatePath == was,
            $"live compile: a renamed material is written under its new name, made from the mod's copy ({material?.GamePath}, {material?.TemplatePath})");
        var plan = LiveReconciler.Plan(Compile(ReadRequest(elezen: false)), compile, NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Any(r => r.Removes && r.GamePath == was) && plan.Set.Any(r => r.Authored != null && r.GamePath == renamed),
            "live reconcile: the old name's entry is taken out");
    }

    /// <summary>
    /// A material renamed where no model the item writes names it (a recolor, or a model held back):
    /// the model the game loads keeps asking for the old name, so each copy stays where it is.
    /// </summary>
    private static void RenamedRecolorKept()
    {
        const string was     = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        const string renamed = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_z.mtrl";
        ItemBuildRequest Recolor(bool fromMod, bool rename)
        {
            var request = RecolorRequest();
            var mat = request.Materials[0];
            if (fromMod)
            {
                mat.FromGame = string.Empty;
                mat.FromMod = was;
            }
            if (rename)
                mat.Name = "mt_c0101e6000_top_z";
            return request;
        }
        void Kept(string label, LiveCompile baseline, LiveCompile compile)
        {
            var materials = compile.Files.Values.Where(r => r.Authored != null).ToList();
            var plan = LiveReconciler.Plan(baseline, compile, NoneBefore, NoneApplied, NoneShared);
            Require(materials.Count == 1 && materials[0] is { GamePath: was, TemplatePath: "" }
                    && !plan.Set.Any(r => r.Removes || r.GamePath == renamed) && plan.Clear.Count == 0,
                $"live reconcile: renaming {label} keeps the material where the game loads it ({string.Join(", ", plan.Set.Select(r => $"{r.GamePath}{(r.Removes ? " (removed)" : "")}"))})");
        }

        Kept("the mod's material of a recolor", Compile(Recolor(fromMod: true, rename: false)), Compile(Recolor(fromMod: true, rename: true)));
        Kept("a game material of a texture recolor", Compile(Recolor(fromMod: false, rename: false)), Compile(Recolor(fromMod: false, rename: true)));

        var edited = ReadRequest(elezen: false);
        edited.Materials[0].Name = "mt_c0101e6000_top_z";
        var heldModel = new Dictionary<Target, string> { [new Target(TargetKind.Model, Top.Key, 0)] = "Top / Hyur: model file not found." };
        Kept("a material whose model is held back", Compile(ReadRequest(elezen: false)), LiveCompiler.Compile(edited, Inputs(null, [], held: heldModel)));
    }

    /// <summary>A read material in another variant folder, renamed: written in that folder under its new name, where the game looks for it.</summary>
    private static void RenamedMaterialKeepsFolder()
    {
        const string was     = "chara/equipment/e6000/material/v0002/mt_c0101e6000_top_a.mtrl";
        const string renamed = "chara/equipment/e6000/material/v0002/mt_c0101e6000_top_z.mtrl";
        ItemBuildRequest Variant2()
        {
            var request = ReadRequest(elezen: false);
            var mat = request.Materials[0];
            mat.FromMod = was;
            mat.ModPaths["0101"] = was;
            return request;
        }

        var edited = Variant2();
        edited.Materials[0].Name = "mt_c0101e6000_top_z";
        var compile = Compile(edited);
        var model = compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, TopModel));
        var materials = compile.Files.Values.Where(r => r.Authored != null).ToList();
        Require(model?.Generated?.WrittenNames.SequenceEqual(["/mt_c0101e6000_top_z.mtrl"]) == true
                && materials.Count == 1 && materials[0] is { GamePath: renamed, CloneModMaterial: true } && materials[0].TemplatePath == was,
            $"live compile: a renamed material stays in the variant folder the mod has it in, made from the mod's copy ({string.Join(", ", materials.Select(r => $"{r.GamePath} from {r.TemplatePath}"))})");
        var plan = LiveReconciler.Plan(Compile(Variant2()), compile, NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Any(r => r.Removes && r.GamePath == was) && !plan.Set.Any(r => r.GamePath.Contains("/v0001/", StringComparison.Ordinal)),
            $"live reconcile: the old name's entry in that folder is taken out and nothing goes to v0001 ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
    }

    /// <summary>
    /// Elezen men have a material of their own for the top (the game's Eqdp entry has the material bit):
    /// the mod's Elezen copy is written as it is, and a rename keeps its race code.
    /// </summary>
    private static void RaceOwnCopyRenamed()
    {
        const string hyur   = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        const string elezen = "chara/equipment/e6000/material/v0001/mt_c0501e6000_top_a.mtrl";
        var eqdp = new Dictionary<string, ushort> { [ElezenM.RaceCode] = EqdpInfo.Mask(EquipSlot.Body) };
        ItemBuildRequest Copies(string name)
        {
            var read = ReadRequest();
            var mat = read.Materials[0];
            mat.Name = name;
            mat.ModPaths[ElezenM.RaceCode] = elezen;
            return Request(read.Models, [mat], eqdp: eqdp);
        }
        static List<(string GamePath, string TemplatePath)> Materials(LiveCompile compile)
            => compile.Files.Values.Where(r => r.Authored != null).Select(r => (r.GamePath, r.TemplatePath)).Order().ToList();

        var baseline = Compile(Copies(Material));
        Require(Copies(Material).MaterialRaces.SequenceEqual([HyurM, ElezenM]) && Materials(baseline).SequenceEqual([(hyur, ""), (elezen, "")]),
            $"live compile: a race with a material of its own gets its copy, at the path the mod has it ({string.Join(", ", Materials(baseline))})");

        // Read back after that rename, and renamed once more: each copy still starts from its own original.
        ItemBuildRequest ReadBack(string name)
        {
            var again = Copies(name);
            var mat = again.Materials[0];
            mat.FromMod = hyur;
            mat.ModPaths[HyurM.RaceCode] = hyur.Replace("_a.", "_z.", StringComparison.Ordinal);
            mat.ModPaths[ElezenM.RaceCode] = elezen.Replace("_a.", "_z.", StringComparison.Ordinal);
            mat.Origins[mat.ModPaths[HyurM.RaceCode]] = hyur;
            mat.Origins[mat.ModPaths[ElezenM.RaceCode]] = elezen;
            return again;
        }
        foreach (var letter in new[] { "z", "q" })
            Require(Materials(Compile(ReadBack("mt_c0101e6000_top_" + letter)))
                    .SequenceEqual([(hyur.Replace("_a.", $"_{letter}.", StringComparison.Ordinal), hyur), (elezen.Replace("_a.", $"_{letter}.", StringComparison.Ordinal), elezen)]),
                $"live compile: read back after a rename, each race's copy is made from its own original ({letter})");

        var renamed = Compile(Copies("mt_c0101e6000_top_z"));
        Require(Materials(renamed).SequenceEqual([(hyur.Replace("_a.", "_z.", StringComparison.Ordinal), hyur), (elezen.Replace("_a.", "_z.", StringComparison.Ordinal), elezen)]),
            $"live compile: renamed, each copy keeps its race code and is made from the mod's copy ({string.Join(", ", Materials(renamed))})");
        var plan = LiveReconciler.Plan(baseline, renamed, NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Where(r => r.Removes).Select(r => r.GamePath).Order(StringComparer.Ordinal).SequenceEqual([hyur, elezen]),
            "live reconcile: both old copies are taken out");
    }

    private static void MaterialEditLeavesTextures()
    {
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(shader: ShaderType.Skin)), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count > 0 && plan.Set.All(r => r.Authored != null) && plan.Clear.Count == 0,
            $"live reconcile: a material edit on a read item rewrites only its materials, never the mod's textures ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
    }

    /// <summary>A texture's recipe says how its material reads it where that shapes the file, and that alone never rewrites a .tex.</summary>
    private static void TexturesKeepTheirMaterialsReading()
    {
        ResourceReplacement Recipe(TextureSlot slot, bool translucent = false, Action<MaterialSetup>? change = null)
        {
            var mat = Mat(slot);
            mat.Translucent = translucent;
            change?.Invoke(mat);
            return Compile(Request([], [mat])).Files.Values.Single(r => r.Generated?.Kind == GeneratedKind.Texture);
        }
        TextureSlot Normal(string source, TextureCompression compression)
        {
            var slot = Slot(TextureType.Normal, source);
            slot.Compression = compression;
            return slot;
        }

        var auto = Recipe(Normal("n.png", TextureCompression.Auto));
        Require(auto.Reading is { Type: TextureType.Normal, ShaderPackage: "character.shpk", AlphaThreshold: null },
            $"live compile: a texture says which shader reads it, and no cutoff while the preset can't be read ({auto.Reading})");
        Require(Recipe(Normal("n.png", TextureCompression.Bc7)).Reading != null && Recipe(Normal("n.tex", TextureCompression.Bc7)).Reading != null,
            "live compile: a compressed normal's mipmaps follow the material, from an image or a .tex");
        Require(Recipe(Normal("n.png", TextureCompression.None)).Reading == null && Recipe(Normal("n.tex", TextureCompression.Auto)).Reading == null,
            "live compile: an uncompressed texture and a .tex copied as it is say nothing of the material");
        var placeholder = Normal(string.Empty, TextureCompression.Auto);
        placeholder.UseWhiteDummy = true;
        Require(Recipe(placeholder).Reading == null, "live compile: nor does a placeholder");
        Require(Recipe(Normal("n.png", TextureCompression.Auto), change: mat => (mat.FromMod, mat.ModShader) = ("made/up.mtrl", mat.ShaderType)).Reading == null
                && Recipe(Normal("n.png", TextureCompression.Auto), change: mat => (mat.FromGame, mat.ModShader) = ("made/up.mtrl", mat.ShaderType)).Reading == null,
            "live compile: a material copied from the mod's or the game's isn't read as the preset");
        Require(Recipe(Normal("n.png", TextureCompression.Auto), change: mat => (mat.FromMod, mat.ModShader) = ("made/up.mtrl", ShaderType.Skin)).Reading != null,
            "live compile: one whose shader was changed is made from the preset, and read as it");

        ResourceReplacement WithReading(ResourceReplacement recipe, bool translucent)
        {
            var copy = recipe.Clone();
            copy.Reading = copy.Reading! with { AlphaThreshold = 0.5f, Translucent = translucent };
            return copy;
        }
        Require(!LiveReconciler.Same(WithReading(auto, false), WithReading(auto, true)), "live reconcile: an image is converted again when its material reads it another way");
        var tex = Recipe(Normal("n.tex", TextureCompression.Bc7));
        Require(LiveReconciler.SameAsRead(WithReading(tex, false), WithReading(tex, true)), "live reconcile: a .tex the mod has is left alone when only its material changes");
        Require(!LiveReconciler.Same(WithReading(tex, false), WithReading(tex, true)), "live reconcile: one waiting to be written is written as its material reads it now");
        var picture = Slot(TextureType.Diffuse, "d.png");
        picture.Compression = TextureCompression.Auto;
        var diffuse = Recipe(picture);
        Require(diffuse.Reading != null && LiveReconciler.Same(WithReading(diffuse, false), WithReading(diffuse, true)),
            "live reconcile: a texture without opacity isn't converted again when the material turns Translucent");

        var project = new StudioProject();
        project.Replacements.Add(WithReading(auto, true));
        project.Replacements.Add(new ResourceReplacement { GamePath = TopNormal, SourcePath = "n.png" });
        var read = StudioProjectStore.DeepClone(project).Replacements;
        Require(read[0].Reading == project.Replacements[0].Reading && read[1].Reading == null, "project: a texture's reading is saved and read back, and one without stays without");
    }

    private static void RemovedPartRemoves()
    {
        var elezen = WriteConflict.KeyFor(OptionRef.Default, Top.ModelGamePath(ElezenM));
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(elezen: false)), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 1 && plan.Set[0] is { Removes: true } removes && removes.GamePath == Top.ModelGamePath(ElezenM),
            "live reconcile: a race dropped from a read item takes its model out of the mod");

        var shared = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(elezen: false)), NoneBefore, NoneApplied, new HashSet<string> { elezen });
        Require(shared.IsEmpty, "live reconcile: a dropped part another item uses too is left alone");

        var added = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(elezen: false)),
            new Dictionary<string, ResourceReplacement?> { [elezen] = new() { GamePath = Top.ModelGamePath(ElezenM), IsNew = true } }, NoneApplied, NoneShared);
        Require(added.Set.Count == 0 && added.Clear.SequenceEqual([(OptionRef.Default, Top.ModelGamePath(ElezenM))]),
            "live reconcile: a dropped part the plugin added is taken out of the sidecar, not removed from the mod");
    }

    private static void UnplacedPartKept()
    {
        var elezenPath = Top.ModelGamePath(ElezenM);
        var edited = ReadRequest();
        edited.Models[1].Option = PackPlace.Of(GroupId, OptionA);   // an option the mod doesn't have yet
        var compile = Compile(edited);
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), compile, NoneBefore, NoneApplied, NoneShared);
        Require(compile.Unplaced.Contains(elezenPath) && !plan.Set.Any(r => r.GamePath == elezenPath) && !plan.Clear.Any(c => c.GamePath == elezenPath),
            $"live reconcile: a part moved into an option not made yet keeps its old entry ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
    }

    /// <summary>A part with an error makes no recipe and the mod keeps what it has there; a held texture holds its material and the models.</summary>
    private static void HeldPartWritesNothing()
    {
        const string Why = "Top / Elezen: model file not found.";
        var elezenPath = Top.ModelGamePath(ElezenM);
        var baseline = Compile(ReadRequest());
        var edited = ReadRequest();
        edited.Models[1].SourcePath = string.Empty;
        var held = new Dictionary<Target, string> { [new Target(TargetKind.Model, Top.Key, 1)] = Why };
        var compile = LiveCompiler.Compile(edited, Inputs(null, [], held: held));
        Require(!compile.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, elezenPath))
                && compile.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, TopModel)),
            $"live compile: a held model makes no recipe; the Hyur model's is still there ({string.Join(", ", compile.Files.Keys)})");
        Require(compile.Held.SequenceEqual([Why]) && compile.HeldPaths.Contains(elezenPath), $"live compile: the held part says why ({string.Join(", ", compile.Held)})");

        var plan = LiveReconciler.Plan(baseline, compile, NoneBefore, NoneApplied, NoneShared);
        Require(!plan.Set.Any(r => r.GamePath == elezenPath) && !plan.Clear.Any(c => c.GamePath == elezenPath),
            "live reconcile: the mod keeps its model at a held part's path");
        var notHeld = LiveReconciler.Plan(baseline, Compile(edited), NoneBefore, NoneApplied, NoneShared);
        Require(notHeld.Set.Any(r => r.Removes && r.GamePath == elezenPath), "live reconcile: without the hold the emptied race would be taken out");

        var texture = LiveCompiler.Compile(ReadRequest(TextureCompression.Bc5),
            Inputs(null, [], held: new Dictionary<Target, string> { [new Target(TargetKind.Texture, Top.Key, 0, 0)] = "normal not found" }));
        var texturePlan = LiveReconciler.Plan(baseline, texture, NoneBefore, NoneApplied, NoneShared);
        Require(texture.Files.Count == 1 && texture.Files.Values.Single().GamePath.EndsWith("_m.tex", StringComparison.Ordinal) && texturePlan.Clear.Count == 0
                && texturePlan.Set.Count == 0,
            $"live compile: a held texture holds its material and every model; the other texture is unchanged ({string.Join(", ", texture.Files.Keys)}; {string.Join(", ", texturePlan.Set.Select(r => r.GamePath))})");

        var whole = LiveCompiler.Compile(ReadRequest(TextureCompression.Bc5),
            Inputs(null, [], held: new Dictionary<Target, string> { [new Target(TargetKind.Item, Top.Key)] = "item problem" }));
        Require(whole.HeldWhole && whole.Files.Count == 0 && LiveReconciler.Plan(baseline, whole, NoneBefore, NoneApplied, NoneShared).IsEmpty,
            "live compile: a problem with the item holds all of it");
    }

    private static void SharedKeyKept()
    {
        // The mask is the same file for item A and item B; A drops it.
        const string maskPath = "chara/equipment/e6000/texture/v01_c0101e6000_top_m.tex";
        var maskKey = WriteConflict.KeyFor(OptionRef.Default, maskPath);
        var otherBaseline = Compile(ReadRequest());
        var shared = Compile(ReadRequest()).Files.Keys.Where(otherBaseline.Files.ContainsKey).ToHashSet();
        var plan = LiveReconciler.Plan(Compile(ReadRequest()), Compile(ReadRequest(mask: false)), NoneBefore, NoneApplied, shared);
        Require(shared.Contains(maskKey) && !plan.Set.Any(r => r.Removes) && !plan.Clear.Any(c => c.GamePath == maskPath),
            "live reconcile: a texture another item's baseline holds is never removed for this item");
    }

    private static void PlainModelRecipe()
    {
        var compile = Compile(Request([Model(HyurM, "top.mdl")], [Mat(Slot(TextureType.Normal, "n.png"))]));
        compile.Files.TryGetValue(WriteConflict.KeyFor(OptionRef.Default, TopModel), out var recipe);
        Require(recipe?.Generated is { Kind: GeneratedKind.Model } generated && recipe.SourcePath == "top.mdl"
                && generated.WrittenNames.SequenceEqual(["/mt_c0101e6000_top_a.mtrl"]),
            $"live compile: a model is made from its file with its meshes pointed at the item's materials ({string.Join(", ", compile.Files.Keys)})");
    }

    private static void DummyRecipe()
    {
        var dummy = Model(ElezenM, string.Empty);
        dummy.UseDummy = true;
        var request = Request([dummy], [Mat(Slot(TextureType.Normal, "n.png"))], dummyPaths: new() { [ElezenM.RaceCode] = TopModel });
        var compile = Compile(request);
        var recipe = compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, Top.ModelGamePath(ElezenM)));
        Require(recipe?.Generated is { Kind: GeneratedKind.DummyModel, BaseModelPath: TopModel } generated
                && generated.WrittenNames.SequenceEqual(["mt_c0101e6000_top_a.mtrl"]),
            "live compile: a dummy race is a dummy model shaped on its base model");

        // An option's own copy of a material has the original's name, and is one mesh with it.
        var copied = Request([dummy], [Mat(Slot(TextureType.Normal, "n.png")), Mat(Slot(TextureType.Normal, "n2.png"))], dummyPaths: new() { [ElezenM.RaceCode] = TopModel });
        Require(Compile(copied).Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, Top.ModelGamePath(ElezenM)))?.Generated?.WrittenNames
                .SequenceEqual(["mt_c0101e6000_top_a.mtrl"]) == true,
            "live compile: a dummy model has one mesh per material name");

        var noBase = Compile(Request([dummy], [Mat(Slot(TextureType.Normal, "n.png"))]));
        Require(!noBase.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, Top.ModelGamePath(ElezenM))),
            "live compile: a dummy without a game model to shape it on makes nothing");
    }

    private static void TextureAtSlotPath()
    {
        var read = Slot(TextureType.Normal, "n.tex");
        read.GamePath = TopNormal;
        var compile = Compile(Request([], [Mat(read)]));
        Require(compile.Files.TryGetValue(WriteConflict.KeyFor(OptionRef.Default, TopNormal), out var recipe)
                && recipe.Generated is { Kind: GeneratedKind.Texture, Slot.SourcePath: "n.tex" },
            "live compile: a read texture is written at its own path");

        var composed = Top.TextureGamePath(MaterialNaming.ComposeTextureName(Material, MaterialNaming.DefaultPostfix(TextureType.Normal)));
        var fresh = Compile(Request([], [Mat(Slot(TextureType.Normal, "n.png"))]));
        Require(fresh.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, composed)),
            $"live compile: a new texture is written where a build writes it ({string.Join(", ", fresh.Files.Keys)})");
    }

    /// <summary> A material another mod provides gets no .mtrl; its textures are written at the paths typed for them. </summary>
    private static void ProvidedMaterialWritesOnlyTextures()
    {
        const string typed = "chara/human/c0101/obj/body/b0001/texture/made_up_body_n.tex";
        var normal = Slot(TextureType.Normal, "n.png");
        normal.GamePath = typed;
        var mat = Mat(normal);
        mat.Provided = true;
        var compile = Compile(Request([], [mat]));
        Require(compile.Files.Values.All(r => r.Authored == null) && compile.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, typed)),
            $"live compile: a provided material writes only its textures ({string.Join(", ", compile.Files.Keys)})");
    }

    /// <summary> A Bibo+ or Gen3 skin's textures default to the paths that body mod's materials read; a typed path wins. </summary>
    private static void BodyModSkinPaths()
    {
        var body = new FeatureSubject(SubjectKind.Body, new RaceGender(PlayerRace.Midlander, PlayerGender.Female), 1);
        var diffuse = Slot(TextureType.Diffuse, "d.png");
        MaterialSetup Skin(string name) => new() { Name = name, ShaderType = ShaderType.Skin };
        var bibo = MaterialCopy.WrittenPath(body, Skin("mt_c0201b0001_bibo"), diffuse);
        var gen3 = MaterialCopy.WrittenPath(body, Skin("mt_c0201b0001_b"), Slot(TextureType.Mask, "m.png"));
        Require(bibo == "chara/bibo_mid_base.tex" && gen3 == "chara/human/c0201/obj/body/b0001/texture/tfgen3midf_mask.tex",
            $"skin paths: a body mod's skin is written where its material reads it ({bibo}, {gen3})");
        diffuse.GamePath = "chara/made_up.tex";
        Require(MaterialCopy.WrittenPath(body, Skin("mt_c0201b0001_bibo"), diffuse) == "chara/made_up.tex", "skin paths: a typed path wins");
    }

    private static void MaterialPointsAtTextures()
    {
        var compile = Compile(Request([], [Mat(Slot(TextureType.Normal, "n.png"), Slot(TextureType.Mask, "m.png"))]));
        var material = compile.Files.Values.SingleOrDefault(r => r.Authored != null);
        var textures = compile.Files.Values.Where(r => r.Generated?.Kind == GeneratedKind.Texture).Select(r => r.GamePath).ToList();
        Require(material?.Authored != null && textures.Count == 2
                && material.Authored.Textures.Select(t => t.SharedGamePath).SequenceEqual(textures),
            "live compile: the material points at the texture recipes, and makes none of its own");
        Require(material is { CloneModMaterial: false, CloneGameMaterial: false },
            "live compile: a material with a preset is made from it");
    }

    private static void ReadPathsKept()
    {
        const string v2 = "chara/equipment/e6000/material/v0002/mt_c0101e6000_top_a.mtrl";
        var mat = Mat(Slot(TextureType.Normal, "n.png"));
        mat.ModPaths["0101"] = v2;
        var compile = Compile(Request([], [mat]));
        Require(compile.Files.Values.Any(r => r.Authored != null && r.GamePath == v2)
                && !compile.Files.Values.Any(r => r.Authored != null && r.GamePath.Contains("/v0001/", StringComparison.Ordinal)),
            "live compile: a read material is written at the path the mod has it at");

        // An option the mod names by position.
        var indexed = new OptionRef("#0", "#1");
        var place = PackPlace.Of(GroupId, OptionB);
        var inGroup = Mat(Slot(TextureType.Normal, "n.png"));
        inGroup.ModPaths["0101"] = v2;
        inGroup.Option = place;
        var placed = Compile(Request([], [inGroup]), p => p == place ? indexed : p == PackPlace.Default ? OptionRef.Default : null);
        Require(placed.Files.TryGetValue(WriteConflict.KeyFor(indexed, v2), out var recipe) && recipe.Option == indexed.Serialize(),
            $"live compile: it goes into the option the mod has it in ({string.Join(", ", placed.Files.Keys)})");
    }

    private static void ReadMaterialClones()
    {
        var mat = Mat(Slot(TextureType.Normal, "n.png"));
        mat.FromMod = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        mat.ModShader = mat.ShaderType;
        mat.ModPaths["0101"] = mat.FromMod;
        var material = Compile(Request([], [mat])).Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(material is { CloneModMaterial: true, TemplatePath: "" },
            "live compile: a read material is made from the mod's own copy while its shader stays");

        const string elsewhere = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_b.mtrl";
        foreach (var fromGame in new[] { false, true })
        {
            var copy = mat.Clone();
            (copy.FromMod, copy.FromGame) = fromGame ? (string.Empty, elsewhere) : (elsewhere, string.Empty);
            Require(Compile(Request([], [copy])).Files.Values.SingleOrDefault(r => r.Authored != null) is { TemplatePath: elsewhere } made
                    && made.CloneGameMaterial == fromGame && made.CloneModMaterial == !fromGame,
                "live compile: a material made as a copy of another one still starts from that one");
        }

        mat.ShaderType = ShaderType.Skin;
        var changed = Compile(Request([], [mat])).Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(changed is { CloneModMaterial: false },
            "live compile: a read material whose shader changed is made like a new one");
    }

    /// <summary>
    /// A material read from a mod, pasted onto its item: the copy's own textures are files of its own,
    /// under its own name, never at the path the mod has the original's at.
    /// </summary>
    private static void PastedReadMaterial()
    {
        const string was     = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
        const string texture = "chara/test/texture/own_n.tex";
        var slot = Slot(TextureType.Normal, "n.png");
        slot.GamePath = texture;
        var original = Mat(slot);
        original.FromMod = was;
        original.ModShader = original.ShaderType;
        original.ModPaths["0101"] = was;

        List<string> Textures(MaterialSetup copy)
            => Compile(Request([Model(HyurM, "top.mdl")], [original, copy])).Files.Values
                .Where(r => r.Generated?.Kind == GeneratedKind.Texture).Select(r => r.GamePath).Order(StringComparer.Ordinal).ToList();
        List<string> Both(MaterialSetup copy)
            => new[] { texture, PathNormalizer.GamePath(Top.TextureGamePath(MaterialNaming.ComposeTextureName(copy.Name, copy.Textures[0].Postfix))) }
                .Order(StringComparer.Ordinal).ToList();

        var own = MaterialCopy.For(original, Top, Top, [original.Name], shareTextures: false);
        Require(Textures(own).SequenceEqual(Both(own)),
            $"live compile: a read material pasted with its own textures writes them under its own name ({string.Join(", ", Textures(own))})");

        var shared = MaterialCopy.For(original, Top, Top, [original.Name], shareTextures: true);
        Require(shared.Textures[0].SharedGamePath == texture && Textures(shared).SequenceEqual([texture]),
            "live compile: pasted with Keep texture paths, it reads the original's texture where the mod has it");
        shared.Textures[0].SharedGamePath = string.Empty;   // Separate
        shared.Textures[0].SharedFrom = null;
        Require(Textures(shared).SequenceEqual(Both(shared)),
            $"live compile: separated, its texture is a file of its own ({string.Join(", ", Textures(shared))})");

        // Onto an item of another set: the copy goes where that item's models look, made from the mod's material.
        var onCoat = MaterialCopy.For(original, Top, Coat, [], shareTextures: false);
        var material = Compile(new ItemBuildRequest
        {
            Subject             = Coat,
            Models              = [Model(HyurM, "coat.mdl")],
            Materials           = [onCoat],
            ModelMaterialSlots  = [new ModelMaterialSlot { MaterialIndex = 0 }],
            NativeRaces         = new HashSet<RaceGender>(),
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
        }).Files.Values.SingleOrDefault(r => r.Authored != null);
        Require(material is { CloneModMaterial: true, TemplatePath: was }
                && material.GamePath == PathNormalizer.GamePath(Coat.MaterialGamePath(Coat.MaterialNameFor(onCoat.Name, HyurM), HyurM)),
            $"live compile: pasted onto another item, it is written in that item's folder ({material?.GamePath} from {material?.TemplatePath})");
    }

    // ── Texture changes in an option ─────────────────────────────────────────

    private const string LongNormal = @"C:\made\up\mod\long\top_n.tex";
    private static readonly OptionRef LongOption = new("#0", "#1");

    /// <summary>The mod's options for <see cref="OptionA"/>: option A is the mod's "#0"/"#1".</summary>
    private static OptionRef? WithOptionA(string? place)
        => place == PackPlace.Default ? OptionRef.Default : place == PackPlace.Of(GroupId, OptionA) ? LongOption : null;

    /// <summary><see cref="ReadRequest"/> with the normal changed in option A to <paramref name="file"/>.</summary>
    private static ItemBuildRequest ChangedRequest(string file = LongNormal)
    {
        var request = ReadRequest();
        request.Materials[0].Textures[0].Changes.Add(new TextureChange { Place = PackPlace.Of(GroupId, OptionA), SourcePath = file });
        return request;
    }

    /// <summary>
    /// A texture change compiles to one recipe in its option at the slot's path, from its file as the texture itself; the
    /// slot's own recipe stays as it was, so adding the change sets that option's entry only, and a change read from the mod writes nothing.
    /// </summary>
    private static void TextureChangeRecipe()
    {
        var compile = Compile(ChangedRequest(), WithOptionA);
        var key = WriteConflict.KeyFor(LongOption, TopNormal);
        Require(compile.Files.TryGetValue(key, out var recipe) && recipe is { SourcePath: LongNormal, Generated.Slot: { SourcePath: LongNormal, Changes.Count: 0 } }
                && recipe.Generated.Slot.Compression == TextureCompression.Bc7 && recipe.Option == LongOption.Serialize(),
            $"live compile: a texture change is a recipe in its option at the slot's path, from its own file ({recipe?.SourcePath})");
        var own = compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, TopNormal));
        Require(own?.Generated?.Slot is { Changes.Count: 0 } && own.SourcePath != LongNormal, "live compile: the slot's own recipe carries no change");

        var added = LiveReconciler.Plan(Compile(ReadRequest(), WithOptionA), compile, NoneBefore, NoneApplied, NoneShared);
        Require(added.Set.Count == 1 && added.Set[0].Option == LongOption.Serialize() && added.Set[0].GamePath == TopNormal && added.Clear.Count == 0,
            $"live reconcile: a change added sets the option's entry only ({string.Join(", ", added.Set.Select(r => $"{r.Option}|{r.GamePath}"))})");
        Require(LiveReconciler.Plan(compile, Compile(ChangedRequest(), WithOptionA), NoneBefore, NoneApplied, NoneShared).IsEmpty,
            "live reconcile: a change read from the mod compiles to what the mod has, so nothing is written");

        var shared = ChangedRequest();
        shared.Materials[0].Textures[0].SharedGamePath = "chara/equipment/e6000/texture/v01_c0101e6000_top_other_n.tex";
        Require(!Compile(shared, WithOptionA).Files.ContainsKey(key), "live compile: a change on a shared slot writes nothing");
    }

    /// <summary>"Use the one underneath": the change dropped takes the option's entry out of the mod, the default files' kept.</summary>
    private static void UseUnderneathRemoves()
    {
        var plan = LiveReconciler.Plan(Compile(ChangedRequest(), WithOptionA), Compile(ReadRequest(), WithOptionA), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set is [{ Removes: true } removes] && removes.Option == LongOption.Serialize() && removes.GamePath == TopNormal && plan.Clear.Count == 0,
            $"live reconcile: the change dropped removes the option's entry and nothing else ({string.Join(", ", plan.Set.Select(r => $"{r.Option}|{r.GamePath}|{r.Removes}"))})");
    }

    private static void VariantFiles()
    {
        var slot = Slot(TextureType.Normal, string.Empty);
        slot.UseVariants = true;
        slot.VariantGroup = GroupId;
        slot.VariantPaths = [@"C:\made\up\red.png", @"C:\made\up\blue.png"];
        var groups = new List<PackGroup>
        {
            new() { Id = GroupId, Name = "Colour", Options = [new() { Id = OptionA, Name = "Red", Key = "red" }, new() { Id = OptionB, Name = "Blue", Key = "blue" }] },
        };
        var red = new OptionRef("g", "red");
        var blue = new OptionRef("g", "blue");
        OptionRef? OptionOf(string? p) => p == PackPlace.Of(GroupId, OptionA) ? red : p == PackPlace.Of(GroupId, OptionB) ? blue : p == PackPlace.Default ? OptionRef.Default : null;
        var compile = Compile(Request([], [Mat(slot)]), OptionOf, groups);
        var variants = compile.Files.Values.Where(r => r.Authored == null).ToList();
        Require(variants.Count == 2 && variants.All(r => r.Generated == null)
                && variants.Select(r => (r.Option, Path.GetFileName(r.SourcePath))).OrderBy(v => v.Option).SequenceEqual(
                    [(blue.Serialize(), "blue.png"), (red.Serialize(), "red.png")]),
            $"live compile: each variant file is a recipe in its own option ({string.Join(", ", compile.Files.Keys)})");
    }

    /// <summary>Two slots share a group; a mask named unlike its normal was moved into the normal's option: both files go there.</summary>
    private static void VariantFilesMovedTogether()
    {
        var normal = Slot(TextureType.Normal, string.Empty);
        normal.UseVariants = true;
        normal.VariantGroup = GroupId;
        normal.VariantPaths = [@"C:\made\up\red_norm.png", @"C:\made\up\blue_norm.png"];
        var mask = Slot(TextureType.Mask, string.Empty);
        mask.UseVariants = true;
        mask.VariantGroup = GroupId;
        mask.VariantPaths = [@"C:\made\up\red_mask.png"];
        var groups = new List<PackGroup>
        {
            new() { Id = GroupId, Name = "Colour", Options =
            [
                new() { Id = OptionA, Name = "Red", Key = "red_norm", AlsoKeys = ["red_mask"] },
                new() { Id = OptionB, Name = "Blue", Key = "blue_norm" },
            ] },
        };
        var red = new OptionRef("g", "red");
        var blue = new OptionRef("g", "blue");
        OptionRef? OptionOf(string? p) => p == PackPlace.Of(GroupId, OptionA) ? red : p == PackPlace.Of(GroupId, OptionB) ? blue : p == PackPlace.Default ? OptionRef.Default : null;
        var compile = Compile(Request([], [Mat(normal, mask)]), OptionOf, groups);
        var placed = compile.Files.Values.Where(r => r.Authored == null).Select(r => (r.Option, Path.GetFileName(r.SourcePath))).OrderBy(v => v.Option).ThenBy(v => v.Item2).ToList();
        Require(placed.SequenceEqual([(blue.Serialize(), "blue_norm.png"), (red.Serialize(), "red_mask.png"), (red.Serialize(), "red_norm.png")]),
            $"live compile: a variant file moved into another option by name goes there with that option's own file ({string.Join(", ", placed)})");
    }

    private static void UnplacedHeld()
    {
        var model = Model(HyurM, "top.mdl");
        model.Option = PackPlace.Of(GroupId, OptionA);
        var compile = Compile(Request([model], []));
        Require(compile.Files.Count == 0 && compile.Unplaced.SequenceEqual([TopModel]),
            "live compile: a part whose option the mod doesn't have yet makes nothing and is listed");
    }

    private static void RepeatedVariantNames()
    {
        const string first = @"C:\made\up\mod\Blue\chara\blue.tex";
        const string second = @"C:\made\up\mod\Blue 2\chara\blue.tex";
        var slot = Slot(TextureType.Normal, string.Empty);
        slot.UseVariants = true;
        slot.VariantGroup = GroupId;
        slot.VariantPaths = [first, second];
        var blue = new OptionRef("#0", "#0");
        var blue2 = new OptionRef("#0", "#1");
        var inputs = Inputs(null, [], new Dictionary<string, OptionRef>(StringComparer.OrdinalIgnoreCase) { [first] = blue, [second] = blue2 });
        var compile = LiveCompiler.Compile(Request([], [Mat(slot)]), inputs);
        var options = compile.Files.Values.Where(r => r.Authored == null).Select(r => r.Option).Order(StringComparer.Ordinal).ToList();
        Require(options.SequenceEqual([blue.Serialize(), blue2.Serialize()]),
            $"live compile: two variant files of one name go into the two options they were read from ({string.Join(", ", options)})");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static LiveCompile Compile(ItemBuildRequest request, Func<string?, OptionRef?>? optionOf = null, List<PackGroup>? groups = null)
        => LiveCompiler.Compile(request, Inputs(optionOf, groups ?? []));

    private static LiveCompileInputs Inputs(Func<string?, OptionRef?>? optionOf, List<PackGroup> groups,
        IReadOnlyDictionary<string, OptionRef>? variantOptions = null, IReadOnlyDictionary<Target, string>? held = null) => new()
    {
        Held           = held ?? new Dictionary<Target, string>(),
        OptionOf       = optionOf ?? (p => p == PackPlace.Default ? OptionRef.Default : null),
        PresetPath     = _ => "Presets/made-up.mtrl",
        Groups         = groups,
        VariantOptions = variantOptions ?? new Dictionary<string, OptionRef>(),
    };

    private static ItemBuildRequest Request(List<RaceModelEntry> models, List<MaterialSetup> materials, Dictionary<string, string>? dummyPaths = null,
        Dictionary<string, ushort>? eqdp = null)
    {
        var (races, byModel) = MaterialRaces(models, eqdp);
        return new ItemBuildRequest
        {
            Subject             = Top,
            Models              = models,
            Materials           = materials,
            ModelMaterialSlots  = Enumerable.Range(0, materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces         = new HashSet<RaceGender>(),
            MaterialRaces       = races,   // [null] with no models, as the real request has it
            MaterialRaceByModel = byModel,
            VanillaEqdp         = eqdp ?? new Dictionary<string, ushort>(),
            DummyBasePaths      = dummyPaths ?? new Dictionary<string, string>(),
        };
    }

    /// <summary>
    /// The races the top's materials are written for, and the race each model race's are looked up under,
    /// from the factory <c>PortSession.ItemRequest</c> asks (<see cref="MaterialNaming.MaterialRaces"/>,
    /// as GameDataService does), with <paramref name="eqdp"/> as the game's Eqdp entry of each race.
    /// </summary>
    private static (IReadOnlyList<RaceGender?> Races, Dictionary<string, RaceGender> ByModel) MaterialRaces(
        IReadOnlyList<RaceModelEntry> models, IReadOnlyDictionary<string, ushort>? eqdp)
    {
        RaceGender RaceFor(RaceGender race) => MaterialNaming.GearMaterialRace(Top.Item.Slot, race, eqdp?.GetValueOrDefault(race.RaceCode) ?? 0);
        return (MaterialNaming.MaterialRaces(Top, models, RaceFor), models.Select(m => m.RaceGender).Distinct().ToDictionary(r => r.RaceCode, RaceFor));
    }

    private static RaceModelEntry Model(RaceGender race, string source)
        => new() { Race = race.Race, Gender = race.Gender, SourcePath = source, Option = PackPlace.Default };

    private static MaterialSetup Mat(params TextureSlot[] slots)
    {
        var material = new MaterialSetup { Name = Material, Option = PackPlace.Default };
        material.Textures.AddRange(slots);
        return material;
    }

    private static TextureSlot Slot(TextureType type, string source)
        => new() { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), SourcePath = source, Option = PackPlace.Default };
}
