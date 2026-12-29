using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Stash;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Mod Browser's Build mode: a build only makes new mods, variant files of different items never
/// share a file, explicit mesh-part material picks follow their material when the materials list
/// changes, two items may write one path into different options, and mod folder names Windows can store.
/// </summary>
internal static class ModBuildScenarios
{
    public static void Run(string testRoot)
    {
        var root = Path.Combine(testRoot, "ModBuild");
        Directory.CreateDirectory(root);

        ExistingFolderIsRefused(root);              // writers-1/-2
        LeftoversAreRemoved(root);
        MetaIsReplacedWhole(root);
        EmptyDescriptionStaysEmpty(root);
        WeaponPaths();
        WeaponKeys();
        WeaponImcIsWrittenAsWeapon(root);
        UnknownKeyTagsResolveToNothing();
        WeaponVanillaMaterialFallsBackToV1();
        ModWindowsTakeWeaponsAndAnimations();
        CreaturePaths();
        CreatureKeys();
        CreatureImcIsWrittenAsPenumbraWritesIt(root);
        VariantNamesAreBuildWide();              // writers-3
        MaterialLinksFollowTheirMaterials();        // models-1
        SharedMaterialsAreCopiedForTheItem();
        PastedTexturesFollowTheirOriginal();
        MaterialPastedIntoAnOption();
        TextureVariantsArePickedFiles(root);
        VariantOptionsAreNamedApart();
        StashRowsAreMarkedByKind();
        SamePathInAnotherOptionIsNoConflict();      // models-3
        DuplicateGroupAndOptionNames();
        SkinAndKeptMaterialsAreLeftOnPurpose();
        RepeatedIssuesAreSaidOnce();
        ConfirmationsFollowTheirMaterial();
        FolderNamesWindowsCanStore();               // writers-7
        VanillaModelsCanBeSwitchedOff();
        PartTagsMakeAnImcGroup(root);
        PartSetupShapesTheGroup();
        MaterialsAreFittedToTheModel(root);
        OtherSubjectsFitWithTheirPreset(root);
        HairAlphaGoesIntoTheMadeNormal(root);
        HairAlphaIsTheMapOverTheHairsUvs();
        FittedColourVariantsAreVariants(root);
        FitListsDiffuseCandidates(root);
        DefaultsFollowTheStash(root);
        ApplyMakesItDyeable(root);
        KeepDiffusesChangesNothing(root);
        VariantsAreMadeDyeableWhenChosen(root);
        FitRemembersPartMasks(root);
        OnePendingFitAtATime();
        AStalePendingFitIsDropped();
        MetalPresetIsGoldWithPlaceholders();
        NewGearMaterialsStartTranslucentWithBackfaces();
        FitsTakeTheFirstModel();
        FitsApplyOnlyWhileStillWanted(root);
        FitReadsTheModelAndTheStash(root);
        FitFindsMapsInFoldersOfTheirOwn(root);
        FitTakesTheMaterialsOwnMaps(root);
        LaterFitReplacesTheEarlierOne();
        FitLooksInTheStashFolders();
        ColladaDiffusesAreFound(root);
        DeepColladaIsLeftOut(root);
        ColladaMaterialsStayInTheirFolder(root);
        ColladaRipsShareAFolder(root);
        ALookPerFolderFindsItsTextures(root);
        ColladaPiecesAreToldApartByUvs(root);
        ColladaUvPointsAreRead(root);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Materials fitted to a model
    // ─────────────────────────────────────────────────────────────────────────

    private static readonly IReadOnlyDictionary<TexturePurpose, string> NoTextures = new Dictionary<TexturePurpose, string>();

    private static string FitFile(string root, string name)
    {
        var path = Path.Combine(root, "fit", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[] { 1 });
        return path;
    }

    private static string Types(MaterialSetup material) => string.Join(", ", material.Textures.Select(t => t.Type));

    private static bool Placeholder(MaterialSetup material, TextureType type)
        => material.Textures.Single(t => t.Type == type) is { UseWhiteDummy: true, SourcePath: "" } slot
        && slot.DummyPreset == (type == TextureType.Mask && material.ShaderType == ShaderType.Character ? DummyTextureLibrary.ClothKey : "");

    /// <summary>
    /// A model dropped on gear gets one material per material its meshes name, in mesh order, without
    /// the shared body groups: "Gear with Diffuse" where the stash has a diffuse for it, else "Gear",
    /// and placeholders in the slots nothing fills. They line up with the meshes the way Auto links do.
    /// </summary>
    private static void MaterialsAreFittedToTheModel(string root)
    {
        var topDiffuse = FitFile(root, "top_d.png");
        var topNormal  = FitFile(root, "top_n.png");
        var glovesNormal = FitFile(root, "gloves_n.png");
        var found = new Dictionary<string, IReadOnlyDictionary<TexturePurpose, string>>
        {
            ["/Top.mtrl"]    = new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = topDiffuse, [TexturePurpose.Normal] = topNormal },
            ["/Gloves.mtrl"] = new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = Path.Combine(root, "fit", "gone.png"), [TexturePurpose.Normal] = glovesNormal },
        };
        var asked = new List<string>();
        FoundTextures TexturesFor(string name)
        {
            asked.Add(name);
            return FoundTextures.Of(found.GetValueOrDefault(name) ?? NoTextures);
        }

        var subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });
        var female = RaceInfo.BaseFor(PlayerGender.Female);
        var meshes = new[] { "/Top.mtrl", "/bibo.mtrl", "/Gloves.mtrl", "/top.mtrl", "/Plain.mtrl" };
        var fit = MaterialFit.Fit(meshes, TexturesFor, subject, female, otherPreset: null);

        Require(fit.ModelNames.SequenceEqual(new[] { "/Top.mtrl", "/Gloves.mtrl", "/Plain.mtrl" }) && asked.SequenceEqual(fit.ModelNames),
            $"one material per name the meshes use, in mesh order, once each, without shared body groups ({string.Join(", ", fit.ModelNames)})");
        Require(fit.Materials.Select(m => m.Name).SequenceEqual(new[] { "mt_c0201e6000_top_a", "mt_c0201e6000_top_b", "mt_c0201e6000_top_c" }),
            $"named as + Material names them, for the naming race ({string.Join(", ", fit.Materials.Select(m => m.Name))})");

        var top = fit.Materials[0];
        Require(top.ShaderType == ShaderType.Character && Types(top) == "Diffuse, Normal, Mask, Index",
            $"a diffuse in the stash makes \"Gear with Diffuse\" ({Types(top)})");
        Require(top.Textures[0].SourcePath == topDiffuse && top.Textures[1].SourcePath == topNormal && top.Textures.Take(2).All(t => !t.UseWhiteDummy)
                && Placeholder(top, TextureType.Mask) && Placeholder(top, TextureType.Index),
            "its diffuse and normal come from the stash; the mask gets cloth's placeholder and the index the default one");
        Require(top.Textures.All(t => t.Compression == TextureCompression.Auto), "every slot starts on Auto");

        var gloves = fit.Materials[1];
        Require(Types(gloves) == "Normal, Mask, Index" && gloves.Textures[0].SourcePath == glovesNormal && Placeholder(gloves, TextureType.Mask),
            $"a diffuse that isn't on disk makes \"Gear\"; the normal still comes from the stash ({Types(gloves)})");
        var plain = fit.Materials[2];
        Require(Types(plain) == "Normal, Mask, Index" && plain.Textures.All(t => t.UseWhiteDummy),
            "nothing found makes \"Gear\" with placeholders in every slot");

        var written = ModelMaterialLinks.WrittenNames(subject, fit.Materials, female);
        var plan = ModelMaterialLinks.Plan(meshes, null, written);
        Require(plan.SequenceEqual(new[] { written[0], null, written[1], written[0], written[2] }),
            $"left on Auto, each mesh lands on the material fitted to its own name ({string.Join(", ", plan.Select(p => p ?? "keep"))})");

        Require(MaterialFit.Fit(new[] { "/bibo.mtrl", "/bibopube.mtrl" }, TexturesFor, subject, female, null).Materials.Count == 0,
            "a model naming only shared body groups gets no materials");
        var weapon = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, false));
        var hair = MaterialPresets.All.First(p => p.Name == "Hair");
        var weaponFit = MaterialFit.Fit(new[] { "/Top.mtrl" }, TexturesFor, weapon, null, hair);
        Require(weaponFit.Materials.Single() is { Name: "mt_w0201b0001_a", ShaderType: ShaderType.Character } only && Types(only) == "Diffuse, Normal, Mask, Index",
            "a weapon fits like gear, whatever preset is passed for other subjects");
    }

    /// <summary>Hair, faces, tails and ears get the preset the + Material menu suggests for them, passed in; without one, the gear rule.</summary>
    private static void OtherSubjectsFitWithTheirPreset(string root)
    {
        var normal  = FitFile(root, "hair_n.png");
        var diffuse = FitFile(root, "hair_d.png");
        FoundTextures TexturesFor(string name)
            => FoundTextures.Of(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse, [TexturePurpose.Normal] = normal });
        var female = RaceInfo.BaseFor(PlayerGender.Female);
        var hairSubject = new FeatureSubject(SubjectKind.Hair, female, 5);

        var hair = MaterialFit.Fit(new[] { "/Hair.mtrl" }, TexturesFor, hairSubject, female, MaterialPresets.All.First(p => p.Name == "Hair")).Materials.Single();
        Require(hair.ShaderType == ShaderType.Hair && Types(hair) == "Normal, Mask" && hair.Name == hairSubject.DefaultMaterialName(1, female),
            $"a hair takes the preset passed in, and no diffuse slot is added for the stash's diffuse ({Types(hair)}, {hair.Name})");
        var hairMask = hair.Textures.Single(t => t.Type == TextureType.Mask);
        Require(hair.Textures[0] is { UseDiffuseNormal: true, UseWhiteDummy: false } && hair.Textures[0].SourcePath == diffuse
                && hairMask is { UseHairDiffuseMask: true, UseWhiteDummy: false } && hairMask.SourcePath == diffuse,
            "its normal skips the stash's: both its normal and its mask are made from the stash's diffuse");
        PortSession.FitDefaults(hair, Path.Combine(root, "fit", "moved_mask.png"));
        Require(string.IsNullOrEmpty(hairMask.NormalSourcePath) && hairMask.SourcePath == diffuse,
            "a base mask moved or deleted since Settings picked it is left out");
        var baseMask = FitFile(root, "base_mask.png");
        PortSession.FitDefaults(hair, baseMask);
        Require(hair.Textures[0] is { UseDiffuseNormal: true } && hair.Textures[0].SourcePath == diffuse
                && hairMask is { UseHairDiffuseMask: true } && hairMask.SourcePath == diffuse && hairMask.NormalSourcePath == baseMask,
            "the base mask picked in Settings becomes the base the diffuse is laid into");
        var baseNormal = FitFile(root, "base_normal.png");
        PortSession.FitDefaults(hair, baseMask, baseNormal);
        Require(hair.Textures[0] is { UseDiffuseNormal: true, UseAlphaOverlay: false } && hair.Textures[0].SourcePath == diffuse && string.IsNullOrEmpty(hair.Textures[0].NormalSourcePath),
            "a hair with a diffuse keeps the normal made from it, whatever base normal Settings has");

        var tail = MaterialFit.Fit(new[] { "/Tail.mtrl" }, TexturesFor, new FeatureSubject(SubjectKind.Tail, female, 1), female, otherPreset: null);
        Require(tail.Materials.Single() is { ShaderType: ShaderType.Character } fallback && Types(fallback) == "Diffuse, Normal, Mask, Index" && tail.WithDiffuse == 1,
            "a subject with no suggested preset fits like gear");
    }

    /// <summary>
    /// A hair whose alpha map the stash keeps apart from its textures (a Sims extraction's textures/alpha/) gets the
    /// map as the opacity of the normal made from its diffuse; with no diffuse its placeholder stays and uses no map.
    /// Gear never asks for a hair's alpha.
    /// </summary>
    private static void HairAlphaGoesIntoTheMadeNormal(string root)
    {
        var alpha   = FitFile(root, "hair_alpha.png");
        var diffuse = FitFile(root, "hair_d.png");
        var female = RaceInfo.BaseFor(PlayerGender.Female);
        var asked = new List<string>();
        string? AlphaFor(string name)
        {
            asked.Add(name);
            return alpha;
        }
        MaterialSetup Hair() => MaterialFit.Fit(new[] { "/Hair.mtrl" }, _ => FoundTextures.Of(NoTextures), new FeatureSubject(SubjectKind.Hair, female, 5),
            female, MaterialPresets.All.First(p => p.Name == "Hair"), AlphaFor).Materials.Single();
        TextureSlot NormalOf(MaterialSetup material) => material.Textures.Single(t => t.Type == TextureType.Normal);

        var hair = Hair();
        Require(asked.SequenceEqual(new[] { "/Hair.mtrl" }) && NormalOf(hair).AlphaSourcePath == alpha && Placeholder(hair, TextureType.Normal),
            "a hair with no alpha beside its textures asks for the material's, and its empty normal keeps its placeholder");
        var baseMask = FitFile(root, "base_mask.png");
        PortSession.FitDefaults(hair, baseMask);
        Require(NormalOf(hair) is { UseAlphaOverlay: false, UseWhiteDummy: true, SourcePath: "" } p && p.AlphaSourcePath == alpha,
            "with no diffuse the placeholder stays, keeping the map picked but not using it");
        Require(hair.Textures.Single(t => t.Type == TextureType.Mask) is { UseWhiteDummy: false, UseHairDiffuseMask: false } m && m.SourcePath == baseMask,
            "with no diffuse the mask is the base mask as it is");
        var moved = Hair();
        PortSession.FitDefaults(moved, Path.Combine(root, "fit", "moved_mask.png"));
        Require(moved.Textures.Single(t => t.Type == TextureType.Mask) is { UseWhiteDummy: true, SourcePath: "" },
            "a base mask that is gone leaves the mask's placeholder");
        var baseNormal = FitFile(root, "base_normal.png");
        var withBase = Hair();
        PortSession.FitDefaults(withBase, baseMask, baseNormal);
        Require(NormalOf(withBase) is { UseAlphaOverlay: true, UseWhiteDummy: false, UseDiffuseNormal: false } b && b.SourcePath == baseNormal && b.AlphaSourcePath == alpha,
            "with no diffuse the normal is the base normal with the alpha map added");
        var movedNormal = Hair();
        PortSession.FitDefaults(movedNormal, baseMask, Path.Combine(root, "fit", "moved_normal.png"));
        Require(Placeholder(movedNormal, TextureType.Normal), "a base normal moved or deleted since Settings picked it is left out");
        var texBase = Hair();
        PortSession.FitDefaults(texBase, baseMask, FitFile(root, "base_normal.tex"));
        Require(NormalOf(texBase) is { UseAlphaOverlay: false, UseWhiteDummy: false }, "a game .tex base normal takes no alpha map");

        asked.Clear();
        var withDiffuse = MaterialFit.Fit(new[] { "/Hair.mtrl" }, _ => FoundTextures.Of(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse }),
            new FeatureSubject(SubjectKind.Hair, female, 5), female, MaterialPresets.All.First(p => p.Name == "Hair"), AlphaFor).Materials.Single();
        PortSession.FitDefaults(withDiffuse);
        Require(NormalOf(withDiffuse) is { UseDiffuseNormal: true, UseAlphaOverlay: false, UseWhiteDummy: false } n && n.SourcePath == diffuse && n.AlphaSourcePath == alpha,
            "with a diffuse the normal is made from it, with the alpha map as its opacity");

        asked.Clear();
        var gear = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });
        MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => FoundTextures.Of(NoTextures), gear, female, null, AlphaFor);
        Require(asked.Count == 0, "gear never asks for a hair's alpha map");

        var own = MaterialFit.Fit(new[] { "/Hair.mtrl" }, _ => FoundTextures.Of(new Dictionary<TexturePurpose, string> { [TexturePurpose.Other] = alpha }),
            new FeatureSubject(SubjectKind.Hair, female, 5), female, MaterialPresets.All.First(p => p.Name == "Hair"), AlphaFor).Materials.Single();
        Require(asked.Count == 0 && NormalOf(own) is { UseAlphaOverlay: true } ownNormal && ownNormal.AlphaSourcePath == alpha,
            "a hair takes its stash material's own alpha map before looking for one by its UVs");
    }

    /// <summary>
    /// Of the stash's alpha maps, a hair takes the one whose painted part overlaps its UVs clearly the most: none
    /// when the best overlaps too little, or two overlap about as much.
    /// </summary>
    private static void HairAlphaIsTheMapOverTheHairsUvs()
    {
        const int Grid = 64;
        static TextureItems.Layout Painted(Func<int, int, bool> where)
            => new(Enumerable.Range(0, Grid * Grid).Select(i => where(i % Grid, i / Grid)).ToArray());
        var hair    = Painted((x, y) => x < 32 && y < 32);
        var own     = Painted((x, y) => x < 30 && y < 32);          // IoU 0.94
        var other   = Painted((x, y) => x >= 32);                   // 0
        var near    = Painted((x, y) => x < 28 && y < 32);          // IoU 0.875
        var partial = Painted((x, y) => x < 16 && y < 32);          // IoU 0.5

        Require(ModelTextureLookup.BestAlpha(hair, new[] { ("other", other), ("own", own), ("unread", (TextureItems.Layout?)null) }) == "own",
            "the map over the hair's UVs is its alpha; one that couldn't be read is skipped");
        Require(ModelTextureLookup.BestAlpha(hair, new (string, TextureItems.Layout?)[] { ("own", own), ("near", near) }) == null, "two maps about as close give none");
        Require(ModelTextureLookup.BestAlpha(hair, new (string, TextureItems.Layout?)[] { ("partial", partial) }) == null, "a map over too little of the hair is not its alpha");
        Require(ModelTextureLookup.BestAlpha(hair, Array.Empty<(string, TextureItems.Layout?)>()) == null, "no maps give none");
    }

    /// <summary>
    /// A material the stash has several diffuses for (colour variants) gets them all as variants of its diffuse slot,
    /// the one found first first and kept as its file; one diffuse on disk stays a single file.
    /// </summary>
    private static void FittedColourVariantsAreVariants(string root)
    {
        var red    = FitFile(root, "dress_red.png");
        var blue   = FitFile(root, "dress_blue.png");
        var normal = FitFile(root, "dress_n.png");
        var gone   = Path.Combine(root, "fit", "dress_gone.png");
        FoundTextures TexturesFor(string name) => new(
            new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = red, [TexturePurpose.Normal] = normal },
            name == "/Dress.mtrl" ? new[] { red, blue, gone } : new[] { red, gone });
        var subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Dress", ModelId = 6000, Slot = EquipSlot.Body });
        var female = RaceInfo.BaseFor(PlayerGender.Female);
        var fit = MaterialFit.Fit(new[] { "/Dress.mtrl", "/Belt.mtrl" }, TexturesFor, subject, female, otherPreset: null);

        var dress = fit.Materials[0];
        var variants = dress.Textures.Single(t => t.Type == TextureType.Diffuse);
        Require(Types(dress) == "Diffuse, Normal, Mask, Index" && variants is { UseVariants: true, UseWhiteDummy: false } && variants.SourcePath == red
                && variants.VariantPaths.SequenceEqual(new[] { red, blue }),
            $"several diffuses on disk make a variant slot, the first found first ({string.Join(", ", variants.VariantPaths.Select(Path.GetFileName))})");
        Require(dress.Textures.Single(t => t.Type == TextureType.Normal) is { UseVariants: false } n && n.SourcePath == normal, "the other slots stay single files");
        var belt = fit.Materials[1].Textures.Single(t => t.Type == TextureType.Diffuse);
        Require(belt is { UseVariants: false } && belt.SourcePath == red && belt.VariantPaths.Count == 0, "one diffuse on disk stays one file");

        var hair = MaterialFit.Fit(new[] { "/Dress.mtrl" }, TexturesFor, new FeatureSubject(SubjectKind.Hair, female, 5), female,
            MaterialPresets.All.First(p => p.Name == "Hair")).Materials.Single();
        Require(hair.Textures.All(t => !t.UseVariants && t.Type != TextureType.Diffuse), "a hair still gets no diffuse slot");
    }

    // ── Made dyeable from the diffuse, once the user confirms ──

    /// <summary>A gear "/Top.mtrl" with the stash's textures for it, and a "/Plain.mtrl" the stash has nothing for.</summary>
    private static MaterialFitResult DyeFit(string diffuse, string? normal = null)
    {
        var top = new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse };
        if (normal != null)
            top[TexturePurpose.Normal] = normal;
        return MaterialFit.Fit(new[] { "/Top.mtrl", "/Plain.mtrl" }, name => FoundTextures.Of(name == "/Top.mtrl" ? top : NoTextures),
            FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);
    }

    private static string Slots(MaterialSetup material) => string.Join("; ", material.Textures.Select(t =>
        $"{t.Type} {t.SourcePath} dummy={t.UseWhiteDummy} variants={t.UseVariants} dyeable={t.UseDyeable} fromDiffuse={t.UseDiffuseNormal} own={t.NormalSourcePath}"));

    /// <summary>
    /// A gear material that got a diffuse from the stash is listed to be made dyeable: whether the diffuse is all the
    /// stash has for it, whether it has a normal, and whether its diffuse has variants. One without a diffuse and a
    /// hair are not listed, and nothing is dyeable before the user confirms.
    /// </summary>
    private static void FitListsDiffuseCandidates(string root)
    {
        var diffuse = FitFile(root, "dye_top_d.png");
        var normal  = FitFile(root, "dye_top_n.png");
        var only = DyeFit(diffuse);
        Require(only.Candidates.Count == 1 && only.Candidates[0] is { Material: 0, OnlyDiffuse: true, HasNormal: false, HasVariants: false } c && c.Diffuse == diffuse,
            $"a diffuse alone in the stash makes one candidate ({string.Join(", ", only.Candidates)})");
        Require(only.Materials.All(m => DyeableSetup.DiffuseOf(m) == null), "nothing is dyeable straight out of the fit");
        Require(DyeFit(diffuse, normal).Candidates.Single() is { OnlyDiffuse: false, HasNormal: true }, "a diffuse with a normal is not the diffuse alone");

        var blue = FitFile(root, "dye_top_blue.png");
        var variants = MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => new FoundTextures(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse },
            new[] { diffuse, blue }), FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);
        Require(variants.Candidates.Single() is { HasVariants: true } v && v.Diffuse == diffuse, "a diffuse with colour variants says so, the first its file");

        var female = RaceInfo.BaseFor(PlayerGender.Female);
        var hair = MaterialFit.Fit(new[] { "/Hair.mtrl" }, _ => FoundTextures.Of(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse }),
            new FeatureSubject(SubjectKind.Hair, female, 5), female, MaterialPresets.All.First(p => p.Name == "Hair"));
        Require(hair.Candidates.Count == 0, "a hair is never a candidate");
    }

    /// <summary>A diffuse alone starts dyeable; one with other textures starts as it is. Variants stay variants, and no normal is made unasked.</summary>
    private static void DefaultsFollowTheStash(string root)
    {
        var diffuse = FitFile(root, "dye_top_d.png");
        var only = DyeableFit.Defaults(DyeFit(diffuse).Candidates).Single();
        Require(only == new DyeableChoice(0, true, false), $"the diffuse alone is made dyeable, its normal left flat ({only})");
        var both = DyeableFit.Defaults(DyeFit(diffuse, FitFile(root, "dye_top_n.png")).Candidates).Single();
        Require(both == new DyeableChoice(0, false, false), $"a diffuse with a normal is left as it is ({both})");
        var defaults = DyeableFit.Defaults(new[] { new DyeableCandidate(2, diffuse, true, false, true), new DyeableCandidate(3, diffuse, true, true, false) });
        Require(defaults.SequenceEqual(new[] { new DyeableChoice(2, false, false), new DyeableChoice(3, true, false) }),
            $"variants are never made dyeable by default, and no normal is made from a diffuse ({string.Join(", ", defaults)})");
    }

    /// <summary>
    /// Applied, a dyeable choice makes the material dyeable from its diffuse, and a normal choice makes the normal from
    /// that diffuse, the slot's own file kept aside. The fit's defaults keep both.
    /// </summary>
    private static void ApplyMakesItDyeable(string root)
    {
        var diffuse = FitFile(root, "dye_top_d.png");
        var fit = DyeFit(diffuse);
        var plainBefore = Slots(fit.Materials[1]);
        var made = DyeableFit.Apply(fit, new[] { new DyeableChoice(0, true, true), new DyeableChoice(1, true, true) });
        var top = fit.Materials[0];
        var normal = top.Textures.Single(t => t.Type == TextureType.Normal);
        Require(made == 1 && DyeableSetup.DiffuseOf(top) is { } dye && ReferenceEquals(dye, top.Textures.Single(t => t.Type == TextureType.Diffuse)),
            $"the candidate is made dyeable from its diffuse slot, a material not listed is skipped ({made})");
        Require(normal is { UseDiffuseNormal: true, UseWhiteDummy: false, UseAlphaOverlay: false, NormalSourcePath: "" } && normal.SourcePath == diffuse,
            $"its normal is made from that diffuse ({Slots(top)})");
        Require(Types(top) == "Diffuse, Normal, Mask, Index" && Slots(fit.Materials[1]) == plainBefore, "the index slot is the one it had, the other material unchanged");
        PortSession.FitDefaults(top);
        Require(normal is { UseDiffuseNormal: true, UseWhiteDummy: false } && normal.SourcePath == diffuse && DyeableSetup.DiffuseOf(top) != null,
            "the fit's defaults keep both");

        var ownNormal = FitFile(root, "dye_top_n.png");
        var withNormal = DyeFit(diffuse, ownNormal);
        Require(DyeableFit.Apply(withNormal, new[] { new DyeableChoice(0, false, true) }) == 0
                && withNormal.Materials[0].Textures.Single(t => t.Type == TextureType.Normal) is { UseDiffuseNormal: true } n
                && n.SourcePath == diffuse && n.NormalSourcePath == ownNormal && DyeableSetup.DiffuseOf(withNormal.Materials[0]) == null,
            "a normal made from the diffuse keeps the slot's own file aside, and the material stays undyed");
    }

    /// <summary>Keeping the diffuses changes nothing the fit made.</summary>
    private static void KeepDiffusesChangesNothing(string root)
    {
        var fit = DyeFit(FitFile(root, "dye_top_d.png"));
        var before = fit.Materials.Select(Slots).ToList();
        Require(DyeableFit.Apply(fit, new[] { new DyeableChoice(0, false, false) }) == 0 && fit.Materials.Select(Slots).SequenceEqual(before)
                && fit.Materials.All(m => DyeableSetup.DiffuseOf(m) == null),
            "no choice made, nothing changes and nothing is dyeable");
        Require(DyeableFit.Apply(fit, Array.Empty<DyeableChoice>()) == 0 && fit.Materials.Select(Slots).SequenceEqual(before), "nor with no choices");
    }

    /// <summary>
    /// A material whose diffuse has colour variants is not made dyeable by default. Chosen, it is made dyeable from the diffuse
    /// picked (the first when none is), its other variants dropped, and its normal is made from that diffuse. Unchosen, it keeps
    /// its variants and its normal comes from the first.
    /// </summary>
    private static void VariantsAreMadeDyeableWhenChosen(string root)
    {
        var diffuse = FitFile(root, "dye_top_d.png");
        var blue = FitFile(root, "dye_top_blue.png");
        MaterialFitResult Fit() => MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => new FoundTextures(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse },
            new[] { diffuse, blue }), FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);

        var fit = Fit();
        var top = fit.Materials[0];
        var slot = top.Textures.Single(t => t.Type == TextureType.Diffuse);
        Require(fit.Candidates.Single() is { HasVariants: true } c && c.Diffuses.SequenceEqual(new[] { diffuse, blue }) && slot.UseVariants,
            "the fit gives the diffuse its variants, and the candidate lists them, the first first");
        Require(!DyeableFit.Defaults(fit.Candidates).Single().Dyeable, "a diffuse of variants is not made dyeable by default");
        var made = DyeableFit.Apply(fit, new[] { new DyeableChoice(0, true, true, From: blue) });
        Require(made == 1 && slot is { UseVariants: false, UseDyeable: true, VariantPaths.Count: 0, VariantGroup: null } && slot.SourcePath == blue
                && ReferenceEquals(DyeableSetup.DiffuseOf(top), slot),
            $"chosen, it is made dyeable from the diffuse picked, its other variants dropped ({made}, {Slots(top)})");
        Require(top.Textures.Single(t => t.Type == TextureType.Normal) is { UseDiffuseNormal: true } normal && normal.SourcePath == blue,
            "its normal is made from the diffuse picked");

        var first = Fit();
        DyeableFit.Apply(first, new[] { new DyeableChoice(0, true, false, From: Path.Combine(root, "fit", "not_a_variant.png")) });
        Require(first.Materials[0].Textures.Single(t => t.Type == TextureType.Diffuse) is { UseDyeable: true, UseVariants: false } firstSlot && firstSlot.SourcePath == diffuse,
            "a pick that is none of its diffuses makes it dyeable from the first");

        var kept = Fit();
        DyeableFit.Apply(kept, new[] { new DyeableChoice(0, false, true, From: blue) });
        var keptSlot = kept.Materials[0].Textures.Single(t => t.Type == TextureType.Diffuse);
        Require(keptSlot is { UseVariants: true, UseDyeable: false } && keptSlot.VariantPaths.SequenceEqual(new[] { diffuse, blue })
                && kept.Materials[0].Textures.Single(t => t.Type == TextureType.Normal) is { UseDiffuseNormal: true } keptNormal && keptNormal.SourcePath == diffuse,
            "unchosen, it keeps its variants and its normal is made from the first");
    }

    /// <summary>
    /// The fit job puts the part masks its meshes draw on onto the diffuse slot, each on Auto, so Keep diffuses and a material left
    /// undyed remember them; made dyeable with Masks unticked, the slot drops them.
    /// </summary>
    private static void FitRemembersPartMasks(string root)
    {
        var fitFolder = Path.Combine(root, "fit");
        var diffuse = StashMap(new StashManifest(), fitFolder, "mask_top_d.png", TexturePurpose.Diffuse, 200);
        var belt = Path.Combine(fitFolder, "Mask_Belt.png");
        var lace = Path.Combine(fitFolder, "Mask_Lace.png");
        foreach (var mask in new[] { belt, lace })
        {
            // Black with a white band: a part mask.
            using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8, new SixLabors.ImageSharp.PixelFormats.Rgba32(0, 0, 0, 255));
            for (var x = 0; x < 8; x++)
                image[x, 2] = new SixLabors.ImageSharp.PixelFormats.Rgba32(255, 255, 255, 255);
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, mask);
        }
        var broken = Path.Combine(fitFolder, "Mask_Broken.png");
        File.WriteAllBytes(broken, new byte[] { 1 });
        MaterialFitResult Fitted()
        {
            var item = new PortItem(FitGear());
            var fit = MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => new FoundTextures(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse },
                new[] { diffuse }) { PartMasks = new[] { belt, broken, lace, Path.Combine(fitFolder, "Mask_Gone.png") } }, FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);
            // No model to read, so no mesh draws the material: every black-and-white mask the stash found is kept.
            return MaterialFitJobs.WithPartMasks(fit, FitRequest(item, Path.Combine(fitFolder, "no_model.mdl")));
        }
        static TextureSlot Diffuse(MaterialFitResult fit) => fit.Materials[0].Textures.Single(t => t.Type == TextureType.Diffuse);

        var auto = InstantEdit.Services.Materials.DyeablePick.Auto;
        var kept = Fitted();
        Require(kept.Candidates.Single().Masks.SequenceEqual(new[] { belt, lace })
                && Diffuse(kept).DyeableMasks.Select(m => (m.Path, m.Dye)).SequenceEqual(new[] { (belt, auto), (lace, auto) }),
            $"part masks: the fit puts the readable masks on disk on the candidate and its diffuse slot, each on Auto ({string.Join(", ", Diffuse(kept).DyeableMasks.Select(m => m.Path))})");
        Require(DyeableFit.Defaults(kept.Candidates).Single().Masks, "part masks: the window ticks them");
        Require(DyeableFit.Apply(kept, Array.Empty<DyeableChoice>()) == 0 && Diffuse(kept).DyeableMasks.Count == 2, "part masks: Keep diffuses keeps them on the slot");
        var undyed = Fitted();
        Require(DyeableFit.Apply(undyed, new[] { new DyeableChoice(0, false, false, Masks: false) }) == 0 && Diffuse(undyed).DyeableMasks.Count == 2,
            "part masks: a material left unticked remembers them, Masks unticked or not");
        var withMasks = Fitted();
        Require(DyeableFit.Apply(withMasks, new[] { new DyeableChoice(0, true, false) }) == 1 && Diffuse(withMasks) is { UseDyeable: true, DyeableMasks.Count: 2 },
            "part masks: made dyeable, it keeps them");
        var without = Fitted();
        Require(DyeableFit.Apply(without, new[] { new DyeableChoice(0, true, false, Masks: false) }) == 1 && Diffuse(without) is { UseDyeable: true, DyeableMasks.Count: 0 },
            "part masks: made dyeable with Masks unticked, it drops them");
        var none = MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => FoundTextures.Of(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse }),
            FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);
        Require(ReferenceEquals(MaterialFitJobs.WithPartMasks(none, FitRequest(new PortItem(FitGear()), "none.mdl")), none) && Diffuse(none).DyeableMasks.Count == 0,
            "part masks: a fit with none found is left as it is");

        // A step that fails (here a request without its subject) loses no fit: it is kept with no masks, and none half written.
        var failing = MaterialFit.Fit(new[] { "/Top.mtrl" }, _ => new FoundTextures(new Dictionary<TexturePurpose, string> { [TexturePurpose.Diffuse] = diffuse },
            new[] { diffuse }) { PartMasks = new[] { belt, lace } }, FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null);
        Exception? warned = null;
        var failed = MaterialFitJobs.WithPartMasks(failing, FitRequest(new PortItem(FitGear()), "none.mdl") with { Subject = null! },
            warn: (ex, _) => warned = ex);
        Require(failed.Materials.Count == failing.Materials.Count && failed.Candidates.Count == 1 && failed.Candidates[0].Masks.Count == 0
                && Diffuse(failed).DyeableMasks.Count == 0 && warned != null, "part masks: when finding them fails, the fit is kept without them, and says why");
        var cancelled = false;
        try
        {
            MaterialFitJobs.WithPartMasks(failing, FitRequest(new PortItem(FitGear()), "none.mdl"), new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Require(cancelled, "part masks: a cancelled fit stops there");
    }

    /// <summary>A fit waiting for the user is dropped once its item no longer wants it, and kept while it does.</summary>
    private static void AStalePendingFitIsDropped()
    {
        const string model = @"C:\m\Top.mdl";
        var item = new PortItem(FitGear());
        item.Models.Add(new RaceModelEntry { SourcePath = model });
        var pending = new PendingFit(new FinishedFit(FitRequest(item, model), new MaterialFitOutcome(Fitted(1, 1), null, null), null), FromDrop: true,
            new List<DyeableChoice>());
        Require(!DyeableFit.Stale(pending, item), "a fit stays while its item still wants it");
        Require(DyeableFit.Stale(pending, null), "it goes once the item left the pack");
        item.Materials.Add(new MaterialSetup { Name = "mine" });
        Require(DyeableFit.Stale(pending, item), "it goes once the item has materials it was not asked to replace");
        item.Materials.Clear();
        item.Models[0].SourcePath = @"C:\m\Other.mdl";
        Require(DyeableFit.Stale(pending, item), "it goes once the item builds from another model");
    }

    /// <summary>While a fit waits for the user, no other finished fit is taken: it stays in the jobs until the popup closes.</summary>
    private static void OnePendingFitAtATime()
    {
        var jobs = new MaterialFitJobs();
        var item = new PortItem(FitGear());
        var found = new MaterialFitOutcome(Fitted(1, 1), null, null);
        var pending = new PendingFit(new FinishedFit(FitRequest(item, "first.mdl"), found, null), FromDrop: true, new List<DyeableChoice>());
        var second = FitRequest(item, "second.mdl");
        using var ran = new ManualResetEventSlim();
        jobs.Start(second, _ =>
        {
            ran.Set();
            return found;
        });
        Require(ran.Wait(TimeSpan.FromSeconds(10)), "the second fit runs");
        Thread.Sleep(50);
        Require(!DyeableFit.TakeNextFit(jobs, pending, out _), "while a fit waits for the user, the next is not taken");

        FinishedFit? later = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (later == null && clock.Elapsed < TimeSpan.FromSeconds(10))
            if (!DyeableFit.TakeNextFit(jobs, null, out later))
                Thread.Sleep(5);
        Require(later is { } back && back.Request == second && back.Outcome == found, "once the popup closes, it comes back");
    }

    /// <summary>
    /// The Metal preset is gear on its own bundled material, every colour row a gold metal, with a flat
    /// normal, the metal mask and a white index as placeholders. The template follows the material only
    /// while it stays on character.shpk.
    /// </summary>
    private static void MetalPresetIsGoldWithPlaceholders()
    {
        var metal = MaterialPresets.All.Single(p => p.Name == "Metal");
        var material = MaterialSetup.FromPreset(metal, "mt_test_a");
        Require(material.ShaderType == ShaderType.Character && Types(material) == "Normal, Mask, Index" && material.Textures.All(t => t.UseWhiteDummy),
            $"Metal is gear with placeholders in every slot ({Types(material)})");
        Require(material.Textures.Single(t => t.Type == TextureType.Mask).DummyPreset == DummyTextureLibrary.MetalKey
                && Placeholder(material, TextureType.Normal) && Placeholder(material, TextureType.Index),
            "the mask is the metal placeholder; the normal and index take their role's default");

        Require(Path.GetFileName(MaterialPresetLibrary.FindPresetPath(material)) == MaterialPresets.MetalTemplate
                && Path.GetFileName(MaterialPresetLibrary.FindPresetPath(material.Clone())) == MaterialPresets.MetalTemplate,
            "it builds from its own material, and a copy does too");
        var gear = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear"), "mt_test_b");
        Require(gear.Template == "" && Path.GetFileName(MaterialPresetLibrary.FindPresetPath(gear)) == "Default Equipment - Mask.mtrl",
            "Gear keeps the usual material");
        material.ShaderType = ShaderType.CharacterGlass;
        Require(Path.GetFileName(MaterialPresetLibrary.FindPresetPath(material)) == "Glasses.mtrl", "on another shader the template is that shader's");

        var rows = MaterialEditorScenarios.PresetDocument("character/" + MaterialPresets.MetalTemplate).Table!.Rows;
        Require(rows.Length == 32 && rows.All(row => row == rows[0]) && rows[0].Metalness == 1f && MathF.Abs(rows[0].Roughness - 0.2f) < 0.01f
                && rows[0].Diffuse.X > rows[0].Diffuse.Y && rows[0].Diffuse.Y > rows[0].Diffuse.Z && rows[0].Specular == rows[0].Diffuse,
            $"every row of the bundled material is the same gold metal ({rows[0].Diffuse}, metalness {rows[0].Metalness}, roughness {rows[0].Roughness})");
        var white = MaterialEditorScenarios.PresetDocument("character/" + MaterialPresets.WhiteMetalTemplate).Table!.Rows;
        Require(white.Length == 32 && white.All(row => row == rows[0] with { Diffuse = white[0].Diffuse, Specular = white[0].Specular })
                && white[0].Diffuse is { X: 1f, Y: 1f, Z: 1f } && white[0].Specular == white[0].Diffuse,
            $"the white one is the same but for its colour ({white[0].Diffuse})");
    }

    /// <summary>A gear material made new starts Translucent and showing its backfaces; other shaders keep their template's flags.</summary>
    private static void NewGearMaterialsStartTranslucentWithBackfaces()
    {
        var gear = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear"), "mt_test_a");
        var hair = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Hair"), "mt_test_h");
        MaterialSetup.NewGearDefaults(gear);
        MaterialSetup.NewGearDefaults(hair);
        Require(gear is { Translucent: true, ShowBackfaces: true } && gear.Clone() is { Translucent: true, ShowBackfaces: true },
            "a new gear material is translucent and shows its backfaces, and a copy keeps both");
        Require(hair is { Translucent: false, ShowBackfaces: false }, "a new hair material keeps its template's flags");
    }

    // ── The fit asked for on a Build item, worked out off the render thread ──

    private static GearSubject FitGear() => new(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });

    private static MaterialFitRequest FitRequest(PortItem item, string model)
        => new(item.Key, model, item.Materials.ToArray(), item.Subject, RaceInfo.BaseFor(PlayerGender.Female), null);

    private static MaterialFitResult Fitted(int materials, int withDiffuse)
        => new(Enumerable.Range(0, materials).Select(i => new MaterialSetup { Name = $"m{i}" }).ToList(),
               Enumerable.Range(0, materials).Select(i => $"/m{i}.mtrl").ToList(), withDiffuse, withDiffuse, Array.Empty<DyeableCandidate>());

    /// <summary>A model dropped or picked on an item without materials fits them, from the first file of several; "Fit to model" uses the first race's file.</summary>
    private static void FitsTakeTheFirstModel()
    {
        var item = new PortItem(FitGear());
        Require(MaterialFitJobs.FileToFit(item, new[] { @"C:\m\Top.mdl", @"C:\m\Top_b.mdl" }) == @"C:\m\Top.mdl",
            "of several model files set at once, the fit uses the first");
        Require(MaterialFitJobs.FileToFit(item, Array.Empty<string>()) == null, "no file, no fit");
        item.Materials.Add(new MaterialSetup { Name = "mine" });
        Require(MaterialFitJobs.FileToFit(item, new[] { @"C:\m\Top.mdl" }) == null, "an item with materials keeps them when a model is set");

        var models = new PortItem(FitGear());
        Require(MaterialFitJobs.ModelFile(models) == null, "without a race model, Fit to model has no file");
        models.Models.Add(new RaceModelEntry { UseDummy = true, SourcePath = @"C:\m\Old.mdl" });
        models.Models.Add(new RaceModelEntry());
        models.Models.Add(new RaceModelEntry { UseVariants = true });
        Require(MaterialFitJobs.ModelFile(models) == null, "a generated dummy, a race without a file and an empty variant set give none");
        models.Models.Add(new RaceModelEntry { UseVariants = true, VariantPaths = { @"C:\m\A.mdl", @"C:\m\B.mdl" } });
        models.Models.Add(new RaceModelEntry { SourcePath = @"C:\m\Top.mdl" });
        Require(MaterialFitJobs.ModelFile(models) == @"C:\m\A.mdl", "the first race with a file gives it: of variants, the first");
    }

    /// <summary>
    /// A finished fit goes in only while its item still wants it: still in the pack, with the very materials it had
    /// when the fit was asked for, and still built from that model, unchanged since it was read.
    /// </summary>
    private static void FitsApplyOnlyWhileStillWanted(string root)
    {
        const string model = @"C:\m\Top.mdl";
        var item = new PortItem(FitGear());
        item.Models.Add(new RaceModelEntry { SourcePath = model });
        var request = FitRequest(item, model);
        Require(MaterialFitJobs.StillWanted(request, item), "a fit goes in while its item has no materials and builds from the model");
        Require(MaterialFitJobs.StillWanted(request with { ModelPath = model.ToUpperInvariant() }, item), "whatever the path's case");
        Require(!MaterialFitJobs.StillWanted(request, null), "not once the item left the pack");
        Require(!MaterialFitJobs.StillWanted(request with { Item = 99 }, item), "not on another item");
        Require(MaterialFitJobs.TakesSelection(request, new Target(TargetKind.Item, item.Key))
                && MaterialFitJobs.TakesSelection(request, new Target(TargetKind.Model, item.Key, 0)),
            "a fit that goes in selects its first material while the item, or something in it, is selected");
        Require(!MaterialFitJobs.TakesSelection(request, new Target(TargetKind.Item, 99)) && !MaterialFitJobs.TakesSelection(request, new Target(TargetKind.Build))
                && !MaterialFitJobs.TakesSelection(request, null),
            "a late fit never pulls the selection back from elsewhere");

        item.Materials.Add(new MaterialSetup { Name = "mine" });
        Require(!MaterialFitJobs.StillWanted(request, item), "not once the item has a material of its own");

        // "Fit to model" over two materials: it replaces those two, and only while they are still the item's.
        item.Materials.Add(new MaterialSetup { Name = "theirs" });
        var replace = FitRequest(item, model);
        var asked = item.Materials.ToList();
        Require(MaterialFitJobs.StillWanted(replace, item), "Fit to model replaces the materials it was asked to replace");
        asked[0].ShaderType = ShaderType.Skin;
        Require(MaterialFitJobs.StillWanted(replace, item), "the same materials, edited in place, are still the ones it replaces");
        item.Materials.Add(new MaterialSetup { Name = "another" });
        Require(!MaterialFitJobs.StillWanted(replace, item), "not once one was added meanwhile");
        item.Materials.RemoveAt(0);
        Require(!MaterialFitJobs.StillWanted(replace, item), "nor once one was removed and another added, the count the same");
        item.Materials.Clear();
        item.Materials.AddRange(new[] { asked[0].Clone(), asked[1].Clone() });
        Require(!MaterialFitJobs.StillWanted(replace, item), "nor once they were replaced by others alike (Match vanilla materials, a paste)");
        item.Materials.Clear();
        item.Materials.AddRange(new[] { asked[1], asked[0] });
        Require(!MaterialFitJobs.StillWanted(replace, item), "nor once they were moved");
        item.Materials.Clear();

        item.Models[0].SourcePath = @"C:\m\Other.mdl";
        Require(!MaterialFitJobs.StillWanted(request, item), "not once the race builds from another file");
        item.Models[0].UseVariants = true;
        item.Models[0].VariantPaths.Add(model);
        Require(MaterialFitJobs.StillWanted(request, item), "a variant set holding the file still builds from it");
        item.Models[0].UseDummy = true;
        Require(!MaterialFitJobs.StillWanted(request, item), "a generated dummy doesn't");

        // Why a wanted fit isn't applied.
        var file = Path.Combine(root, "fit", "Stamped.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
        var stamp = ModelStamp.Of(file);
        var three = new MaterialFitOutcome(Fitted(3, 2), null, stamp);
        Require(stamp != null && MaterialFitJobs.Problem(three, file, ModelStamp.Of(file)) == null, "a fit of a file unchanged since it was read goes in");
        File.AppendAllText(file, "more");
        var written = MaterialFitJobs.Problem(three, file, ModelStamp.Of(file));
        Require(written != null, $"a file written again since it was read isn't fitted ({written})");
        Require(MaterialFitJobs.Problem(new MaterialFitOutcome(null, "Could not read Top.mdl (file not found).", null), model, null) != null,
            "nor one whose read failed");
        var none = MaterialFitJobs.Problem(new MaterialFitOutcome(Fitted(0, 0), null, stamp), file, stamp);
        Require(none != null, $"nor a model naming no materials of its own ({none})");
    }

    /// <summary>
    /// The fit off the render thread: the model's own material names, the stash's textures for them; a model
    /// that can't be read (being written, broken, gone) fits nothing and says why.
    /// </summary>
    private static void FitReadsTheModelAndTheStash(string root)
    {
        var stash = Path.Combine(root, "fit-stash");
        var outfit = Path.GetFullPath(Path.Combine(stash, "Outfit"));
        if (Directory.Exists(outfit))
            Directory.Delete(outfit, true);
        var diffuse = Path.Combine(outfit, "Textures", "top_d.png");
        Directory.CreateDirectory(Path.GetDirectoryName(diffuse)!);
        File.WriteAllBytes(diffuse, new byte[] { 1 });
        var manifest = new StashManifest { Source = @"C:\p\Outfit.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };
        manifest.Entries.Add(new StashEntry { Path = "Textures/top_d.png", Kind = StashKind.Texture, Purpose = TexturePurpose.Diffuse });
        manifest.Materials.Add(new StashMaterial { Name = "Top", Textures = { [TexturePurpose.Diffuse] = "Textures/top_d.png" } });
        manifest.Write(outfit);
        var model = Path.Combine(outfit, "Blender", "Top.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/Top.mtrl", "/bibo.mtrl", "/Plain.mtrl"]));

        var item = new PortItem(FitGear());
        item.Models.Add(new RaceModelEntry { SourcePath = model });
        var request = FitRequest(item, model);
        MaterialFitOutcome Run(string path) => MaterialFitJobs.Run(request with { ModelPath = path }, new[] { stash }, Array.Empty<string>(), CancellationToken.None);

        var outcome = Run(model);
        Require(outcome is { Problem: null, Fit: { Materials.Count: 2, WithDiffuse: 1 } } && outcome.Stamp == ModelStamp.Of(model),
            $"the model's own materials are fitted, with the stash's textures ({outcome.Problem ?? $"{outcome.Fit?.Materials.Count} materials"})");
        Require(outcome.Fit!.Materials[0].Textures.Any(t => t.Type == TextureType.Diffuse && t.SourcePath == diffuse)
                && outcome.Fit.Materials.Select(m => m.Name).SequenceEqual(new[] { "mt_c0201e6000_top_a", "mt_c0201e6000_top_b" }),
            "named for the naming race, the stash's diffuse in the first");
        Require(MaterialFitJobs.Problem(outcome, model, ModelStamp.Of(model)) == null,
            "it goes in");

        using (new FileStream(model, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var held = Run(model);
            Require(held is { Fit: null, Problem: not null },
                $"a model another program is writing isn't fitted ({held.Problem})");
        }
        var broken = Path.Combine(outfit, "Blender", "Broken.mdl");
        File.WriteAllBytes(broken, new byte[] { 1, 2, 3 });
        Require(Run(broken).Problem != null, "nor one that isn't a model");
        var gone = Run(Path.Combine(outfit, "Gone.mdl")).Problem;
        Require(gone != null, $"nor one that isn't there ({gone})");

        // Dropped or picked, only a stash model is fitted: one from anywhere else keeps its own material paths.
        var loose = Path.Combine(root, "fit-loose", "Top.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        File.WriteAllBytes(loose, ModCheckFixtures.Mdl(["/mt_c0201e6111_top_a.mtrl"]));
        var dropped = MaterialFitJobs.Run(request with { ModelPath = loose, OnlyFromStash = true }, new[] { stash }, Array.Empty<string>(), CancellationToken.None);
        Require(dropped is { NotInStash: true, Fit: null, Problem: null },
            $"a model dropped from outside the stash is left alone, quietly ({dropped.Problem ?? $"{dropped.Fit?.Materials.Count} materials"})");
        var fitAnyway = MaterialFitJobs.Run(request with { ModelPath = loose }, new[] { stash }, Array.Empty<string>(), CancellationToken.None);
        Require(fitAnyway is { NotInStash: false, Problem: null, Fit.Materials.Count: 1 }, "Fit to model fits it all the same");
        var fromStash = MaterialFitJobs.Run(request with { OnlyFromStash = true }, new[] { stash }, Array.Empty<string>(), CancellationToken.None);
        Require(fromStash is { NotInStash: false, Fit.Materials.Count: 2 }, "a stash model dropped is fitted");
        var brokenLoose = Path.Combine(root, "fit-loose", "Broken.mdl");
        File.WriteAllBytes(brokenLoose, new byte[] { 1, 2, 3 });
        Require(MaterialFitJobs.Run(request with { ModelPath = brokenLoose, OnlyFromStash = true }, new[] { stash }, Array.Empty<string>(), CancellationToken.None)
                is { NotInStash: true, Problem: null },
            "nor does a broken model from outside the stash warn when dropped");
    }

    /// <summary>
    /// A Unity outfit that keeps each map type in a folder of its own (Texture/BaseColor/P1, Texture/Opacity): its materials
    /// use the opacity through a property no slot has, so the stash lists it as Other under them. The fit still finds each
    /// set's opacity and roughness, from the folder the model's material came from, for a model in a loose folder merged
    /// with the extraction and for one saved inside it.
    /// </summary>
    private static void FitFindsMapsInFoldersOfTheirOwn(string root)
    {
        var stash = Path.GetFullPath(Path.Combine(root, "fit-maps-stash"));
        var loose = Path.GetFullPath(Path.Combine(root, "fit-maps-loose"));
        foreach (var folder in new[] { stash, loose })
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        var outfit = Path.Combine(stash, "Outfit");
        var extra  = Path.Combine(stash, "Extra");

        var unity = new StashManifest { Source = @"C:\p\Outfit.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };
        string[] p1 = ["P1_Default", "P1_Red"];
        StashMap(unity, outfit, "Texture/BaseColor/P1/P1_Default.png", TexturePurpose.Diffuse, 200, "P1_Default");
        StashMap(unity, outfit, "Texture/BaseColor/P1/P1_Color.png", TexturePurpose.Diffuse, 150, "P1_Red");
        StashMap(unity, outfit, "Texture/Normal/P1_Normal.png", TexturePurpose.Normal, 128, p1);
        var p1Opacity = StashMap(unity, outfit, "Texture/Opacity/P1_Opacity.png", TexturePurpose.Other, 70, p1);
        var p1Rough   = StashMap(unity, outfit, "Texture/Roughness/P1_Roughness.png", TexturePurpose.Mask, 90, p1);
        var p1Metal   = StashMap(unity, outfit, "Texture/Metallic/P1_Metallic.png", TexturePurpose.Mask, 255, p1);
        var p1Ao      = StashMap(unity, outfit, "Texture/AO/P1_AO.png", TexturePurpose.Occlusion, 200, p1);
        StashMap(unity, outfit, "Texture/BaseColor/P2/P2_Default.png", TexturePurpose.Diffuse, 200, "P2_Default");
        StashMap(unity, outfit, "Texture/Normal/P2_Normal.png", TexturePurpose.Normal, 128, "P2_Default");
        var p2Opacity = StashMap(unity, outfit, "Texture/Opacity/P2_Opacity.png", TexturePurpose.Other, 255, "P2_Default");
        StashMap(unity, outfit, "Texture/BaseColor/P3/P3_Default.png", TexturePurpose.Diffuse, 200, "P3_Default");
        StashMap(unity, outfit, "Texture/Normal/P3_Normal.png", TexturePurpose.Normal, 128, "P3_Default");
        // Named as an opacity map, but listed as a diffuse: a diffuse with an alpha of its own, never the set's opacity.
        StashMap(unity, outfit, "Texture/Opacity/P3_Alpha.png", TexturePurpose.Diffuse, 70, "P3_Default");
        unity.Materials.Add(StashMaterialOf("P1_Default", (TexturePurpose.Diffuse, "Texture/BaseColor/P1/P1_Default.png"), (TexturePurpose.Normal, "Texture/Normal/P1_Normal.png"),
            (TexturePurpose.Mask, "Texture/Metallic/P1_Metallic.png"), (TexturePurpose.Occlusion, "Texture/AO/P1_AO.png")));
        unity.Materials.Add(StashMaterialOf("P1_Red", (TexturePurpose.Diffuse, "Texture/BaseColor/P1/P1_Color.png")));
        unity.Materials.Add(StashMaterialOf("P2_Default", (TexturePurpose.Diffuse, "Texture/BaseColor/P2/P2_Default.png"), (TexturePurpose.Normal, "Texture/Normal/P2_Normal.png")));
        unity.Materials.Add(StashMaterialOf("P3_Default", (TexturePurpose.Diffuse, "Texture/BaseColor/P3/P3_Default.png"), (TexturePurpose.Normal, "Texture/Normal/P3_Normal.png")));
        unity.Write(outfit);

        // Another extraction with a material of the same name, its opacity listed under it: it sorts first, but isn't P1's.
        var other = new StashManifest { Source = @"C:\p\Extra.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };
        StashMap(other, extra, "Texture/BaseColor/P1/P1_Default.png", TexturePurpose.Diffuse, 100, "P1_Default");
        StashMap(other, extra, "Texture/Opacity/P1_Opacity.png", TexturePurpose.Other, 255, "P1_Default");
        other.Materials.Add(StashMaterialOf("P1_Default", (TexturePurpose.Diffuse, "Texture/BaseColor/P1/P1_Default.png")));
        other.Write(extra);

        byte[] mdl = ModCheckFixtures.Mdl(["/P1.mtrl", "/P2.mtrl", "/P3.mtrl"]);
        var looseModel = Path.Combine(loose, "Outfit.mdl");
        var savedModel = Path.Combine(outfit, "Blender", "Outfit.mdl");
        foreach (var model in new[] { looseModel, savedModel })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(model)!);
            File.WriteAllBytes(model, mdl);
        }

        foreach (var merged in new[] { new[] { loose, outfit }, new[] { loose, outfit, extra } })
            foreach (var (model, route) in new[] { (looseModel, "a loose folder merged with it"), (savedModel, "the extraction itself") })
            {
                var item = new PortItem(FitGear());
                item.Models.Add(new RaceModelEntry { SourcePath = model });
                var outcome = MaterialFitJobs.Run(FitRequest(item, model), new[] { stash }, new[] { loose }, CancellationToken.None,
                    new[] { (IReadOnlyList<string>)merged });
                var place = merged.Length > 2 ? $"from {route}, beside another P1_Default" : $"from {route}";
                Require(outcome is { Problem: null, Fit.Materials.Count: 3 },
                    $"maps in folders of their own: the model's three materials are fitted, {place} ({outcome.Problem ?? $"{outcome.Fit?.Materials.Count} materials"})");
                if (outcome.Fit is not { Materials.Count: 3 } fit)
                    continue;
                TextureSlot Slot(MaterialSetup material, TextureType type) => material.Textures.Single(t => t.Type == type);

                var first = fit.Materials[0];
                Require(Slot(first, TextureType.Normal) is { UseAlphaOverlay: true } normal && normal.AlphaSourcePath == p1Opacity && first.Translucent,
                    $"maps in folders of their own: P1 takes its own opacity map into the normal and is Translucent, {place} ({Slot(first, TextureType.Normal).AlphaSourcePath})");
                Require(Slot(first, TextureType.Mask) is { UseMadeMask: true } mask && mask.SourcePath == p1Rough && mask.MetallicSourcePath == p1Metal
                        && mask.OcclusionSourcePath == p1Ao,
                    $"maps in folders of their own: P1's mask is made from its roughness, metallic and occlusion, {place} ({Slot(first, TextureType.Mask).SourcePath})");
                var second = fit.Materials[1];
                Require(Slot(second, TextureType.Normal) is { UseAlphaOverlay: true } secondNormal && secondNormal.AlphaSourcePath == p2Opacity && second.Translucent,
                    $"maps in folders of their own: P2 takes its own opacity, not P1's, and stays Translucent as gear starts, {place} ({Slot(second, TextureType.Normal).AlphaSourcePath})");
                Require(Slot(fit.Materials[2], TextureType.Normal) is { UseAlphaOverlay: false },
                    $"maps in folders of their own: P3 has no opacity map, and its alpha diffuse isn't one, {place} ({Slot(fit.Materials[2], TextureType.Normal).AlphaSourcePath})");
            }
    }

    /// <summary>
    /// Of the maps a stash material uses, the fit takes its own: a set file beside its diffuse first, then of the files
    /// elsewhere the one named like its diffuse, the one nearest it, the one fewest other materials use. A prefab named
    /// like one of its materials lists the other material's maps under that name too.
    /// </summary>
    private static void FitTakesTheMaterialsOwnMaps(string root)
    {
        var stash = Path.GetFullPath(Path.Combine(root, "fit-own-maps"));
        if (Directory.Exists(stash))
            Directory.Delete(stash, true);
        string Model(string extraction, string relative, params string[] materials)
        {
            var path = Path.Combine(stash, extraction, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, ModCheckFixtures.Mdl(materials));
            return path;
        }
        IReadOnlyList<MaterialSetup> Fit(string model)
        {
            var item = new PortItem(FitGear());
            item.Models.Add(new RaceModelEntry { SourcePath = model });
            return MaterialFitJobs.Run(FitRequest(item, model), new[] { stash }, Array.Empty<string>(), CancellationToken.None).Fit?.Materials
                ?? Array.Empty<MaterialSetup>();
        }
        static string Alpha(IReadOnlyList<MaterialSetup> fit, int index)
            => fit.Count <= index ? "no material"
             : fit[index].Textures.Single(t => t.Type == TextureType.Normal) is { UseAlphaOverlay: true } normal ? normal.AlphaSourcePath : "none";
        StashManifest Unity() => new() { Source = @"C:\p\Outfit.unitypackage", SourceKind = "unity", ExtractedUtc = DateTime.UtcNow };

        // Skirt.prefab holds the materials Skirt and Belt, so Belt's maps are listed under Skirt too.
        foreach (var beside in new[] { false, true })
        {
            var folder = Path.Combine(stash, beside ? "PrefabBeside" : "Prefab");
            var manifest = Unity();
            string Place(string kind, string file) => beside ? $"Textures/{file}" : $"Texture/{kind}/{file}";
            StashMap(manifest, folder, Place("BaseColor", "Skirt_BaseColor.png"), TexturePurpose.Diffuse, 200, "Skirt");
            StashMap(manifest, folder, Place("Normal", "Skirt_Normal.png"), TexturePurpose.Normal, 128, "Skirt");
            var skirtOpacity = StashMap(manifest, folder, Place("Opacity", "Skirt_Opacity.png"), TexturePurpose.Other, 70, "Skirt");
            StashMap(manifest, folder, Place("BaseColor", "Belt_BaseColor.png"), TexturePurpose.Diffuse, 200, "Belt", "Skirt");
            StashMap(manifest, folder, Place("Normal", "Belt_Normal.png"), TexturePurpose.Normal, 128, "Belt", "Skirt");
            var beltOpacity = StashMap(manifest, folder, Place("Opacity", "Belt_Opacity.png"), TexturePurpose.Other, 255, "Belt", "Skirt");
            foreach (var name in new[] { "Skirt", "Belt" })
                manifest.Materials.Add(StashMaterialOf(name, (TexturePurpose.Diffuse, Place("BaseColor", $"{name}_BaseColor.png")),
                    (TexturePurpose.Normal, Place("Normal", $"{name}_Normal.png"))));
            manifest.Write(folder);
            var fit = Fit(Model(Path.GetFileName(folder), "Model/Outfit.mdl", "/Skirt.mtrl", "/Belt.mtrl"));
            var layout = beside ? "every map beside the diffuses" : "maps in folders of their own";
            Require(Alpha(fit, 0) == skirtOpacity && Alpha(fit, 1) == beltOpacity,
                $"own maps: a prefab named like its material leaves each material its own opacity, {layout} ({Alpha(fit, 0)}, {Alpha(fit, 1)})");
        }

        // A lilToon dissolve mask (Noise_Alpha) the material also uses: the opacity beside the diffuse is the set's. Cape has only
        // an alpha map elsewhere, and takes it.
        {
            var folder = Path.Combine(stash, "Dissolve");
            var manifest = Unity();
            StashMap(manifest, folder, "Textures/Skirt_BaseColor.png", TexturePurpose.Diffuse, 200, "Skirt");
            StashMap(manifest, folder, "Textures/Skirt_Normal.png", TexturePurpose.Normal, 128, "Skirt");
            var skirtOpacity = StashMap(manifest, folder, "Textures/Skirt_Opacity.png", TexturePurpose.Other, 70);
            StashMap(manifest, folder, "Noise/Noise_Alpha.png", TexturePurpose.Other, 255, "Skirt");
            StashMap(manifest, folder, "Textures/Cape_BaseColor.png", TexturePurpose.Diffuse, 200, "Cape");
            StashMap(manifest, folder, "Textures/Cape_Normal.png", TexturePurpose.Normal, 128, "Cape");
            var capeAlpha = StashMap(manifest, folder, "Alpha/Cape_Alpha.png", TexturePurpose.Other, 70, "Cape");
            foreach (var name in new[] { "Skirt", "Cape" })
                manifest.Materials.Add(StashMaterialOf(name, (TexturePurpose.Diffuse, $"Textures/{name}_BaseColor.png"), (TexturePurpose.Normal, $"Textures/{name}_Normal.png")));
            manifest.Write(folder);
            var fit = Fit(Model("Dissolve", "Model/Outfit.mdl", "/Skirt.mtrl", "/Cape.mtrl"));
            Require(Alpha(fit, 0) == skirtOpacity,
                $"own maps: the opacity beside the diffuse beats an alpha-worded map the material uses elsewhere ({Alpha(fit, 0)})");
            Require(Alpha(fit, 1) == capeAlpha, $"own maps: an alpha map elsewhere is taken where none is beside the diffuse ({Alpha(fit, 1)})");
        }

        // Two bases of one outfit, each with a Top material and its maps in folders of their own.
        {
            var folder = Path.Combine(stash, "Bases");
            var manifest = Unity();
            var opacities = new Dictionary<string, string>();
            foreach (var (bodyBase, grey) in new[] { ("BaseA", (byte)70), ("BaseB", (byte)255) })
            {
                StashMap(manifest, folder, $"{bodyBase}/Texture/BaseColor/Top_Default.png", TexturePurpose.Diffuse, 200, "Top");
                StashMap(manifest, folder, $"{bodyBase}/Texture/Normal/Top_Normal.png", TexturePurpose.Normal, 128, "Top");
                opacities[bodyBase] = StashMap(manifest, folder, $"{bodyBase}/Texture/Opacity/Top_Opacity.png", TexturePurpose.Other, grey, "Top");
                manifest.Materials.Add(StashMaterialOf("Top", (TexturePurpose.Diffuse, $"{bodyBase}/Texture/BaseColor/Top_Default.png"),
                    (TexturePurpose.Normal, $"{bodyBase}/Texture/Normal/Top_Normal.png")));
            }
            manifest.Write(folder);
            foreach (var bodyBase in opacities.Keys)
            {
                var fit = Fit(Model("Bases", $"{bodyBase}/Top.mdl", "/Top.mtrl"));
                Require(Alpha(fit, 0) == opacities[bodyBase], $"own maps: a model of {bodyBase} takes its own base's opacity ({Alpha(fit, 0)})");
            }
        }
    }

    /// <summary>An 8x8 grey PNG at <paramref name="relative"/> in <paramref name="folder"/>, listed in <paramref name="manifest"/>; returns its full path.</summary>
    private static string StashMap(StashManifest manifest, string folder, string relative, TexturePurpose purpose, byte grey, params string[] groups)
    {
        manifest.Entries.Add(new StashEntry { Path = relative, Kind = StashKind.Texture, Purpose = purpose, Groups = groups.ToList() });
        var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8, new SixLabors.ImageSharp.PixelFormats.Rgba32(grey, grey, grey, 255));
        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);
        return path;
    }

    private static StashMaterial StashMaterialOf(string name, params (TexturePurpose Purpose, string Path)[] textures)
        => new() { Name = name, Textures = textures.ToDictionary(t => t.Purpose, t => t.Path) };

    private static FinishedFit? NextFit(MaterialFitJobs jobs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (jobs.TakeFinished(out var done))
                return done;
            Thread.Sleep(5);
        }
        return null;
    }

    /// <summary>One fit per item: asked again, the earlier one is cancelled and never comes back. Another item's runs beside it.</summary>
    private static void LaterFitReplacesTheEarlierOne()
    {
        var jobs = new MaterialFitJobs();
        Require(!jobs.TakeFinished(out _), "nothing comes back while no fit runs");
        var top = new PortItem(FitGear());
        var hair = new PortItem(new FeatureSubject(SubjectKind.Hair, RaceInfo.BaseFor(PlayerGender.Female), 5));
        var found = new MaterialFitOutcome(Fitted(1, 0), null, null);
        using var earlierStarted = new ManualResetEventSlim();
        using var earlierStopped = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        jobs.Start(FitRequest(top, "first.mdl"), cancel =>
        {
            earlierStarted.Set();
            while (!cancel.IsCancellationRequested)
                Thread.Sleep(5);
            earlierStopped.Set();
            cancel.ThrowIfCancellationRequested();
            return found;
        });
        // Once it runs: one cancelled before it started would just never run.
        Require(earlierStarted.Wait(TimeSpan.FromSeconds(10)), "a fit runs off the render thread");
        var second = FitRequest(top, "second.mdl");
        jobs.Start(second, _ =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return found;
        });
        var other = FitRequest(hair, "hair.mdl");
        jobs.Start(other, _ => found);

        Require(NextFit(jobs) is { Outcome: not null } first && first.Request == other, "another item's fit runs beside it and comes back");
        Require(earlierStopped.Wait(TimeSpan.FromSeconds(10)), "asking again for the same item cancels the earlier fit");
        release.Set();
        Require(NextFit(jobs) is { } later && later.Request == second && later.Outcome == found, "the later one comes back");
        Require(!jobs.TakeFinished(out _), "the earlier one never does");

        var failing = FitRequest(top, "broken.mdl");
        jobs.Start(failing, _ => throw new InvalidDataException("bad"));
        Require(NextFit(jobs) is { Outcome: null, Error: InvalidDataException } failed && failed.Request == failing, "a fit that throws comes back with what it threw");
    }

    /// <summary>The fit looks in the folders the stash lists: the importer's output folder and the cache's package-imports.</summary>
    private static void FitLooksInTheStashFolders()
    {
        const string cache = @"C:\Cache\InstantEdit", temp = @"C:\Temp\";
        const string imports = @"C:\Cache\InstantEdit\package-imports";
        Require(PackageImportPaths.StashRoots("", cache, temp).SequenceEqual(new[] { imports }), "without a picked output folder, the cache's package-imports");
        Require(PackageImportPaths.StashRoots(@"D:\Extracted", cache, temp).SequenceEqual(new[] { @"D:\Extracted", imports }),
            "a picked output folder, and package-imports, where Blender saves");
        Require(PackageImportPaths.StashRoots(imports + @"\", cache, temp).Count == 1, "package-imports picked by hand is listed once");
        Require(PackageImportPaths.StashRoots("", null, temp).SequenceEqual(new[] { @"C:\Temp\InstantEdit\package-imports" }),
            "without a cache, the folder the import window falls back to");
    }

    /// <summary>
    /// A minimal Collada 1.4.1 document, as a Second Life viewer exports one: material N ("MaterialN-material")
    /// takes the image <paramref name="images"/>[N] as its diffuse, through an effect's sampler and surface.
    /// </summary>
    private static string Dae(params string[] images) => DaeOf(images.Select(i => (i, Array.Empty<(float, float, float, float)>())).ToArray());

    /// <summary>The same, with a mesh of squares on the UV map (as <see cref="PainterScenarios.UvSquaresModel"/> takes them) for each material that has some.</summary>
    private static string DaeOf(params (string Image, (float U0, float V0, float U1, float V1)[] Squares)[] pieces)
    {
        static string Number(float value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var images = pieces.Select(p => p.Image).ToArray();
        // Collada's V runs up, the game's down.
        var geometries = string.Concat(pieces.Select((p, m) => (p.Squares, Index: m)).Where(p => p.Squares.Length > 0).Select(p =>
        {
            var uvs = p.Squares.SelectMany(s => new[] { (s.U0, s.V0), (s.U1, s.V0), (s.U1, s.V1), (s.U0, s.V1) }).ToList();
            var corners = Enumerable.Range(0, p.Squares.Length).SelectMany(s => new[] { 0, 1, 2, 0, 2, 3 }.Select(c => s * 4 + c)).ToList();
            return $"<geometry id=\"prim{p.Index}-mesh\"><mesh><source id=\"prim{p.Index}-map0\"><float_array id=\"prim{p.Index}-map0-array\" count=\"{uvs.Count * 2}\">" +
                   string.Join(' ', uvs.Select(uv => $"{Number(uv.Item1)} {Number(1f - uv.Item2)}")) + "</float_array>" +
                   $"<technique_common><accessor source=\"#prim{p.Index}-map0-array\" count=\"{uvs.Count}\" stride=\"2\"/></technique_common></source>" +
                   $"<polylist count=\"{corners.Count / 3}\" material=\"Material{p.Index}-material\"><input offset=\"0\" semantic=\"VERTEX\" source=\"#prim{p.Index}-vertices\"/>" +
                   $"<input offset=\"0\" semantic=\"TEXCOORD\" source=\"#prim{p.Index}-map0\" set=\"0\"/><vcount>{string.Join(' ', corners.Where((_, i) => i % 3 == 0).Select(_ => 3))}</vcount>" +
                   $"<p>{string.Join(' ', corners)}</p></polylist></mesh></geometry>";
        }));
        if (geometries.Length == 0)
            geometries = "<geometry id=\"prim0-mesh\"><mesh/></geometry>";
        static string Id(string file) => Path.GetFileNameWithoutExtension(file) + "_tga";
        var library = string.Concat(images.Select(f => $"<image id=\"{Id(f)}\" name=\"{Id(f)}\" height=\"0\" width=\"0\"><init_from>{f}</init_from></image>"));
        var effects = string.Concat(images.Select((f, i) =>
            $"<effect id=\"Material{i}-fx\"><profile_COMMON>" +
            $"<newparam sid=\"{Id(f)}-surface\"><surface type=\"2D\"><init_from>{Id(f)}</init_from></surface></newparam>" +
            $"<newparam sid=\"{Id(f)}-sampler\"><sampler2D><source>{Id(f)}-surface</source></sampler2D></newparam>" +
            $"<technique sid=\"common\"><phong><diffuse><texture texture=\"{Id(f)}-sampler\" texcoord=\"{Id(f)}\"/></diffuse></phong></technique>" +
            "</profile_COMMON></effect>"));
        var materials = string.Concat(images.Select((_, i) => $"<material id=\"Material{i}-material\"><instance_effect url=\"#Material{i}-fx\"/></material>"));
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<COLLADA xmlns=\"http://www.collada.org/2005/11/COLLADASchema\" version=\"1.4.1\">" +
               "<asset><up_axis>Z_UP</up_axis></asset>" +
               $"<library_images>{library}</library_images>" +
               $"<library_geometries>{geometries}</library_geometries>" +
               $"<library_effects>{effects}</library_effects><library_materials>{materials}</library_materials></COLLADA>";
    }

    /// <summary>
    /// A Second Life rip: a model, Collada files and textures with GUID names. Each .dae names its materials' diffuses, so
    /// the scan marks them as diffuses and lists the materials, and the model's materials of those names find them. A .dae
    /// whose diffuse is missing (read first here, as in a rip with a .dae for another body) leaves the name to the next.
    /// </summary>
    private static void ColladaDiffusesAreFound(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "collada-stash"));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        const string first = "9a38667e-9b73-42b8-9cbf-201f8d8e8acf.tga", second = "723eac1d-056f-476a-819f-9914a80be142.tga";
        File.WriteAllBytes(Path.Combine(folder, first), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, second), new byte[] { 2 });
        File.WriteAllText(Path.Combine(folder, "shirt alt.dae"), Dae("981844e2-7b2c-4b34-a791-58d9d7c02cbb.tga", "f2e1c10a-c308-42fc-ba47-ebebda8f8e08.tga"));
        File.WriteAllText(Path.Combine(folder, "shirt.dae"), Dae(first, second, "4989f2b6-9325-4466-b74c-6b17c394a6dd.tga"));
        File.WriteAllText(Path.Combine(folder, "shirt broken.dae"), "<COLLADA><library_materials>");
        var model = Path.Combine(folder, "model.mdl");
        File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/Material0-material.mtrl", "/Material1-material.mtrl"]));

        var manifest = StashManifest.Scan(folder);
        var purposes = manifest.Entries.Where(e => e.Kind == StashKind.Texture).Select(e => $"{e.Path}={e.Purpose}").ToList();
        Require(purposes.Count == 2 && manifest.Entries.Where(e => e.Kind == StashKind.Texture).All(e => e.Purpose == TexturePurpose.Diffuse),
            $"the textures a .dae names as diffuses are diffuses ({string.Join(", ", purposes)})");
        var listed = manifest.Materials.Select(m => $"{m.Name}={string.Join("+", m.Textures.Select(t => $"{t.Key}:{t.Value}"))}").ToList();
        Require(listed.SequenceEqual(new[] { $"Material0-material=Diffuse:{first}", $"Material1-material=Diffuse:{second}" }),
            $"each material with a diffuse on disk is listed, the first .dae's missing ones and the missing third left out ({string.Join(", ", listed)})");

        var lookup = ModelTextureLookup.Open(model, Array.Empty<string>(), new[] { folder });
        var material0 = lookup.Find("/Material0-material.mtrl");
        var material1 = lookup.Find("/Material1-material.mtrl");
        Require(material0.Textures.GetValueOrDefault(TexturePurpose.Diffuse) == Path.Combine(folder, first)
                && material0.Diffuses.SequenceEqual(new[] { Path.Combine(folder, first) }),
            $"the model's first material finds its own diffuse ({string.Join(", ", material0.Diffuses.Select(Path.GetFileName))})");
        Require(material1.Textures.GetValueOrDefault(TexturePurpose.Diffuse) == Path.Combine(folder, second)
                && material1.Diffuses.SequenceEqual(new[] { Path.Combine(folder, second) }),
            $"and the second its own ({string.Join(", ", material1.Diffuses.Select(Path.GetFileName))})");
    }

    /// <summary>A .dae nested deeper than any Collada file is (it would overflow the stack to read) adds nothing; the one beside it still counts.</summary>
    private static void DeepColladaIsLeftOut(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "collada-deep"));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        const string good = "2531564c-35d3-4f07-a3f1-0fe9d5a11928.tga", deep = "20e2841a-e9d1-4a73-ac81-1288063d8eb6.tga";
        File.WriteAllBytes(Path.Combine(folder, good), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, deep), new byte[] { 2 });
        File.WriteAllText(Path.Combine(folder, "good.dae"), Dae(good));
        // Read first, it would take the material's name.
        File.WriteAllText(Path.Combine(folder, "deep.dae"), Dae(deep).Replace($"<init_from>{deep}</init_from>",
            $"<init_from>{string.Concat(Enumerable.Repeat("<a>", 1000))}{deep}{string.Concat(Enumerable.Repeat("</a>", 1000))}</init_from>"));

        var manifest = StashManifest.Scan(folder);
        var listed = manifest.Materials.Select(m => $"{m.Name}={m.Textures.GetValueOrDefault(TexturePurpose.Diffuse)}").ToList();
        Require(listed.SequenceEqual(new[] { $"Material0-material={good}" }), $"the deep .dae lists nothing, the other its material ({string.Join(", ", listed)})");
        Require(manifest.Entries.Single(e => e.Path == deep).Purpose != TexturePurpose.Diffuse, "and makes no diffuse");
    }

    /// <summary>
    /// Second Life materials are all named Material0-material and so on: a folder of rips, each in a folder of its own, lists
    /// each folder's materials, and each model finds the diffuse beside it.
    /// </summary>
    private static void ColladaMaterialsStayInTheirFolder(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "collada-rips"));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        string Rip(string name, string texture)
        {
            var rip = Path.Combine(folder, name);
            Directory.CreateDirectory(rip);
            File.WriteAllBytes(Path.Combine(rip, texture), new byte[] { 1 });
            File.WriteAllText(Path.Combine(rip, name + ".dae"), Dae(texture));
            var model = Path.Combine(rip, "model.mdl");
            File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/Material0-material.mtrl"]));
            return model;
        }
        const string pantsTexture = "0ac038a7-0471-4513-817b-f46b2b0b0643.tga", shirtTexture = "e416802f-17fc-46e8-b01f-77825a49dea3.tga";
        var pants = Rip("pants", pantsTexture);
        var shirt = Rip("shirt", shirtTexture);

        var listed = StashManifest.Scan(folder).Materials.Select(m => $"{m.Name}={m.Textures.GetValueOrDefault(TexturePurpose.Diffuse)}").ToList();
        Require(listed.SequenceEqual(new[] { $"Material0-material=pants/{pantsTexture}", $"Material0-material=shirt/{shirtTexture}" }),
            $"each folder lists its own materials ({string.Join(", ", listed)})");
        string? DiffuseOf(string model)
            => ModelTextureLookup.Open(model, Array.Empty<string>(), new[] { folder }).TexturesFor("/Material0-material.mtrl").GetValueOrDefault(TexturePurpose.Diffuse);
        Require(DiffuseOf(shirt) == Path.Combine(folder, "shirt", shirtTexture) && DiffuseOf(pants) == Path.Combine(folder, "pants", pantsTexture),
            $"each model finds the diffuse in its own folder ({Path.GetFileName(DiffuseOf(shirt))}, {Path.GetFileName(DiffuseOf(pants))})");
    }

    /// <summary>
    /// One texture set in several looks, a folder each, all named alike beside the model's folder: the name says nothing the other
    /// sets don't, and the material still takes a set, the plain look before the others. One beside the model comes before that.
    /// </summary>
    private static void ALookPerFolderFindsItsTextures(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "look-folders"));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        void Set(string look)
        {
            Directory.CreateDirectory(Path.Combine(folder, look));
            foreach (var file in new[] { "top_norm.tex", "top_mask.tex", "top_id.tex" })
                File.WriteAllBytes(Path.Combine(folder, look, file), new byte[] { file == "top_mask.tex" ? (byte)1 : (byte)look[0] });
        }
        foreach (var look in new[] { "Light", "Original", "Worn" })
            Set(look);
        Directory.CreateDirectory(Path.Combine(folder, "Suit"));
        var model = Path.Combine(folder, "Suit", "model.mdl");
        File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/top.mtrl", "/belt.mtrl"]));

        string Found(string material)
        {
            var textures = ModelTextureLookup.Open(model, Array.Empty<string>(), new[] { folder }).TexturesFor(material);
            return string.Join(", ", textures.OrderBy(t => t.Key).Select(t => $"{t.Key}={Path.GetRelativePath(folder, t.Value).Replace('\\', '/')}"));
        }
        Require(Found("/top.mtrl") == "Normal=Original/top_norm.tex, Mask=Original/top_mask.tex", $"a set in several looks gives the plain one ({Found("/top.mtrl")})");
        Require(Found("/belt.mtrl") == "", $"a material of another name takes none of them ({Found("/belt.mtrl")})");

        // Each look fits as well as the plain one: the slots take them all, the plain one first.
        string Fitted()
        {
            var lookup = ModelTextureLookup.Open(model, Array.Empty<string>(), new[] { folder });
            var material = MaterialFit.Fit(new[] { "/top.mtrl" }, lookup.Find, FitGear(), RaceInfo.BaseFor(PlayerGender.Female), otherPreset: null).Materials.Single();
            return string.Join("; ", material.Textures.OrderBy(t => t.Type).Select(t => $"{t.Type}="
                + string.Join(", ", (t.UseVariants ? t.VariantPaths : [t.SourcePath]).Select(p => p.Length == 0 ? "" : Path.GetFileName(Path.GetDirectoryName(p))))));
        }
        Require(Fitted() == "Normal=Original, Light, Worn; Mask=Original; Index=Original, Light, Worn",
            $"slots with a file in each look take them as variants, one whose files are all the same takes the plain one ({Fitted()})");
        Set("Suit");
        Require(Fitted() == "Normal=Suit; Mask=Suit; Index=Suit", $"a set beside the model fits better than the others, so it is alone ({Fitted()})");
        Require(Found("/top.mtrl") == "Normal=Suit/top_norm.tex, Mask=Suit/top_mask.tex", $"the look beside the model comes first ({Found("/top.mtrl")})");
    }
    /// <summary>
    /// Two rips' .dae files side by side in one folder, both naming their first material Material0-material, the
    /// one read first a rip of another piece. A model built from the second finds its own diffuses: with every
    /// texture beside the .dae files, from the .dae that names most of the model's materials; with the textures
    /// sorted into a folder per piece, the .dae files left above them, from the folder the model is in.
    /// </summary>
    private static void ColladaRipsShareAFolder(string root)
    {
        const string topFirst = "46b65fae-b6fd-4d62-9fe7-02a56362e23d.tga", topSecond = "260d225c-9dfc-4dcc-9c61-34ae11445252.tga";
        const string bottomFirst = "56acf653-d8f1-4aa2-bd68-963a56147a88.tga", bottomSecond = "4e6f0f8e-7186-4c15-b267-9c65f844f903.tga";
        string Rips(string name, bool sorted, params string[] bottom)
        {
            var folder = Path.GetFullPath(Path.Combine(root, name));
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(Path.Combine(folder, "top"));
            Directory.CreateDirectory(Path.Combine(folder, "bottom"));
            File.WriteAllText(Path.Combine(folder, "bottom.dae"), Dae(bottom));
            File.WriteAllText(Path.Combine(folder, "top.dae"), Dae(topFirst, topSecond));
            foreach (var texture in new[] { topFirst, topSecond })
                File.WriteAllBytes(Path.Combine(folder, sorted ? "top" : "", texture), new byte[] { 1 });
            foreach (var texture in bottom)
                File.WriteAllBytes(Path.Combine(folder, sorted ? "bottom" : "", texture), new byte[] { 2 });
            File.WriteAllBytes(Path.Combine(folder, "top", "model.mdl"), ModCheckFixtures.Mdl(["/Material0-material.mtrl", "/Material1-material.mtrl"]));
            return folder;
        }
        string Found(string folder, string material)
            => Path.GetRelativePath(folder, ModelTextureLookup.Open(Path.Combine(folder, "top", "model.mdl"), Array.Empty<string>(), new[] { folder })
                                                            .TexturesFor($"/{material}.mtrl").GetValueOrDefault(TexturePurpose.Diffuse) ?? folder);

        var flat = Rips("collada-shared-flat", false, bottomFirst);
        var listed = StashManifest.Scan(flat).Materials.Select(m => $"{m.Name}={m.Textures.GetValueOrDefault(TexturePurpose.Diffuse)}").ToList();
        Require(listed.Contains($"Material0-material={bottomFirst}") && listed.Contains($"Material0-material={topFirst}"),
            $"each .dae of the folder lists its own Material0-material ({string.Join(", ", listed)})");
        Require(Found(flat, "Material0-material") == topFirst && Found(flat, "Material1-material") == topSecond,
            $"side by side, the model takes the .dae that names both its materials ({Found(flat, "Material0-material")}, {Found(flat, "Material1-material")})");

        var sorted = Rips("collada-shared-sorted", true, bottomFirst, bottomSecond);
        Require(Found(sorted, "Material0-material") == Path.Combine("top", topFirst) && Found(sorted, "Material1-material") == Path.Combine("top", topSecond),
            $"sorted into folders, the model takes the diffuses beside it ({Found(sorted, "Material0-material")}, {Found(sorted, "Material1-material")})");
    }

    /// <summary>
    /// Pieces of an outfit side by side, each .dae naming its materials alike, and models made from them: a mesh keeps the UVs of
    /// the piece it came from, whatever it was fitted to, so each material takes that piece's texture. Read first, the coat would take every name.
    /// </summary>
    private static void ColladaPiecesAreToldApartByUvs(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "collada-uvs"));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        const string coat = "ae1b7e64-3a4e-4b86-9d5e-0b6a2f6a7c11.tga", lining = "5d0c3b52-91f7-4f0c-8a35-6e2a7f1db0e4.tga", button = "c2f4a7d8-6b0e-4d1f-b7a9-3f5e8c9d1a26.tga";
        const string skirt = "7f3a9c1e-2d58-4e6b-a0f4-9b8c7d6e5f32.tga", missing = "18e6d5c4-b3a2-4f91-8e7d-6c5b4a392817.tga", buckle = "e90d8c7b-6a5f-4e3d-92c1-b0af9e8d7c43.tga";
        foreach (var texture in new[] { coat, lining, button, skirt, buckle })
            File.WriteAllBytes(Path.Combine(folder, texture), new byte[] { 1 });

        var trim = Squares(9, 1);   // one box laid out alike in both
        File.WriteAllText(Path.Combine(folder, "a coat.dae"), DaeOf((coat, Squares(1, 40)), (lining, Squares(2, 40)), (button, trim), (lining, Squares(3, 40)),
            (coat, Squares(10, 40)), (button, Squares(10, 40))));
        File.WriteAllText(Path.Combine(folder, "b skirt.dae"), DaeOf((skirt, Squares(4, 40)), (missing, Squares(5, 40)), (buckle, trim)));

        string Found(string model, string material)
            => Path.GetFileName(ModelTextureLookup.Open(Path.Combine(folder, model), Array.Empty<string>(), new[] { folder })
                                                  .TexturesFor($"/{material}.mtrl").GetValueOrDefault(TexturePurpose.Diffuse)) ?? "none";
        void Model(string name, params (string Material, (float U0, float V0, float U1, float V1)[] Squares)[] meshes)
            => File.WriteAllBytes(Path.Combine(folder, name), PainterScenarios.UvSquaresModel(
                meshes.SelectMany(m => m.Squares.Select(s => ($"/{m.Material}.mtrl", s.U0, s.V0, s.U1, s.V1))).ToArray()));

        Model("model.mdl", ("Material0-material", Squares(4, 40)), ("Material1-material", Squares(5, 40)), ("Material2-material", trim),
            ("mt_c0201b0001_bibo", Squares(6, 40)));
        Require(Found("model.mdl", "Material0-material") == skirt, $"a mesh takes the texture of the piece its UVs are from ({Found("model.mdl", "Material0-material")})");
        Require(Found("model.mdl", "Material1-material") == "none",
            $"one from a piece whose texture isn't on disk takes no other piece's ({Found("model.mdl", "Material1-material")})");
        Require(Found("model.mdl", "Material2-material") == buckle,
            $"a trim laid out alike in both is the piece's that the rest of the model is from ({Found("model.mdl", "Material2-material")})");
        Require(Found("model.mdl", "mt_c0201b0001_bibo") == "none", "a body part takes no piece's texture");

        // Parts deleted, and both pieces in one model: Blender numbers the second's material.
        Model("outfit.mdl", ("Material0-material", Squares(4, 40)[..12]), ("Material0-material.001", Squares(1, 40)[..25]));
        Require(Found("outfit.mdl", "Material0-material") == skirt && Found("outfit.mdl", "Material0-material.001") == coat,
            $"with both pieces in one model, each mesh takes its own ({Found("outfit.mdl", "Material0-material")}, {Found("outfit.mdl", "Material0-material.001")})");

        Model("renamed.mdl", ("Hem", Squares(4, 40)), (Path.GetFileNameWithoutExtension(lining), Squares(7, 40)), ("Other", Squares(8, 40)), ("Dot", trim), ("Twin", Squares(10, 40)));
        Require(Found("renamed.mdl", "Hem") == skirt, $"a renamed material still finds its piece's texture ({Found("renamed.mdl", "Hem")})");
        Require(Found("renamed.mdl", Path.GetFileNameWithoutExtension(lining)) == lining, "a material named as a texture's file takes that file");
        Require(Found("renamed.mdl", "Other") == "none" && Found("renamed.mdl", "Dot") == "none", "one laid out like nothing here finds nothing, nor does a small trim");
        Require(Found("renamed.mdl", "Twin") == "none", $"one laid out as two materials with different textures finds neither ({Found("renamed.mdl", "Twin")})");

        // Unwrapped anew, the UVs say nothing: the file name does, then the first .dae.
        Model("b skirt.mdl", ("Material0-material", Squares(7, 40)));
        Model("unwrapped.mdl", ("Material0-material", Squares(7, 40)));
        Require(Found("b skirt.mdl", "Material0-material") == skirt && Found("unwrapped.mdl", "Material0-material") == coat,
            $"where the UVs don't tell, the .dae of the model's file name does ({Found("b skirt.mdl", "Material0-material")}, {Found("unwrapped.mdl", "Material0-material")})");
    }

    /// <summary>Squares strewn over the UV map, the same ones for the same <paramref name="seed"/> and hardly a corner shared with another's.</summary>
    private static (float U0, float V0, float U1, float V1)[] Squares(int seed, int count)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(_ =>
        {
            float u = random.Next(1, 1900) / 2048f, v = random.Next(1, 1900) / 2048f, size = random.Next(20, 120) / 2048f;
            return (u, v, u + size, v + size);
        }).ToArray();
    }

    /// <summary>
    /// A .dae's UV points by material: V flipped to the game's, equal at either precision, a mesh's own symbol resolved to the material
    /// its scene binds, indices of several inputs and coordinates of three read; and none from a file that isn't whole.
    /// </summary>
    private static void ColladaUvPointsAreRead(string root)
    {
        var folder = Path.GetFullPath(Path.Combine(root, "collada-points"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "bound.dae");
        File.WriteAllText(file,
            "<COLLADA xmlns=\"http://www.collada.org/2005/11/COLLADASchema\" version=\"1.4.1\"><library_geometries><geometry id=\"g\"><mesh>" +
            "<source id=\"uv\"><float_array id=\"uva\" count=\"9\">0.25 0.25 0\n0.5 0.25 0\t3.1 -0.7 0</float_array><technique_common><accessor source=\"#uva\" count=\"3\" stride=\"3\"/></technique_common></source>" +
            "<triangles count=\"1\" material=\"cloth\"><input offset=\"0\" semantic=\"VERTEX\" source=\"#v\"/><input offset=\"1\" semantic=\"TEXCOORD\" source=\"#uv\"/><p>7 0 8 1 9 2</p></triangles>" +
            "</mesh></geometry></library_geometries><library_visual_scenes><visual_scene><node><instance_geometry url=\"#g\"><bind_material><technique_common>" +
            "<instance_material symbol=\"cloth\" target=\"#Fabric\"/></technique_common></bind_material></instance_geometry></node></visual_scene></library_visual_scenes></COLLADA>");
        var points = ColladaFile.UvPoints(file);
        uint Point(float u, float v) => ColladaFile.UvPoint(new System.Numerics.Vector2(u, v))!.Value;
        Require(points.Keys.SequenceEqual(new[] { "Fabric" }) && points["Fabric"].SetEquals(new[] { Point(0.25f, 0.75f), Point(0.5f, 0.75f), Point(3.1f, 1.7f) }),
            $"the points belong to the material the scene binds, V flipped ({string.Join(", ", points.Select(p => $"{p.Key}: {p.Value.Count}"))})");
        Require(Point((float)(Half)3.1f, -0f) == Point(3.1f, 0f), "a half float and a float are the same point, and so are both zeros");
        Require(ColladaFile.UvPoint(new System.Numerics.Vector2(float.NaN, 0)) == null && ColladaFile.UvPoint(new System.Numerics.Vector2(1e6f, 0)) == null, "a coordinate no half float holds is no point");
        File.WriteAllText(file, File.ReadAllText(file)[..400]);
        Require(ColladaFile.UvPoints(file).Count == 0 && ColladaFile.UvPoints(Path.Combine(folder, "gone.dae")).Count == 0, "a broken or missing file has none");
    }

    private static ModImcOverride Variant(EquipSlot slot, byte variant, byte vfx = 0)
        => new() { Slot = slot, SetId = 6000, Variant = variant, DecalId = 0, VfxId = vfx, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0 };

    /// <summary>
    /// A gear model's parts tagged with the slot's variant attributes get an IMC group, as the Blender
    /// add-on's Attribute Toggle Group makes: one option per tag, all on, the group over the mod's own entries.
    /// </summary>
    private static void PartTagsMakeAnImcGroup(string root)
    {
        var variants = new List<ModImcOverride> { Variant(EquipSlot.Body, 1), Variant(EquipSlot.Body, 2) };
        var plan = PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000,
            new[] { "atr_tv_c", "atr_tv_a", "atr_nv_b", "atr_top", "atr_tv_k", "atrx_glow" }, variants, forcesMaterial: true, priority: 1);
        var group = plan.Group;
        Require(group is { Imc: { OnlyAttributes: false, Slot: EquipSlot.Body, SetId: 6000 }, Priority: 1, DefaultSettings: 3 } && plan.Problem == null,
            "a body's atr_tv_ tags make an IMC group with every part on, which points the variants at v0001 like the rest of the build");
        Require(group!.Options.Select(o => (o.Name, o.AttributeMask)).SequenceEqual(new[] { ("A", (ushort)1), ("C", (ushort)4) }),
            "one option per tag, named after its suffix and switching that suffix's bit");
        Require(plan.OtherSlotTags.SequenceEqual(new[] { "atr_nv_b" }) && PartToggleGroups.Renamed(EquipSlot.Body, "atr_nv_b") == "atr_tv_b",
            "another slot's tag is reported with the name it needs; the game's own and custom tags are left alone");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, variants, true, 1).Group!.Id == group.Id,
            "the group keeps its id from build to build");

        var mixed = new List<ModImcOverride> { Variant(EquipSlot.Body, 1), Variant(EquipSlot.Body, 2, vfx: 3) };
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, mixed, true, 1) is { Group: null, Problem: not null },
            "variants with different effects get no group when the build points them at v0001: it would undo them");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, variants, true, 1, inOption: true) is { Group: null, Problem: not null } &&
                PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, variants, false, 1, inOption: true).Group?.Imc?.OnlyAttributes == true,
            "an item in an option gets no group when the build points the variants at v0001: the always-on group would do it with the option off; without materials it still gets one");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, mixed, false, 1).Group?.Imc?.OnlyAttributes == true,
            "without materials of its own the group changes only the mask, and every variant keeps the game's entry");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_tv_a" }, null, false, 1) is { Group: null, Problem: not null },
            "an item without an IMC file gets no group, and says why");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, new[] { "atr_top" }, variants, true, 1) is { Group: null, Problem: null },
            "a model without part tags gets no group and no warning");
        Require(PartToggleGroups.Plan("Ring Parts", EquipSlot.RingLeft, 6000, new[] { "atr_rv_b" }, new List<ModImcOverride> { Variant(EquipSlot.RingLeft, 1) }, true, 1).Group != null,
            "a left ring toggles atr_rv_ tags, as both rings do in game");

        var mod = Path.Combine(root, "Part Toggles");
        Directory.CreateDirectory(mod);
        ModMetaWriter.Write(mod, "Part Toggles", new ModCarrier(), new[] { group });
        var written = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!["Groups"]![0]!;
        Require((string?)written["Type"] == "Imc" && (bool?)written["AllVariants"] == true && (bool?)written["OnlyAttributes"] == false
                && (int?)written["Priority"] == 1 && (int?)written["DefaultSettings"] == 3,
            "the group is written as Penumbra's IMC group, over every variant");
        var identifier = written["Identifier"]!;
        Require((int?)identifier["PrimaryId"] == 6000 && (string?)identifier["ObjectType"] == "Equipment" && (string?)identifier["EquipSlot"] == "Body"
                && (string?)identifier["BodySlot"] == "Unknown" && (int?)identifier["Variant"] == 1,
            "its identifier names the item's set and slot");
        Require((int?)written["DefaultEntry"]?["MaterialId"] == 1 && (int?)written["DefaultEntry"]?["AttributeMask"] == 0,
            "its entry points at v0001 and leaves the mask to the options");
        Require((int?)written["Options"]?[1]?["AttributeMask"] == 4 && written["Options"]?[1]?["Files"] == null,
            "its options carry masks and no files");
    }

    /// <summary>
    /// The user's set-up of a Parts group: its name and each part's, which parts start on, or no group at all. Kept
    /// normalised, so the default set-up is none; the group's name is the set-up's or the item's, made unique.
    /// </summary>
    private static void PartSetupShapesTheGroup()
    {
        var variants = new List<ModImcOverride> { Variant(EquipSlot.Body, 1), Variant(EquipSlot.Body, 2) };
        string[] tags = ["atr_tv_c", "atr_tv_a", "atr_nv_b"];
        var setup = new PartToggleSetup
        {
            Name  = "Layers",
            Parts = { ["a"] = new PartSetup { Name = " Jacket " }, ["c"] = new PartSetup { Off = true } },
        };
        var plan = PartToggleGroups.Plan("Layers", EquipSlot.Body, 6000, tags, variants, true, 1, setup: setup);
        Require(plan.Group is { Name: "Layers", DefaultSettings: 1 } group && group.Options.Select(o => (o.Name, o.AttributeMask)).SequenceEqual([("Jacket", (ushort)1), ("C", (ushort)4)]),
            $"part set-up: the parts' names reach the options, and with c off only the first option starts on ({plan.Group?.DefaultSettings})");
        Require(plan is { Kind: PartsProblem.None, LeftOut: false, Name: "Layers" } && plan.Tags.SequenceEqual(['a', 'c']) && plan.OtherSlotTags.SequenceEqual(["atr_nv_b"]),
            "part set-up: the plan lists the slot's letters and the other slot's tags");
        var allOn = PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, variants, true, 1);
        Require(allOn.Group is { DefaultSettings: 3 } && allOn.Group.Options.Select(o => o.Name).SequenceEqual(["A", "C"]) && allOn.Group.Id == plan.Group?.Id,
            "part set-up: without one the parts are their letters, all on, under the same id");

        var leftOut = PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, variants, true, 1, inOption: true, setup: new PartToggleSetup { LeftOut = true });
        Require(leftOut is { Group: null, Problem: null, Kind: PartsProblem.None, LeftOut: true } && leftOut.Tags.SequenceEqual(['a', 'c']),
            "part set-up: a group left out is not made, and that is no problem, also where it could not be made");
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, ["atr_top"], variants, true, 1, setup: new PartToggleSetup { LeftOut = true }) is { LeftOut: false, Tags.Count: 0 },
            "part set-up: a model without the slot's tags has no group to leave out");

        var mixed = new List<ModImcOverride> { Variant(EquipSlot.Body, 1), Variant(EquipSlot.Body, 2, vfx: 3) };
        Require(PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, null, false, 1) is { Kind: PartsProblem.NoImc, Problem: not null }
                && PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, variants, true, 1, inOption: true) is { Kind: PartsProblem.InOption, Problem: not null }
                && PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, tags, mixed, true, 1) is { Kind: PartsProblem.VariantsDiffer, Problem: not null }
                && PartToggleGroups.Plan("Top Parts", EquipSlot.Body, 6000, ["atr_top"], variants, true, 1) is { Kind: PartsProblem.None, Problem: null },
            "part set-up: each problem has its kind beside the report's sentence");

        // The name: the set-up's, else the item's, made unique against the other groups.
        var taken = new HashSet<string>(["layers", "Top Parts"], StringComparer.OrdinalIgnoreCase);
        Require(PartToggleGroups.GroupName(setup, "Top", taken) == "Layers (2)" && PartToggleGroups.GroupName(null, "Top", taken) == "Top Parts (2)"
                && PartToggleGroups.GroupName(new PartToggleSetup { Name = " Coat " }, "Top", taken) == "Coat",
            "part set-up: a name another group has gets a number, whether it is the set-up's or the default");

        // Normalised: defaults collapse, and what means the same reads the same.
        var defaults = new PartToggleSetup { Name = " Top Parts ", Parts = { ["a"] = new PartSetup { Name = "A" }, ["b"] = new PartSetup { Name = " " } } };
        Require(PartToggleSetup.Normalised(defaults, "Top Parts") == null && PartToggleSetup.Normalised(null, "Top Parts") == null,
            "part set-up: the default name, parts named after their letters and all on is no set-up");
        Require(PartToggleSetup.Normalised(new PartToggleSetup { LeftOut = true, Name = "Top Parts" }, "Top Parts") is { LeftOut: true, Name: "", Parts.Count: 0 },
            "part set-up: a group left out stays a set-up");
        var one = new PartToggleSetup { Name = "Layers ", Parts = { ["c"] = new PartSetup { Off = true }, ["a"] = new PartSetup { Name = "Jacket" }, ["b"] = new PartSetup() } };
        var other = new PartToggleSetup { Name = " Layers", Parts = { ["a"] = new PartSetup { Name = " Jacket" }, ["c"] = new PartSetup { Name = "C", Off = true } } };
        string Json(PartToggleSetup? s) => Newtonsoft.Json.JsonConvert.SerializeObject(s);
        Require(Json(PartToggleSetup.Normalised(one, "Top Parts")) == Json(PartToggleSetup.Normalised(other, "Top Parts"))
                && PartToggleSetup.Normalised(one, "Top Parts")!.Parts.Keys.SequenceEqual(["a", "c"]),
            $"part set-up: two set-ups that mean the same read the same ({Json(PartToggleSetup.Normalised(one, "Top Parts"))})");

        // Over a model's items, as a build makes it.
        ItemBuildRequest Item(uint key, string name, PartToggleSetup? parts = null, bool materials = false, string place = PackPlace.Default) => new()
        {
            Option             = place,
            Subject            = new GearSubject(new GameDataService.GameItem { RowId = key, Name = name, ModelId = 6000, Slot = EquipSlot.Body }),
            Models             = [],
            Materials          = materials ? [new MaterialSetup { Name = "mt_c0101e6000_top_a" }] : [],
            ModelMaterialSlots = [],
            NativeRaces        = [],
            ImcOverrides       = variants,
            Parts              = parts,
        };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shared = PartToggleGroups.ForModel(EquipSlot.Body, 6000, [Item(1, "Top"), Item(7, "Dyed Top", setup)], tags, names, 2, _ => false);
        Require(shared.Group is { Name: "Layers", Priority: 2, DefaultSettings: 1, Imc.OnlyAttributes: true } && names.Contains("Layers"),
            "part set-up: two items of one model share the first set-up either has, and the name made is taken");
        Require(PartToggleGroups.ForModel(EquipSlot.Body, 6000, [Item(1, "Top")], tags, names, 2, _ => false).Group?.Name == "Top Parts",
            "part set-up: without a set-up the group is the first item's");
        var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refused = PartToggleGroups.ForModel(EquipSlot.Body, 6000, [Item(1, "Top"), Item(7, "Dyed Top", materials: true, place: "g/o")], tags, none, 2, i => i.Option != PackPlace.Default);
        Require(refused is { Group: null, Kind: PartsProblem.InOption, Name: "Top Parts" } && none.Count == 0,
            "part set-up: an item with materials in an option holds the group back, and no name is taken");
    }

    /// <summary>
    /// A gear race with its own vanilla model (Miqo'te female) can be switched off, so it falls back
    /// to the Midlander female model the port writes (the build's Eqdp entry: BlenderStatusRegression).
    /// </summary>
    private static void VanillaModelsCanBeSwitchedOff()
    {
        var miqoF = new RaceGender(PlayerRace.Miqote, PlayerGender.Female);
        var midF  = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var midM  = RaceInfo.BaseFor(PlayerGender.Male);
        var native = new HashSet<RaceGender> { midM, midF, miqoF };

        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        item.Models.Add(new RaceModelEntry { Race = midF.Race, Gender = midF.Gender });
        Require(!VanillaModels.IsOff(item, miqoF), "every vanilla model starts on");
        Require(!VanillaModels.CanTurnOff(item, midF) && !VanillaModels.CanTurnOff(item, midM),
            "a race the port writes, and Midlander male, can't be switched off");

        item.Meta.VanillaModelsOff.Add(miqoF.RaceCode);
        Require(VanillaModels.IsOff(item, miqoF) && VanillaModels.Off(item, native).SequenceEqual(new[] { miqoF }),
            "unticked, Miqo'te female's vanilla model is off");
        Require(VanillaModels.FallbackRace(item, miqoF, native) == midF, "and it falls back to the port's Midlander female model");
        Require(item.Meta.Clone().VanillaModelsOff.Contains(miqoF.RaceCode) && !item.Meta.IsEmpty, "the choice is saved with the item's metadata");
    }

    private static void ExistingFolderIsRefused(string root)
    {
        var fresh = Path.Combine(root, "Not Built Yet");
        Require(BuildTarget.Problem(fresh) == null, "a build may write into a mod folder that does not exist yet");

        var empty = Path.Combine(root, "Empty Folder");
        Directory.CreateDirectory(empty);
        Require(BuildTarget.Problem(empty) != null, "a build refuses an existing folder even when it is empty");

        var built = Path.Combine(root, "Built Mod");
        Directory.CreateDirectory(built);
        File.WriteAllText(Path.Combine(built, "meta.json"), "{\"FileVersion\":4,\"Name\":\"Built Mod\"}");
        var problem = BuildTarget.Problem(built);
        Require(problem != null,
            "a build refuses an existing mod (its own earlier build included)");
    }

    private static void LeftoversAreRemoved(string root)
    {
        var half = Path.Combine(root, "Half Built");
        var nested = Path.Combine(half, "chara", "equipment", "e0001", "texture");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "a.tex"), new byte[] { 1, 2, 3 });
        var readOnly = Path.Combine(half, "copied.mdl");
        File.WriteAllBytes(readOnly, new byte[] { 4 });
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        var error = ModBuilder.DeleteLeftovers(half);
        Require(error == null && !Directory.Exists(half), "a cancelled or failed build removes its half-built folder, read-only copies included");
        Require(ModBuilder.DeleteLeftovers(half) == null, "removing a folder that is already gone is not an error");
    }

    private static void MetaIsReplacedWhole(string root)
    {
        var mod = Path.Combine(root, "Meta Mod");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "meta.json"), "old");

        var defaults = new ModCarrier();
        defaults.Files.Add(new KeyValuePair<string, string>("chara/x.tex", "chara\\x.tex"));
        ModMetaWriter.Write(mod, "Meta Mod", defaults, Array.Empty<ModGroupOut>());

        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        Require((string?)meta["Name"] == "Meta Mod" && meta["DefaultData"]?["Files"]?["chara/x.tex"] != null,
            "meta.json is written whole");
        Require(!File.Exists(Path.Combine(mod, "meta.json.tmp")), "no temp file is left beside meta.json");
    }

    private static void EmptyDescriptionStaysEmpty(string root)
    {
        var mod = Path.Combine(root, "No Description");
        Directory.CreateDirectory(mod);
        ModMetaWriter.Write(mod, "No Description", new ModCarrier(), Array.Empty<ModGroupOut>(), new ModMetaInfo { Description = "" });
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        Require((string?)meta["Description"] == "", "an empty pack description is written empty, not as \"Port of ...\"");
    }

    private static void WeaponPaths()
    {
        Require(WeaponNaming.ModelGamePath(201, 1) == "chara/weapon/w0201/obj/body/b0001/model/w0201b0001.mdl", "a weapon's model path");
        Require(WeaponNaming.MaterialGamePath(201, 1, "mt_w0201b0001_a") == "chara/weapon/w0201/obj/body/b0001/material/v0001/mt_w0201b0001_a.mtrl",
            "a weapon's material path, in the v0001 folder the build always writes");
        Require(WeaponNaming.ImcGamePath(201, 1) == "chara/weapon/w0201/obj/body/b0001/b0001.imc", "a weapon's IMC path");
        Require(WeaponNaming.DefaultMaterialName(201, 1, 2) == "mt_w0201b0001_b", "a weapon's second material is named _b");
        Require(WeaponNaming.TextureGamePath(201, 1, "mt_w0201b0001_a_n") == "chara/weapon/w0201/obj/body/b0001/texture/mt_w0201b0001_a_n.tex",
            "a weapon's texture path");

        var subject = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, false));
        Require(subject.ModelGamePath(RaceInfo.BaseFor(PlayerGender.Female)) == WeaponNaming.ModelGamePath(201, 1),
            "a weapon has one model whatever the race");
        Require(subject is { Kind: SubjectKind.Weapon, UsesEqdp: false, UsesImc: true, MultiRace: false, HasRaces: false, IdDisplay: "w0201b0001" },
            "a weapon uses IMC but no EQDP and no races");
        Require(subject.MaterialRaces(new List<RaceModelEntry>()).SequenceEqual(new RaceGender?[] { null }), "a weapon writes one race-shared material set");
    }

    private static void WeaponVanillaMaterialFallsBackToV1()
    {
        Require(WeaponNaming.VanillaMaterialCandidates(201, 1, 3, "mt_w0201b0001_a").SequenceEqual(new[]
            {
                "chara/weapon/w0201/obj/body/b0001/material/v0003/mt_w0201b0001_a.mtrl",
                "chara/weapon/w0201/obj/body/b0001/material/v0001/mt_w0201b0001_a.mtrl",
            }), "a weapon's vanilla material is looked for in its variant's folder, then in v0001, where most variants keep theirs");
        Require(WeaponNaming.VanillaMaterialCandidates(201, 1, 1, "mt_w0201b0001_a").Count == 1, "variant 1 looks in v0001 once");
        Require(WeaponNaming.VanillaMaterialCandidates(201, 1, 0, "mt_w0201b0001_a").Single().Contains("/v0001/", StringComparison.Ordinal),
            "a variant of 0 counts as 1");
        var subject = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, false));
        Require(subject.VanillaMaterialPaths("/mt_w0201b0001_a.mtrl", RaceInfo.BaseFor(PlayerGender.Male)).Count() == 2,
            "the weapon subject offers both folders");
    }

    private static void ModWindowsTakeWeaponsAndAnimations()
    {
        var weapon = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, false));
        Require(AddedItemModels.Paths(weapon, Array.Empty<RaceGender>()).SequenceEqual(new[] { WeaponNaming.ModelGamePath(201, 1) }),
            "a weapon dropped on a mod window is added with its one model");
        var emote = new AnimationSubject(new AnimationTarget(0x2000_0010, "Joy", 0, "/joy", new[] { new AnimationTimelineRef(3, "emote/joy", "joy", true, null) }));
        Require(AddedItemModels.Paths(emote, Array.Empty<RaceGender>()).Count == 0,
            "an animation dropped on a mod window is added with no models, only its set-up");
        var race = RaceInfo.BaseFor(PlayerGender.Female);
        var hair = new FeatureSubject(SubjectKind.Hair, race, 5);
        Require(AddedItemModels.Paths(hair, new[] { race }).SequenceEqual(new[] { hair.ModelGamePath(race) }), "a hairstyle is added for its native races");
    }

    private static void WeaponKeys()
    {
        var main = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, false));
        var off  = new WeaponSubject(new WeaponModel(4321, "Bronze Gladius", 0, "Gladiator's Arm", 201, 1, 3, true));
        Require(main.Key == 4321u, "a main-hand weapon is keyed by its item row id, like gear");
        Require(off.Key == (0x4000_0000u | 4321u), "an off-hand model sets the off-hand bit");
        Require((main.Key & 0x8000_0000u) == 0 && (off.Key & 0x8000_0000u) == 0, "weapon keys never look like feature keys");
    }

    private static void WeaponImcIsWrittenAsWeapon(string root)
    {
        var mod = Path.Combine(root, "Weapon Imc");
        Directory.CreateDirectory(mod);
        var defaults = new ModCarrier();
        defaults.Imc.Add(new ModImcOverride
        {
            Object = ImcObject.OffHand, SetId = 201, SecondaryId = 1, Variant = 3,
            DecalId = 0, VfxId = 2, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        });
        ModMetaWriter.Write(mod, "Weapon Imc", defaults, Array.Empty<ModGroupOut>());
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        var m = meta["DefaultData"]?["Manipulations"]?[0]?["Manipulation"];
        Require(m != null && (string?)m["ObjectType"] == "Weapon" && (string?)m["EquipSlot"] == "Unknown" && (string?)m["BodySlot"] == "Body" &&
                (int?)m["PrimaryId"] == 201 && (int?)m["SecondaryId"] == 1 && (int?)m["Variant"] == 3 &&
                (int?)m["Entry"]?["MaterialId"] == 1 && (int?)m["Entry"]?["VfxId"] == 2,
            "a weapon's IMC entry is written as Penumbra writes one: weapon object type, body and variant, no equipment slot");

        Require(WeaponNaming.ImcOwnerId(351) == 301 && WeaponNaming.ImcOwnerId(1651) == 1601 && WeaponNaming.ImcOwnerId(3151) == 3101,
            "off hands of dual-wield classes use their main hand's IMC (id - 50), as the game and Penumbra do");
        Require(WeaponNaming.ImcOwnerId(301) == 301 && WeaponNaming.ImcOwnerId(1650) == 1650 && WeaponNaming.ImcOwnerId(251) == 251 &&
                WeaponNaming.ImcOwnerId(201) == 201,
            "every other weapon uses its own IMC");
    }

    private static void UnknownKeyTagsResolveToNothing()
    {
        Require(PortSubject.KeyTag(12345) == KeyTagKind.Gear, "a plain row id is gear or a main-hand weapon");
        Require(PortSubject.KeyTag(0x4000_3039) == KeyTagKind.OffHand, "the off-hand bit marks an off-hand weapon");
        Require(PortSubject.KeyTag(0x2000_0010) == KeyTagKind.Emote, "0x20 marks an emote");
        Require(PortSubject.KeyTag(0x2100_0010) == KeyTagKind.Timeline, "0x21 marks another animation timeline");
        Require(PortSubject.KeyTag(0x8000_0000 | 0x1001_0005) == KeyTagKind.Feature, "the top bit marks a character feature");
        Require(PortSubject.KeyTag(0x3000_0010) == KeyTagKind.Minion && PortSubject.KeyTag(0x3102_0010) == KeyTagKind.Mount,
            "0x30 marks a minion, 0x31 a mount");
        Require(PortSubject.KeyTag(0x1000_0001) == KeyTagKind.Unknown, "any other tag is unknown, not an item");
    }

    private static readonly CreatureModel Hatchling = new(CreatureKind.Minion, 21, "Fluffy chick", 0, false, 8002, 1, 2, null, 2);
    private static readonly CreatureModel Chocobo = new(CreatureKind.Mount, 9, "Ranch chocobo", 0, true, 1, 1, 1, EquipSlot.Body);
    private static readonly CreatureModel Firebird = new(CreatureKind.Mount, 40, "Ember bird", 0, false, 394, 1, 3, null, 3);

    private static void CreaturePaths()
    {
        var minion = new CreatureSubject(Hatchling);
        Require(minion.ModelGamePath(RaceInfo.BaseFor(PlayerGender.Female)) == "chara/monster/m8002/obj/body/b0001/model/m8002b0001.mdl",
            "a minion has one monster model whatever the race");
        Require(minion is { Kind: SubjectKind.Minion, UsesEqdp: false, UsesImc: true, MultiRace: false, HasRaces: false },
            "a minion uses IMC but no EQDP and no races");
        Require(minion.MaterialGamePath("mt_m8002b0001_a", null) == "chara/monster/m8002/obj/body/b0001/material/v0001/mt_m8002b0001_a.mtrl"
                && minion.DefaultMaterialName(2) == "mt_m8002b0001_b"
                && minion.TextureGamePath("v01_m8002b0001_d") == "chara/monster/m8002/obj/body/b0001/texture/v01_m8002b0001_d.tex",
            "a minion's materials go to v0001 (every variant is pointed there), its textures to the model's texture folder");
        Require(minion.VanillaMaterialPaths("/mt_m8002b0001_a.mtrl", RaceInfo.BaseFor(PlayerGender.Male)).SequenceEqual(new[]
            {
                "chara/monster/m8002/obj/body/b0001/material/v0002/mt_m8002b0001_a.mtrl",
                "chara/monster/m8002/obj/body/b0001/material/v0001/mt_m8002b0001_a.mtrl",
            }), "a colour variant's vanilla material is looked for in the folder its variant reads, then in v0001");
        Require(minion.MaterialRaces(new List<RaceModelEntry>()).SequenceEqual(new RaceGender?[] { null }), "a minion writes one race-shared material set");
        Require(CreatureNaming.ImcGamePath(Hatchling) == "chara/monster/m8002/obj/body/b0001/b0001.imc", "a monster's IMC path");

        var mount = new CreatureSubject(Chocobo);
        Require(mount.ModelGamePath(default) == "chara/demihuman/d0001/obj/equipment/e0001/model/d0001e0001_top.mdl"
                && mount.MaterialFolder(null) == "chara/demihuman/d0001/obj/equipment/e0001/material/v0001"
                && mount.DefaultMaterialName(1) == "mt_d0001e0001_top_a"
                && CreatureNaming.ImcGamePath(Chocobo) == "chara/demihuman/d0001/obj/equipment/e0001/e0001.imc",
            "a demihuman mount's part has its own model and material names in the equipment folder");
        Require(mount is { Kind: SubjectKind.Mount, UsesImc: true },
            "a demihuman mount's part uses IMC");

        var refused = new CreatureSubject(Firebird);
        Require(!refused.UsesImc && refused.MaterialFolder(null) == "chara/monster/m0394/obj/body/b0001/material/v0003",
            "a model id Penumbra takes no IMC entries for writes its materials where its own variant reads them");
    }

    private static void CreatureKeys()
    {
        var minion = new CreatureSubject(Hatchling);
        var mount  = new CreatureSubject(Chocobo);
        Require(minion.Key == 0x3000_0015u, "a minion is keyed by its Companion row under the 0x30 tag");
        Require(mount.Key == (0x3100_0000u | ((uint)EquipSlot.Body + 1) << 16 | 9u), "a demihuman mount part keys its part above the Mount row");
        Require(new CreatureSubject(Chocobo with { Part = EquipSlot.Head }).Key != mount.Key, "each part of a demihuman mount is its own item");
        Require((minion.Key & 0xC000_0000u) == 0 && (mount.Key & 0xC000_0000u) == 0, "creature keys never look like feature or off-hand keys");
    }

    private static void CreatureImcIsWrittenAsPenumbraWritesIt(string root)
    {
        var mod = Path.Combine(root, "Creature Imc");
        Directory.CreateDirectory(mod);
        var defaults = new ModCarrier();
        defaults.Imc.Add(new ModImcOverride
        {
            Object = ImcObject.Monster, SetId = 8002, SecondaryId = 1, Variant = 2,
            DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0, SoundId = 0,
        });
        defaults.Imc.Add(new ModImcOverride
        {
            Object = ImcObject.Demihuman, Slot = EquipSlot.Legs, SetId = 1, SecondaryId = 1, Variant = 1,
            DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0, SoundId = 0,
        });
        ModMetaWriter.Write(mod, "Creature Imc", defaults, Array.Empty<ModGroupOut>());
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        var monster = meta["DefaultData"]?["Manipulations"]?[0]?["Manipulation"];
        Require(monster != null && (string?)monster["ObjectType"] == "Monster" && (string?)monster["EquipSlot"] == "Unknown" && (string?)monster["BodySlot"] == "Body" &&
                (int?)monster["PrimaryId"] == 8002 && (int?)monster["SecondaryId"] == 1 && (int?)monster["Variant"] == 2 && (int?)monster["Entry"]?["MaterialId"] == 1,
            "a monster's IMC entry is written like a weapon's: monster object type, body and variant, no equipment slot");
        var demihuman = meta["DefaultData"]?["Manipulations"]?[1]?["Manipulation"];
        Require(demihuman != null && (string?)demihuman["ObjectType"] == "DemiHuman" && (string?)demihuman["EquipSlot"] == "Legs" && (string?)demihuman["BodySlot"] == "Unknown" &&
                (int?)demihuman["PrimaryId"] == 1 && (int?)demihuman["SecondaryId"] == 1 && (int?)demihuman["Entry"]?["MaterialId"] == 1,
            "a demihuman's IMC entry carries its equipment id and part, as Penumbra reads it");
    }

    private static void VariantNamesAreBuildWide()
    {
        var names = new VariantFileNames();
        // Two items whose variant sources share a stem (red.mdl in two folders) for the same race.
        var first  = names.Claim("modelvariants", "c0101_red", ".mdl");
        var second = names.Claim("modelvariants", "c0101_red", ".mdl");
        Require(first == "modelvariants/c0101_red.mdl" && second == "modelvariants/c0101_red_2.mdl",
            "model variants of two items with the same file name get files of their own");

        // Two items sharing a model id share material and texture names; their texture variants must not.
        var a = names.Claim("variants", "mt_c0101e0001_top_a_d_Red", ".tex");
        var b = names.Claim("variants", "MT_C0101E0001_TOP_A_D_RED", ".tex");
        Require(!string.Equals(a, b, StringComparison.OrdinalIgnoreCase), "texture variant names are unique across the build, ignoring case");

        var other = names.Claim("variants", "c0101_red", ".mdl");
        Require(other == "variants/c0101_red.mdl", "the same name in another folder is a different file");
    }

    private static void MaterialLinksFollowTheirMaterials()
    {
        const int Auto = ModelMaterialLinks.Auto;
        const int Keep = ModelMaterialLinks.Keep;

        // Materials A, B, C. Part 0 is set to C, part 1 to B, part 2 keeps its own, part 3 is automatic.
        RaceModelEntry Model() => new()
        {
            MaterialLinks = new List<int> { 2, 1, Keep, Auto },
            VariantMaterialLinks = new List<List<int>> { new() { 0, 2 }, new() },
        };

        var removed = Model();
        ModelMaterialLinks.Remap(new[] { removed }, ModelMaterialLinks.Removed(0));   // A removed: B, C
        Require(removed.MaterialLinks.SequenceEqual(new[] { 1, 0, Keep, Auto }),
            "removing a material keeps the other parts on the materials they were set to");
        Require(removed.VariantMaterialLinks[0].SequenceEqual(new[] { Keep, 1 }),
            "a variant's part set to the removed material keeps its own name; the others follow theirs");

        var moved = Model();
        ModelMaterialLinks.Remap(new[] { moved }, ModelMaterialLinks.Swapped(1, 2));   // B and C swap: A, C, B
        Require(moved.MaterialLinks.SequenceEqual(new[] { 1, 2, Keep, Auto }) && moved.VariantMaterialLinks[0].SequenceEqual(new[] { 0, 1 }),
            "moving a material up or down keeps every part on the material it was set to");

        var pasted = Model();
        ModelMaterialLinks.Remap(new[] { pasted }, ModelMaterialLinks.Inserted(1));    // pasted after A: A, P, B, C
        Require(pasted.MaterialLinks.SequenceEqual(new[] { 3, 2, Keep, Auto }) && pasted.VariantMaterialLinks[0].SequenceEqual(new[] { 0, 3 }),
            "pasting a material in the middle keeps every part on the material it was set to");

        var matched = Model();
        ModelMaterialLinks.Remap(new[] { matched }, ModelMaterialLinks.Reset);        // replaced by the vanilla layout
        Require(matched.MaterialLinks.SequenceEqual(new[] { Auto, Auto, Keep, Auto }) && matched.VariantMaterialLinks[0].SequenceEqual(new[] { Auto, Auto }),
            "replacing the materials with the vanilla ones puts every pick back on automatic");

        // What the build resolves after the removal: part 1 (was B) still on B, not on C.
        var written = new List<string> { "/b.mtrl", "/c.mtrl" };
        var referenced = new List<string> { "/x.mtrl", "/y.mtrl", "/z.mtrl", "/w.mtrl" };
        var plan = ModelMaterialLinks.Plan(referenced, removed.MaterialLinks, written);
        Require(plan[0] == "/c.mtrl" && plan[1] == "/b.mtrl" && plan[2] == null,
            "the build writes the remapped picks onto the right .mtrl files");
    }

    private static void SharedMaterialsAreCopiedForTheItem()
    {
        var race = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var top    = new FeatureSubject(SubjectKind.Hair, race, 5);
        var bottom = new FeatureSubject(SubjectKind.Hair, race, 6);

        var bikini = new MaterialSetup { Name = "Bikini" };
        bikini.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "d", SourcePath = "bikini.png" });
        bikini.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "n", SharedGamePath = "chara/common/texture/shared_n.tex" });
        var other = new MaterialSetup { Name = "Other" };

        // The bottoms have one material of their own, also called "Bikini"; parts 0 and 2 use the top's.
        var materials = new List<MaterialSetup> { new() { Name = "Bikini" } };
        var model = new RaceModelEntry
        {
            MaterialLinks = new List<int> { ModelMaterialLinks.Shared, 0, ModelMaterialLinks.Shared, ModelMaterialLinks.Keep },
            VariantMaterialLinks = new List<List<int>> { new() { ModelMaterialLinks.Shared } },
        };
        model.SharedLinks.Add(new SharedMaterialLink { Slot = 0, Item = top.Key, Material = bikini.Id });
        model.SharedLinks.Add(new SharedMaterialLink { Slot = 2, Item = top.Key, Material = bikini.Id });
        model.SharedLinks.Add(new SharedMaterialLink { Slot = 3, Item = top.Key, Material = other.Id });             // part 3 was set to Keep since
        model.SharedLinks.Add(new SharedMaterialLink { Variant = 0, Slot = 0, Item = top.Key, Material = Guid.NewGuid() });   // gone

        (PortSubject, MaterialSetup)? Find(uint key, Guid id)
            => key == top.Key && id == bikini.Id ? (top, bikini) : key == top.Key && id == other.Id ? (top, other) : null;
        var copies = MaterialCopy.AddShared(bottom, materials, new[] { model }, Find, "place");

        Require(copies.Count == 1 && materials.Count == 2 && materials[1] == copies[0].Copy,
            "one copy per material linked to, however many mesh parts use it, appended to the item's materials");
        var copy = materials[1];
        Require(copy.Name == "Bikini_b" && copy.Id != bikini.Id && copy.Option == "place",
            "the copy is named uniquely within the item, is a material of its own and goes where the item goes");
        Require(copy.Textures[0].SharedGamePath == top.TextureGamePath(MaterialNaming.ComposeTextureName("Bikini", "d"))
                && copy.Textures[1].SharedGamePath == "chara/common/texture/shared_n.tex",
            "the copy points at the textures the original writes, and at what an already shared slot points at");
        Require(bikini.Textures[0].SharedGamePath == string.Empty, "the original is left as it is");
        Require(model.MaterialLinks.SequenceEqual(new[] { 1, 0, 1, ModelMaterialLinks.Keep }),
            "parts set to the shared material point at its copy; the others stay");
        Require(model.VariantMaterialLinks[0][0] == ModelMaterialLinks.Keep, "a part set to a material that is gone keeps the file's own");
        Require(model.SharedLinks.Count == 0, "the build's copy of the model has no shared links left");

        List<MaterialCopy.SharedCopy> CopyWith(string originalPlace)
        {
            var linked = new RaceModelEntry { MaterialLinks = new List<int> { ModelMaterialLinks.Shared } };
            linked.SharedLinks.Add(new SharedMaterialLink { Slot = 0, Item = top.Key, Material = bikini.Id });
            return MaterialCopy.AddShared(bottom, new List<MaterialSetup>(), new[] { linked }, Find, "place", (_, _, _) => originalPlace);
        }
        Require(CopyWith("other") is [{ Copy.Textures: [{ IsShared: false, Option: null }, { SharedGamePath: "chara/common/texture/shared_n.tex" }] }],
            "a texture the original writes into another option is written again with the copy, which can be on without it");
        Require(CopyWith("") is [{ Copy.Textures: [{ IsShared: true }, _] }] && CopyWith("place") is [{ Copy.Textures: [{ IsShared: true }, _] }],
            "a texture in the default files or in the copy's own place stays shared");

        var setUp = new RaceModelEntry();
        setUp.SetSharedLink(-1, 1, top.Key, bikini.Id);
        setUp.SetSharedLink(0, 0, top.Key, bikini.Id);
        setUp.SetLink(-1, 1, 0);
        Require(setUp.MaterialLinks[1] == 0 && setUp.SharedLink(-1, 1) == null && setUp.SharedLink(0, 0) != null,
            "picking one of the item's own materials drops the part's shared link, and only that one");
        setUp.VariantPaths.AddRange(new[] { "a.mdl", "b.mdl" });
        setUp.SetSharedLink(1, 2, top.Key, other.Id);
        setUp.RemoveVariant(0);
        Require(setUp.SharedLinks.Count == 1 && setUp.SharedLink(0, 2)?.Material == other.Id,
            "removing a variant file drops its shared links and moves the later files' up");
        Require(setUp.Clone().SharedLinks.Single() is { Variant: 0, Slot: 2 } cloned && cloned != setUp.SharedLinks[0],
            "a model's clone carries its shared links as copies");
    }

    private static void PastedTexturesFollowTheirOriginal()
    {
        var race = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var gloves = new FeatureSubject(SubjectKind.Hair, race, 7);
        var top    = new FeatureSubject(SubjectKind.Hair, race, 8);
        var shoes  = new FeatureSubject(SubjectKind.Hair, race, 9);

        var original = new MaterialSetup { Name = "Gloves_a" };
        original.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "base", SourcePath = "base.png" });
        original.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "normal", SourcePath = "normal.png" });
        original.Textures.Add(new TextureSlot { Type = TextureType.Mask, Postfix = "mask", SharedGamePath = "chara/common/texture/shared_m.tex" });

        // Pasted with "keep texture paths" while the original is still called Gloves_a; a copy of the copy onto the shoes.
        var copy  = MaterialCopy.For(original, gloves, top, [], shareTextures: true);
        var again = MaterialCopy.For(copy, top, shoes, [], shareTextures: true);
        var separate = MaterialCopy.For(original, gloves, shoes, [], shareTextures: false);
        Require(copy.Textures[0].SharedFrom == original.Id && copy.Textures[2].SharedFrom == null && separate.Textures[0].SharedFrom == null,
            "a pasted texture remembers the material it shares; one already shared some other way, or written again, doesn't");
        Require(copy.Textures[0].Clone().SharedFrom == original.Id, "a slot's clone, and so the saved draft, keeps where it was pasted from");

        // The original is renamed (and a postfix changed) after the paste.
        original.Name = "Gloves_b";
        original.Textures[1].Postfix = "norm";
        var all = new List<(PortSubject, MaterialSetup)> { (gloves, original), (top, copy), (shoes, again), (shoes, separate) };
        MaterialCopy.FollowOriginals(all);
        Require(copy.Textures[0].SharedGamePath == gloves.TextureGamePath(MaterialNaming.ComposeTextureName("Gloves_b", "base"))
                && copy.Textures[1].SharedGamePath == gloves.TextureGamePath(MaterialNaming.ComposeTextureName("Gloves_b", "norm")),
            "a pasted texture points at what the renamed original writes now");
        Require(again.Textures[0].SharedGamePath == copy.Textures[0].SharedGamePath,
            "a copy of a copy follows the original through it");
        Require(copy.Textures[2].SharedGamePath == "chara/common/texture/shared_m.tex" && !separate.Textures[0].IsShared,
            "a texture the original itself shares stays on that path, and one written again stays its own");

        // The original leaves the pack: the copies keep the last path, for the check to report.
        var kept = copy.Textures[0].SharedGamePath;
        MaterialCopy.FollowOriginals(new List<(PortSubject, MaterialSetup)> { (top, copy) });
        Require(copy.Textures[0].SharedGamePath == kept, "a texture whose original is gone keeps its path");

        // In an open mod a texture can sit at a path of its own: a copy shares it there, and follows it there.
        var placed = new MaterialSetup { Name = "Gloves_c" };
        placed.Textures.Add(new TextureSlot { Type = TextureType.Diffuse, Postfix = "base", SourcePath = "base.png", GamePath = "chara/test/texture/own_base.tex" });
        var ofPlaced = MaterialCopy.For(placed, gloves, top, [], shareTextures: true);
        Require(ofPlaced.Textures[0].SharedGamePath == "chara/test/texture/own_base.tex", "a copy shares a texture at the path the mod has it at");
        ofPlaced.Textures[0].SharedGamePath = "chara/test/texture/stale.tex";
        MaterialCopy.FollowOriginals(new List<(PortSubject, MaterialSetup)> { (gloves, placed), (top, ofPlaced) });
        Require(ofPlaced.Textures[0].SharedGamePath == "chara/test/texture/own_base.tex", "and following the original leads there too");

        Require(InstantEdit.Studio.Services.Check.ModCheck.RoleOf("chara/x/mt_c0201e0001_glv_b_normal.tex") == 0
                && InstantEdit.Studio.Services.Check.ModCheck.RoleOf("variants/mt_c0201e0001_glv_b_base_diffuse.tex") == 1
                && InstantEdit.Studio.Services.Check.ModCheck.RoleOf("chara/x/mt_c0201e0001_glv_b_mask.tex") == 2
                && InstantEdit.Studio.Services.Check.ModCheck.RoleOf("chara/x/mt_c0201e0001_glv_a_id.tex") == 4
                && InstantEdit.Studio.Services.Check.ModCheck.RoleOf("chara/x/picture.tex") == -1,
            "the check tells a texture's role from its name, so a missing normal is offered normals first");
    }

    private static void TextureVariantsArePickedFiles(string root)
    {
        var folder = Path.Combine(root, "Variant Images");
        var other  = Path.Combine(root, "More Images");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(other);
        foreach (var name in new[] { "red.png", "blue.png", "notes.txt" })
            File.WriteAllBytes(Path.Combine(folder, name), new byte[] { 1 });
        foreach (var name in new[] { "Red.dds", "green.tga" })
            File.WriteAllBytes(Path.Combine(other, name), new byte[] { 1 });

        var legacy = new TextureSlot { UseVariants = true, SourcePath = folder };
        Require(TextureSources.VariantImages(legacy).Select(Path.GetFileName).SequenceEqual(new[] { "blue.png", "red.png" }),
            "a slot set up with a folder still reads the folder's images");

        var tex = new TextureSlot { UseVariants = true };
        Require(TextureSources.VariantImages(tex).Count == 0, "a slot with no files and no folder has no variants");
        int added = TextureSources.AddVariantImages(tex, new[] { Path.Combine(folder, "red.png"), Path.Combine(folder, "notes.txt") });
        Require(added == 1 && tex.VariantPaths.Count == 1, "picked image files are added; other files are not");
        File.WriteAllBytes(Path.Combine(folder, "blue.dds"), new byte[] { 1 });
        added = TextureSources.AddVariantImages(tex, new[] { folder, other });
        Require(added == 3 && tex.VariantPaths.Select(Path.GetFileName).SequenceEqual(new[] { "red.png", "blue.dds", "green.tga", "Red.dds" }),
            $"a dropped folder adds its images to the list, skipping files already there and files named like one in the same folder ({added}: {string.Join(", ", tex.VariantPaths.Select(Path.GetFileName))})");
        File.Delete(Path.Combine(folder, "blue.dds"));
        Require(TextureSources.VariantImages(tex).Count == 4, "the picked files are the variants");

        added = TextureSources.AddVariantImages(legacy, new[] { Path.Combine(other, "green.tga") });
        Require(added == 1 && legacy.VariantPaths.Count == 3 && legacy.SourcePath.Length == 0,
            "adding to a slot that read a folder makes the folder's images its list first");
        Require(new TextureSlot { VariantPaths = { "a.png" } }.Clone().VariantPaths.SequenceEqual(new[] { "a.png" }),
            "a slot's clone keeps its variant files");
    }

    /// <summary>
    /// Each variant file names its option after itself; one named like a file before it but in another folder
    /// (a colour variant in a folder of its own) after the folders that tell it apart.
    /// </summary>
    private static void VariantOptionsAreNamedApart()
    {
        string[] Keys(params string[] files) { var keys = PortSession.VariantKeys(files); return files.Select(f => keys[f]).ToArray(); }

        Require(Keys(@"C:\s\red.png", @"C:\s\blue.png").SequenceEqual(new[] { "red", "blue" }), "files of their own names keep them");
        Require(Keys(@"C:\s\PBR\Gloves_Base_color.png", @"C:\s\PBR\Red\Gloves_Base_color.png", @"C:\s\PBR\Blue\Gloves_Base_color.png")
                    .SequenceEqual(new[] { "Gloves_Base_color", "Red", "Blue" }),
            "a colour's folder names the option of a file named like the first");
        Require(Keys(@"C:\s\Dark Red\Main\Top.png", @"C:\s\Light\Main\Top.png").SequenceEqual(new[] { "Top", "Light Main" }),
            "every folder below the ones they share tells it apart");
        Require(Keys(@"C:\s\PBR\Red\Top.png", @"C:\s\PBR\Top.png").SequenceEqual(new[] { "Top", "PBR" }),
            "one above the first is named after its own folder");
        Require(Keys(@"C:\s\Top.png", @"C:\s\Top.dds").SequenceEqual(new[] { "Top", "Top" }), "two in one folder keep the name they share");
        Require(Keys(@"C:\s\top.png", @"C:\s\Red\Top.png", @"C:\s\Red\Other.png").SequenceEqual(new[] { "top", "Red", "Other" }),
            "names compare without case");
        Require(Keys(@"C:\s\Top.png")[0] == Keys(@"C:\s\Top.png", @"C:\s\Red\Top.png")[0], "adding a file never renames one before it");

        var group = new PackGroup();
        group.Options.Add(new PackOption { Name = "Top", Key = "Top" });
        group.Options.Add(new PackOption { Name = "Crimson", Key = "Red" });
        group.Options.Add(new PackOption { Name = "Blue" });
        Require(PortSession.OptionFor(group, "Red")?.Name == "Crimson" && PortSession.OptionFor(group, "blue")?.Name == "Blue"
                && PortSession.OptionFor(group, "Green") == null,
            "a file goes into the option made for its name, else one named so");
    }

    private static void StashRowsAreMarkedByKind()
    {
        const StashKind Tex = StashKind.Texture, Mdl = StashKind.Model;
        var order = new List<(string, StashKind)> { ("a.png", Tex), ("m.mdl", Mdl), ("b.png", Tex), ("c.png", Tex), ("d.png", Tex) };
        var marks = new InstantEdit.Studio.Services.Stash.StashMarks();

        marks.Click("a.png", Tex, ctrl: false, shift: false, order);
        marks.Click("c.png", Tex, ctrl: true, shift: false, order);
        Require(marks.Files.SequenceEqual(new[] { "a.png", "c.png" }), "Ctrl + click adds a row to the marked ones");
        marks.Click("A.PNG", Tex, ctrl: true, shift: false, order);
        Require(marks.Files.SequenceEqual(new[] { "c.png" }), "Ctrl + click on a marked row takes it away");

        marks.Click("a.png", Tex, ctrl: false, shift: false, order);
        marks.Click("c.png", Tex, ctrl: false, shift: true, order);
        Require(marks.Files.SequenceEqual(new[] { "a.png", "b.png", "c.png" }), "Shift + click marks the range, skipping rows of another kind");
        marks.Click("b.png", Tex, ctrl: false, shift: true, order);
        Require(marks.Files.SequenceEqual(new[] { "a.png", "b.png" }), "another Shift + click changes the range from the same start");

        marks.Click("m.mdl", Mdl, ctrl: true, shift: false, order);
        Require(marks.Kind == Mdl && marks.Files.SequenceEqual(new[] { "m.mdl" }), "marking a file of another kind starts over with it");
        Require(!marks.Contains("a.png", Tex) && marks.Contains("M.MDL", Mdl), "a row counts as marked only for the kind marked");

        marks.Click("d.png", Tex, ctrl: false, shift: false, order);
        Require(marks.Count == 1, "a plain click marks just that row");
    }

    /// <summary>A material pasted into an option is that option's own copy: the same .mtrl, reading the textures the original writes.</summary>
    private static void MaterialPastedIntoAnOption()
    {
        var race = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var top = new FeatureSubject(SubjectKind.Hair, race, 7);
        var original = new MaterialSetup { Name = "mt_c0101h0007_hir_a" };
        original.Textures.Add(new TextureSlot { Type = TextureType.Normal, Postfix = "normal", UseVariants = true, VariantGroup = Guid.NewGuid(), VariantPaths = ["one.png", "two.png"] });
        original.Textures.Add(new TextureSlot { Type = TextureType.Mask, Postfix = "mask", SourcePath = "mask.png", Option = "group/other" });
        var place = PackPlace.Of(Guid.NewGuid(), Guid.NewGuid());

        var copy = MaterialCopy.IntoPlace(original, top, place);
        Require(copy.Name == original.Name && copy.Id != original.Id && copy.Option == place,
            "a material pasted into an option keeps its name, so the option's copy is written at the same game path");
        Require(copy.Textures.All(t => t.IsShared && t.SharedFrom == original.Id && !t.UseVariants && t.VariantGroup == null && t.Option == null)
                && copy.Textures[0].SharedGamePath == top.TextureGamePath(MaterialNaming.ComposeTextureName(original.Name, "normal")),
            "its textures read what the original writes, so it writes no texture or variant of its own");
    }

    private static void SamePathInAnotherOptionIsNoConflict()
    {
        var race = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var first  = new PortItem(new FeatureSubject(SubjectKind.Hair, race, 5));
        var second = new PortItem(new FeatureSubject(SubjectKind.Hair, race, 6));
        const string path = "chara/human/c0101/obj/hair/h0005/material/v0001/mt_c0101h0005_hir_a.mtrl";
        var target = new Target(TargetKind.Material, second.Key, 0);

        var writtenBy = new Dictionary<string, PortItem>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<PortIssue>();
        PortValidator.ValidateAcrossItems(first, [("group/red", path, new Target(TargetKind.Material, first.Key, 0))], writtenBy, paths, issues);
        PortValidator.ValidateAcrossItems(second, [("group/blue", path, target)], writtenBy, paths, issues);
        Require(issues.Count == 0 && paths.Contains(path), "two items writing one path into different options don't overwrite each other");

        PortValidator.ValidateAcrossItems(second, [("group/red", path, target)], writtenBy, paths, issues);
        Require(issues.Count == 1 && issues[0].Severity == Severity.Error, "the same path in the same option is still an error");
    }

    /// <summary>Penumbra keeps a mod's picks by group and option name, so two of one name in any case can't be told apart.</summary>
    private static void DuplicateGroupAndOptionNames()
    {
        var colour = new PackGroup { Name = "Colour", Options = [new PackOption { Name = "Red" }, new PackOption { Name = "Blue" }] };
        var style = new PackGroup { Name = "Style", Options = [new PackOption { Name = "Short" }, new PackOption { Name = "Long" }] };
        var issues = new List<PortIssue>();
        PortValidator.ValidateNames([colour, style], issues);
        Require(issues.Count == 0, "distinct group and option names pass");

        style.Name = " colour";
        PortValidator.ValidateNames([colour, style], issues);
        Require(issues.Count == 1 && issues[0].Severity == Severity.Error && issues[0].Target == Target.ForPackGroup(style.Id),
            "a group renamed to another group's name in another case is an error on the second group");

        issues.Clear();
        style.Name = "Style";
        style.Options[1].Name = "SHORT";
        PortValidator.ValidateNames([colour, style], issues);
        Require(issues.Count == 1 && issues[0].Severity == Severity.Error &&
                issues[0].Target == Target.ForPackOption(PackPlace.Of(style.Id, style.Options[1].Id)),
            "two options of one group with one name are an error on the second option");

        Require(PortValidator.NameTaken(colour.Options.Select(o => o.Name), "red ") && !PortValidator.NameTaken(colour.Options.Select(o => o.Name), "Green"),
            "a rename to a taken name is refused in any case and with spaces around it");
    }

    /// <summary>Gear meshes on the wearer's skin, and meshes the user set to Keep, keep their own material without a warning.</summary>
    private static void SkinAndKeptMaterialsAreLeftOnPurpose()
    {
        Require(MaterialNaming.IsSkinMaterial("/mt_c0101b0001_b.mtrl") && MaterialNaming.IsSkinMaterial("mt_c1401b0001_bibo.mtrl")
                && MaterialNaming.IsSkinMaterial("mt_c0201b0001_a"),
            "body skin material names are skin, with or without the slash and .mtrl");
        Require(!MaterialNaming.IsSkinMaterial("/mt_c0101e0666_top_a.mtrl"), "a gear material name is not skin");

        Require(ModelMaterialLinks.LeftOnPurpose(ModelMaterialLinks.Auto, "/mt_c0101b0001_b.mtrl"), "a mesh on the wearer's skin is left on purpose");
        Require(ModelMaterialLinks.LeftOnPurpose(ModelMaterialLinks.Keep, "/mt_c0101e0666_top_a.mtrl"), "a mesh set to Keep is left on purpose");
        Require(!ModelMaterialLinks.LeftOnPurpose(ModelMaterialLinks.Auto, "/mt_c0101e0666_top_a.mtrl"),
            "a mesh left on another item's material on Automatic is not");

        // Automatic never puts a skin mesh on one of the item's materials, and skin takes no position from the meshes after it.
        string[] meshes = ["/mt_c0101b0001_b.mtrl", "/mt_c0101e0666_top_x.mtrl", "/mt_c0101b0001_a.mtrl", "/mt_c0101e0666_top_y.mtrl"];
        string[] written = ["/mt_c0101e6000_top_a.mtrl", "/mt_c0101e6000_top_b.mtrl"];
        Require(ModelMaterialLinks.Plan(meshes, null, written) is [null, "/mt_c0101e6000_top_a.mtrl", null, "/mt_c0101e6000_top_b.mtrl"],
            $"skin meshes keep the skin on Automatic ({string.Join(", ", ModelMaterialLinks.Plan(meshes, null, written))})");
        Require(ModelMaterialLinks.Plan(["/mt_c0101b0001_a.mtrl"], null, ["/mt_c0101b0001_a.mtrl"]) is ["/mt_c0101b0001_a.mtrl"],
            "an item material named like the skin still takes it by name");
        Require(InstantEdit.Studio.Services.Stash.MaterialFit.NeededNames(meshes).SequenceEqual(["/mt_c0101e0666_top_x.mtrl", "/mt_c0101e0666_top_y.mtrl"]),
            "fitting materials to a model makes none for its skin");
    }

    /// <summary>The same problem on many models is one line in the lists and tooltips; a problem with a fix keeps its own.</summary>
    private static void RepeatedIssuesAreSaidOnce()
    {
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        Target Model(int i) => new(TargetKind.Model, item.Key, i);

        var lines = PortValidator.Lines([
            new(Severity.Warning, Model(0), "Top / Midlander (Male): mesh 1 of a.mdl", Summary: "Top: meshes on a material"),
            new(Severity.Warning, Model(1), "Top / Elezen (Male): mesh 1 of b.mdl", Summary: "Top: meshes on a material"),
        ]);
        Require(lines.Count == 1 && lines[0].Count == 2 && lines[0].First.Target == Model(0),
            "two models with one summary are one line that goes to the first");

        var fix = new PortFix("Fix it.", () => { });
        lines = PortValidator.Lines([new(Severity.Warning, Model(0), "Fixable.", fix), new(Severity.Warning, Model(1), "Fixable.", fix)]);
        Require(lines.Count == 2 && lines.All(l => l.Count == 1), "issues with a fix never merge");

        Require(PortValidator.Lines([new(Severity.Warning, Model(0), "Same."), new(Severity.Error, Model(0), "Same.")]).Count == 2,
            "issues of different severities stay apart");
    }

    /// <summary>Remove, preset and paste confirmations find their material again by reference when confirmed.</summary>
    private static void ConfirmationsFollowTheirMaterial()
    {
        var top = new MaterialSetup { Name = "mt_top" };
        var trim = new MaterialSetup { Name = "mt_trim" };
        var materials = new List<MaterialSetup> { top, trim };
        Require(InstantEdit.Studio.Windows.Build.PortEditor.IndexOfAsked(materials, trim) == 1, "a confirmation finds its material where it is");

        materials.Insert(0, new MaterialSetup { Name = "mt_new" });
        Require(InstantEdit.Studio.Windows.Build.PortEditor.IndexOfAsked(materials, trim) == 2, "a material moved by another edit is still the one confirmed");

        var refitted = new List<MaterialSetup> { new() { Name = "mt_top" }, new() { Name = "mt_trim" } };
        Require(InstantEdit.Studio.Windows.Build.PortEditor.IndexOfAsked(refitted, trim) == -1,
            "after a Fit to model replaced the materials, confirming does nothing, even where a material has the same name");
    }

    private static void FolderNamesWindowsCanStore()
    {
        Require(PortSession.SanitizeFolderName("Top: Red/Blue") == "Top_ Red_Blue", "invalid characters still become '_'");
        Require(PortSession.SanitizeFolderName("Bunny Suit Ver. ") == "Bunny Suit Ver" && PortSession.SanitizeFolderName("Name...") == "Name",
            "trailing dots and spaces go, as Windows would drop them");
        Require(PortSession.SanitizeFolderName("CON") == "_CON" && PortSession.SanitizeFolderName("nul.txt") == "_nul.txt" && PortSession.SanitizeFolderName("COM1") == "_COM1",
            "device names get a '_' in front");
        Require(PortSession.SanitizeFolderName("Console") == "Console" && PortSession.SanitizeFolderName("...") == "Mod",
            "other names are left alone; a name of only dots falls back");
    }
}
