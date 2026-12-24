using System.Buffers.Binary;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.FaceAsymmetry;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PreviewMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The "Make face asymmetric" Quick Action on synthetic face models. </summary>
internal static class FaceAsymmetryScenarios
{
    private const string FaceMaterial = "/mt_c0801f0002_fac_a.mtrl";
    private const string IrisMaterial = "/mt_c0801f0002_iri_a.mtrl";

    public static void Run()
    {
        MeshesOfReadsEveryLod();
        MirroredFaceIsSplit();
        SharedCentreVertexIsDuplicated();
        CentrePlaneTriangleTakesNeighbourSide();
        HalfExtentFace();
        AlreadyAsymmetric();
        NotMirrored();
        TwoMeshesOneExtent();
        ShapeVertexTakesTriangleSide();
        FaceSplitRoundTrips();
        FaceSplitWithoutFaceData();
        SharedShapeVertexIsDuplicated();
        FaceSplitRefusesPastU16();
        FaceSplitMovesUnusedLodOffsets();
        FaceSplitRefusesUnknownParts();
        UvOnlyEditKeepsBytes();
        MirrorDoublesWidth();
        MirrorInvertsNormalRedOnLeftOnly();
        MirrorHalfExtent();
        MirrorMiddleColumn();
        MirrorMatchesEachColumn();
        KeepHalfCopiesBlocks();
        KeepHalfCopiesBc1Blocks();
        KeepHalfSkipsLevelsWithoutColumns();
        KeepHalfRejectsMismatch();
        PlannerBuildsFiles();
        MainMaterialIsFaceSkin();
        OptionWarnings();
        PlannerKeepsDx11Names();
        SharedTextureMirroredOnce();
        RecordsAnchors();
        RefusesPreviewSources();
        RefusesMissingTexture();
        AlreadyAsymmetricFace();
        TextureLayoutScores();
        SplitLayoutIsRecognised();
        SplitFaceTexturesMirrored();
        SplitFaceAsymPathsRewrittenInPlace();
        SplitFaceMixedTextures();
        SplitFaceTexturesStillOneSide();
        BrowsSplitWithSkin();
        BrowsOnSplitFace();
        AutomaticLeavesModelAlone();
        BrowsRefusedBesideSkin();
        BrowsWriteFailureLeavesSkin();
        BrowsShareOneExtent();
        RecordsFollowTheModel();
        SharedTexturesRefusePart();
        CrossFaceIdMaterialNames();
        MirroredModelWithAsymmetricTextures();
        AutomationRunsEachFaceOnce();
        AutomationWriteMarksPerCollection();
        AutomationRelevantChanges();
        AutomationHashMatchesPreview();
    }

    private static void CrossFaceIdMaterialNames()
    {
        // A multi-face sculpt or second-clan face names f0001 materials in the .mdl while the game loads f0002 or f0102.
        const string f1SkinMaterial = "/mt_c0801f0001_fac_a.mtrl";
        const string f1BrowsMaterial = "/mt_c0801f0001_etc_a.mtrl";
        var mirroredModel = FaceModelBuilder.Build(new FaceModelSpec(
            [new FaceLodSpec([StripSpec(f1SkinMaterial, MirroredU, 1.60f), StripSpec(f1BrowsMaterial, MirroredU, 1.70f)])],
            FaceData: false));
        var (captured, sources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        var face = captured with { Bytes = mirroredModel };
        var check = CheckParts(face, sources, FaceParts.Skin | FaceParts.Brows);
        Require(check.Kind == FaceCheckKind.Ready && check.Plan is not null,
            $"a face model naming f0001 materials while loading f0002 splits both skin and brows (got {check.Kind}: {check.Reason})");
        if (check.Plan is { } plan)
        {
            Require(plan.Textures.Count == 5 &&
                    plan.Textures.Take(3).All(j => j.MaterialPath == FaceMaterialPath) &&
                    plan.Textures.Skip(3).All(j => j.MaterialPath == BrowsMaterialPath) &&
                    Near(UOf(plan.Model, f1SkinMaterial, V(1, 1, 2)), 0.05f) &&
                    Near(UOf(plan.Model, f1BrowsMaterial, V(1, 1, 2)), 0.05f),
                "cross-face-id split updates both meshes and keeps the loaded f0002 material paths");
        }

        // Cross-race and second-clan internal name (c0201 f0001) on a c0801 f0102 face.
        const string clanSkinPath = "chara/human/c0801/obj/face/f0102/material/mt_c0801f0102_fac_a.mtrl";
        var crossRaceModel = FaceModelBuilder.Build(new FaceModelSpec(
            [new FaceLodSpec([StripSpec("/mt_c0201f0001_fac_a.mtrl", MirroredU, 1.60f)])],
            FaceData: false));
        var clanFace = new NeckSeamModelInput("chara/human/c0801/obj/face/f0102/model/c0801f0102_fac.mdl", crossRaceModel,
            [captured.Materials[0] with { GamePath = clanSkinPath }]);
        var clanSources = new Dictionary<string, NeckSeamSource>(sources, StringComparer.OrdinalIgnoreCase)
        {
            [clanFace.GamePath] = ModSource(clanFace.GamePath, "Face Mod"),
            [clanSkinPath] = ModSource(clanSkinPath, "Face Mod"),
        };
        var clanCheck = CheckParts(clanFace, clanSources, FaceParts.Skin);
        Require(clanCheck.Kind == FaceCheckKind.Ready && clanCheck.Plan is { Textures.Count: 3 } clanPlan &&
                clanPlan.Textures.All(j => j.MaterialPath == clanSkinPath),
            $"a face model naming another race and face id matches the loaded second-clan material (got {clanCheck.Kind}: {clanCheck.Reason})");

        // TexturesStillOneSide on an already split model whose internal material is f0001 while loaded as f0002.
        var splitStrip = Strip(SplitU, 1.60f);
        var splitF1Model = FaceModelBuilder.Build(new FaceModelSpec(
            [new FaceLodSpec([new FaceMeshSpec(f1SkinMaterial, splitStrip.Positions.Select((p, v) => new FaceVertex(p, splitStrip.Uv1[v], Vector2.Zero, splitStrip.RightHanded[v])).ToArray(), splitStrip.Indices, [])])],
            FaceData: false));
        var oneSideTex = ColumnTexture(OneSide);
        var splitFace = new NeckSeamModelInput(FaceModelPath, splitF1Model,
            [captured.Materials[0] with { Textures = FaceTextures.ToDictionary(p => p, _ => oneSideTex, StringComparer.OrdinalIgnoreCase) }]);
        Require(FaceAsymmetryPlanner.TexturesStillOneSide(splitFace),
            "TexturesStillOneSide matches an f0001 mesh material to the loaded f0002 material");

        // A mismatched suffix still refuses with NoMeshReason.
        var wrongSuffixModel = FaceModelBuilder.Build(new FaceModelSpec(
            [new FaceLodSpec([StripSpec("/mt_c0801f0001_fac_b.mtrl", MirroredU, 1.60f)])],
            FaceData: false));
        var wrongSuffixCheck = CheckParts(captured with { Bytes = wrongSuffixModel }, sources, FaceParts.Skin);
        Require(wrongSuffixCheck.Kind == FaceCheckKind.Unsupported && wrongSuffixCheck.Reason == FaceUvLayout.NoMeshReason,
            $"a different material suffix still has no face mesh (got {wrongSuffixCheck.Kind}: {wrongSuffixCheck.Reason})");
    }

    private static void MirroredModelWithAsymmetricTextures()
    {
        var (baseFace, baseSources) = Captured();
        Func<int, int> splitColour16 = x => 20 + 20 * Math.Min(x, 15 - x);
        Func<int, int> splitNormal16 = x => x >= 8 ? 40 + 20 * (x - 8) : 255 - (40 + 20 * (7 - x));
        NeckSeamModelInput WithSkinTextures(byte[] diffuse, byte[] normal, byte[] mask)
            => baseFace with
            {
                Materials =
                [
                    baseFace.Materials[0] with
                    {
                        Textures = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                        {
                            [FaceTextures[0]] = diffuse,
                            [FaceTextures[1]] = normal,
                            [FaceTextures[2]] = mask,
                        },
                    },
                ],
            };

        // 1. Mirrored model + already-asymmetric 16x16 skin textures: splits the model only and leaves textures alone.
        var splitSkin = WithSkinTextures(ColumnTexture(splitColour16, 16, 16), ColumnTexture(splitNormal16, 16, 16), ColumnTexture(splitColour16, 16, 16));
        if (Plan(splitSkin, baseSources, "a mirrored model with asymmetric 16x16 skin textures is ready") is { } skinPlan)
        {
            Require(skinPlan.Textures.Count == 0, $"already-asymmetric skin textures are skipped (got {skinPlan.Textures.Count})");
            Require(FaceUvLayout.Analyze(SkinModel.Read(skinPlan.Model).MeshesOf(FaceMaterial)).Kind == FaceLayoutKind.Asymmetric,
                "the plan's model is split");

            var skinSources = new Dictionary<string, NeckSeamSource>(baseSources, StringComparer.OrdinalIgnoreCase);
            foreach (var path in FaceTextures)
                skinSources[path] = ModSource(path, "Makeup Mod");
            var records = FaceAsymmetryPlanner.Records(skinPlan, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase), skinSources);
            Require(records.Count == 1 && records[0].Kind == FaceAsymmetryPlanner.ModelKind &&
                    FaceAsymmetryPlanner.Warnings(records[0].Source, records.Skip(1).Select(r => r.Source)).Count == 0,
                "only the model record is written and the texture mod is untouched with no cross-mod warnings");
        }

        // 2. Heavily painted 16x16 square texture and 4096x4096 header square texture are both skipped before MaxWidth/Decode.
        Func<int, int> painted = x => 20 + x * x;
        var paintedSquare = ColumnTexture(painted, 16, 16);
        var hugeSquare = ColumnTexture(splitColour16, 16, 16).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(hugeSquare.AsSpan(8), 4096);
        BinaryPrimitives.WriteUInt16LittleEndian(hugeSquare.AsSpan(10), 4096);
        var squareCheck = FaceAsymmetryPlanner.Check(WithSkinTextures(paintedSquare, hugeSquare, paintedSquare), new HashSet<string>(), baseSources);
        Require(squareCheck.Kind == FaceCheckKind.Ready && squareCheck.Plan is { Textures.Count: 0 },
            $"painted 1:1 and 4096x4096 square skin textures are skipped without failing TooWideReason (got {squareCheck.Kind}: {squareCheck.Reason})");

        // 3. Mixed skin textures: 16x16 split diffuse skipped, 8x16 one-side normal and 8x16 flat mask both widened.
        var mixed = WithSkinTextures(ColumnTexture(splitColour16, 16, 16), ColumnTexture(OneSide, 8, 16), ColumnTexture(_ => 128, 8, 16));
        if (Plan(mixed, baseSources, "mixed split diffuse and one-side normal/mask is ready") is { } mixedPlan)
        {
            Require(mixedPlan.Textures.Select(j => j.Sampler).SequenceEqual([SkinMaterial.NormalSampler, SkinMaterial.MaskSampler]) &&
                    mixedPlan.Textures.All(j => j.Image.Width == 16 && j.Image.Height == 16),
                "already-split 1:1 diffuse is skipped while one-side normal and flat mask widen to 16x16");
        }

        // 4. Mirrored model + already-asymmetric 8x16 (1:2) skin textures: scored asymmetric and skipped.
        var split12 = WithSkinTextures(ColumnTexture(SplitColour, 8, 16), ColumnTexture(SplitNormal, 8, 16), ColumnTexture(SplitColour, 8, 16));
        if (Plan(split12, baseSources, "already-asymmetric 1:2 skin textures are ready") is { } split12Plan)
            Require(split12Plan.Textures.Count == 0, "already-asymmetric 1:2 skin textures are also skipped");

        // 5-7. Mirrored brows: already-asymmetric 16x16, one-side 8x8 (1:1), and already-widened 16x8 (2:1) brow textures.
        var (browsBase, browsSources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        NeckSeamModelInput WithBrowTextures(byte[] norm, byte[] mask) => browsBase with
        {
            Materials =
            [
                browsBase.Materials[0],
                browsBase.Materials[1] with
                {
                    Textures = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                    {
                        [BrowsTextures[0]] = norm,
                        [BrowsTextures[1]] = mask,
                    },
                },
            ],
        };

        var splitBrows = CheckParts(WithBrowTextures(ColumnTexture(splitNormal16, 16, 16), ColumnTexture(splitColour16, 16, 16)), browsSources, FaceParts.Brows);
        Require(splitBrows.Kind == FaceCheckKind.Ready && splitBrows.Plan is { Textures.Count: 0 } splitBrowsPlan &&
                FaceUvLayout.Analyze(SkinModel.Read(splitBrowsPlan.Model).MeshesOf(BrowsMaterial)).Kind == FaceLayoutKind.Asymmetric,
            $"mirrored brows with asymmetric 16x16 textures split UVs only (got {splitBrows.Kind}: {string.Join(" | ", splitBrows.Plan?.Changes ?? [splitBrows.Reason])})");

        var oneSideBrows = CheckParts(WithBrowTextures(ColumnTexture(OneSide, 8, 8), ColumnTexture(OneSide, 8, 8)), browsSources, FaceParts.Brows);
        Require(oneSideBrows.Kind == FaceCheckKind.Ready && oneSideBrows.Plan is { Textures.Count: 2 } oneSideBrowsPlan &&
                oneSideBrowsPlan.Textures.All(j => j.Image.Width == 16 && j.Image.Height == 8),
            "mirrored brows with 1:1 one-side textures still widen both to 16x8");

        var already2To1Brows = CheckParts(WithBrowTextures(ColumnTexture(painted, 16, 8), ColumnTexture(painted, 16, 8)), browsSources, FaceParts.Brows);
        Require(already2To1Brows.Kind == FaceCheckKind.Ready && already2To1Brows.Plan is { Textures.Count: 0 },
            "mirrored brows with 2:1 textures are treated as already split and skipped");
    }

    // ---- Automation -----------------------------------------------------------------------------------

    private static void AutomationRunsEachFaceOnce()
    {
        var state = new FaceAutomationState();
        Require(state.ShouldRun(FaceModelPath, "H1"), "a new face runs");
        state.Handled(FaceModelPath, "H1");
        Require(!state.ShouldRun(FaceModelPath, "H1"), "a handled face with the same hash doesn't run again");
        Require(state.ShouldRun(FaceModelPath, "H2"), "the face runs again once its files change");
        state.LeftAlone(FaceModelPath, "H2");
        Require(!state.ShouldRun(FaceModelPath, "H2"), "a face whose preview was discarded is left alone");
        Require(state.ShouldRun(FaceModelPath, "H3"), "another face on the same model path (a new hash) runs");
        var reloaded = new FaceAutomationState(state.LeftAloneKeys);
        Require(state.LeftAloneKeys.Count == 1 && !reloaded.ShouldRun(FaceModelPath, "H2") && reloaded.ShouldRun(FaceModelPath, "H1"),
            "a state rebuilt from the saved keys still leaves the discarded face alone, and only it");
        Require(reloaded.Cleared(FaceModelPath) && reloaded.ShouldRun(FaceModelPath, "H2") && reloaded.LeftAloneKeys.Count == 0,
            "Cleared removes a reloaded mark");
        state.Cleared(FaceModelPath);
        Require(state.ShouldRun(FaceModelPath, "H1") && state.ShouldRun(FaceModelPath, "H2"), "Cleared lets the face run again");
        // Marks saved before the hash covered the textures hold the model's and material's hash, which the service also asks about.
        var older = new FaceAutomationState(["chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl\nMODEL_AND_MATERIAL"]);
        Require(older.IsLeftAlone(FaceModelPath, "MODEL_AND_MATERIAL") && older.ShouldRun(FaceModelPath, "WITH_TEXTURES"),
            "an older mark is found by the model's and material's hash, not the new one");
    }

    /// <summary> An automatic write's mark holds in its character's collection only, and Make asymmetric clears it like any other. </summary>
    private static void AutomationWriteMarksPerCollection()
    {
        var mine = Guid.Parse("6b2e9f41-0c7d-4a58-b3e6-1f9a5d2c8e70");
        var alt = Guid.Parse("d43a7c10-5e8b-4f26-9a1d-7c0e3b6f2a95");
        var state = new FaceAutomationState();
        Require(state.LeftAlone(FaceModelPath, FaceAutomationState.InCollection("SKIN", mine)), "an automatic write's mark is new");
        Require(!state.ShouldRun(FaceModelPath, "H1", "SKIN", "OLDER", FaceAutomationState.InCollection("SKIN", mine)),
            "the undone face is left alone in the write's collection");
        Require(state.ShouldRun(FaceModelPath, "H1", "SKIN", "OLDER", FaceAutomationState.InCollection("SKIN", alt)),
            "the same files in another collection still run");
        Require(!state.IsLeftAlone(FaceModelPath, "SKIN") && state.ShouldRun(FaceModelPath, "H1", "SKIN", "OLDER"),
            "a scoped mark doesn't leave the face alone unscoped");
        var reloaded = new FaceAutomationState(state.LeftAloneKeys);
        Require(!reloaded.ShouldRun(FaceModelPath, "H1", FaceAutomationState.InCollection("SKIN", mine)), "a scoped mark outlasts a reload");
        Require(reloaded.Cleared(FaceModelPath) && reloaded.LeftAloneKeys.Count == 0 &&
                reloaded.ShouldRun(FaceModelPath, "H1", FaceAutomationState.InCollection("SKIN", mine)),
            "Make asymmetric clears a scoped mark");
    }

    private static void AutomationRelevantChanges()
    {
        string[] sources = ["Face Mod", "Skin Mod"];
        Require(FaceAutomationState.Relevant("face mod", sources, modMapsFacePaths: false), "a change to a preview source mod is relevant");
        Require(FaceAutomationState.Relevant("Other Face Mod", sources, modMapsFacePaths: true), "a change to a mod that maps the face's files is relevant");
        Require(!FaceAutomationState.Relevant("Ring Mod", sources, modMapsFacePaths: false), "a change to an unrelated mod isn't");
    }

    /// <summary> A user discard marks the face by the hash of the preview's records, which must match the next capture's. </summary>
    private static void AutomationHashMatchesPreview()
    {
        var plan = new FaceAsymmetryPlan(FaceModelPath, [1], [], []);
        foreach (var modelMod in new[] { "Face Mod", null })
        {
            NeckSeamSource model = (modelMod is null ? GameSource(FaceModelPath) : ModSource(FaceModelPath, modelMod)) with { Sha256 = "11" };
            var sources = new Dictionary<string, NeckSeamSource>(StringComparer.OrdinalIgnoreCase) { [FaceModelPath] = model };
            var records = FaceAsymmetryPlanner.Records(plan, new Dictionary<string, byte[]>(), sources);
            Require(FaceAutomationState.SourceHash([model]) == FaceAutomationState.SourceHash([records.Single(r => r.Kind == FaceAsymmetryPlanner.ModelKind).Source]),
                $"the face's hash reads the same from the capture and the preview ({modelMod ?? "game data"})");
        }
        Require(FaceAutomationState.SourceHash([ModSource(FaceModelPath, "Face Mod") with { Sha256 = "11" }]) !=
                FaceAutomationState.SourceHash([ModSource(FaceModelPath, "Face Mod") with { Sha256 = "33" }]),
            "a changed model file changes the hash");
        // Other parts ticked are another face of the same files, also when the new part's files are game data, which the hash leaves out.
        NeckSeamSource modModel = ModSource(FaceModelPath, "Face Mod") with { Sha256 = "11" };
        NeckSeamSource gameBrows = GameSource(BrowsMaterialPath) with { Sha256 = "44" };
        Require(FaceAutomationState.SourceHash([modModel], FaceParts.Skin) == FaceAutomationState.SourceHash([modModel]) &&
                FaceAutomationState.SourceHash([modModel, gameBrows]) == FaceAutomationState.SourceHash([modModel]),
            "the skin alone keeps the hash it had, and game data beside a mod file doesn't change it");
        Require(FaceAutomationState.SourceHash([modModel, gameBrows], FaceParts.Skin | FaceParts.Brows) != FaceAutomationState.SourceHash([modModel]) &&
                FaceAutomationState.SourceHash([modModel, gameBrows], FaceParts.Brows) != FaceAutomationState.SourceHash([modModel, gameBrows], FaceParts.Skin | FaceParts.Brows),
            "ticking the brows changes the hash although their files are game data");
        // A discard marks the face by its skin's files, so it stays alone whatever is ticked afterwards, until Cleared.
        var state = new FaceAutomationState();
        var skin = FaceAutomationState.SourceHash([modModel]);
        var withBrows = FaceAutomationState.SourceHash([modModel, gameBrows], FaceParts.Skin | FaceParts.Brows);
        state.Handled(FaceModelPath, skin);
        Require(state.ShouldRun(FaceModelPath, withBrows, skin), "a face only looked at runs again once the brows are ticked");
        state.LeftAlone(FaceModelPath, skin);
        Require(!state.ShouldRun(FaceModelPath, withBrows, skin) && !state.ShouldRun(FaceModelPath, FaceAutomationState.SourceHash([modModel, gameBrows], FaceParts.Brows), skin),
            "a discarded face stays alone when other parts are ticked");
        state.Cleared(FaceModelPath);
        Require(state.ShouldRun(FaceModelPath, withBrows, skin), "Make asymmetric lets it run again");
    }

    // ---- Preview plan ---------------------------------------------------------------------------------

    private const string FaceModelPath = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
    private const string FaceMaterialPath = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
    private const string TextureFolder = "chara/human/c0801/obj/face/f0002/texture/";
    private static readonly string[] FaceTextures =
        [TextureFolder + "c0801f0002_fac_base.tex", TextureFolder + "c0801f0002_fac_norm.tex", TextureFolder + "c0801f0002_fac_mask.tex"];

    /// <summary>
    /// A captured face: <paramref name="model"/> (the split model by default), a fac_a material whose
    /// diffuse, normal and mask samplers read <paramref name="textures"/> (texture flags <paramref name="flags"/>),
    /// 8x16 one-side textures with red 40, 80 and 120, and every file from Face Mod.
    /// </summary>
    private static (NeckSeamModelInput Face, Dictionary<string, NeckSeamSource> Sources) Captured(string[]? textures = null, ushort[]? flags = null, byte[]? model = null)
    {
        textures ??= FaceTextures;
        var material = NeckSeamScenarios.Material(textures, [(SkinMaterial.SkinTypeKey, SkinMaterial.SkinTypeFace)], []);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < textures.Length; i++)
        {
            var flag = flags?[i] ?? 0;
            BinaryPrimitives.WriteUInt16LittleEndian(material.AsSpan(18 + i * 4), flag);
            files.TryAdd(PathRules.Dx11TexturePath(textures[i], flag), ColumnTexture(_ => 40 * (i + 1), 8, 16));
        }
        var face = new NeckSeamModelInput(FaceModelPath, model ?? FaceModelBuilder.Build(SplitModel(faceData: false)),
            [new NeckSeamMaterialInput(FaceMaterialPath, material, files)]);
        var sources = new Dictionary<string, NeckSeamSource>(StringComparer.OrdinalIgnoreCase)
        {
            [FaceModelPath] = ModSource(FaceModelPath, "Face Mod"),
            [FaceMaterialPath] = ModSource(FaceMaterialPath, "Face Mod"),
        };
        foreach (var path in files.Keys)
            sources[path] = ModSource(path, "Face Mod");
        return (face, sources);
    }

    private static NeckSeamSource ModSource(string gamePath, string mod) => new()
    {
        GamePath = gamePath, ActualPath = @"C:\Mods\" + mod + @"\" + gamePath.Replace('/', '\\'), State = ResourceSourceState.LoadedMod,
        ModName = mod, ModDirectory = mod, RelativePath = gamePath, Sha256 = "AB",
    };

    private static NeckSeamSource GameSource(string gamePath) => new()
    {
        GamePath = gamePath, ActualPath = gamePath, State = ResourceSourceState.GameData, Sha256 = "AB",
    };

    private static FaceAsymmetryPlan? Plan(NeckSeamModelInput face, IReadOnlyDictionary<string, NeckSeamSource> sources, string label)
    {
        var check = FaceAsymmetryPlanner.Check(face, new HashSet<string>(StringComparer.OrdinalIgnoreCase), sources);
        Require(check.Kind == FaceCheckKind.Ready && check.Plan is not null, $"{label} (got {check.Kind}: {check.Reason})");
        return check.Plan;
    }

    private static void PlannerBuildsFiles()
    {
        var (face, sources) = Captured();
        if (Plan(face, sources, "a mirrored face with a fac_a material is ready") is not { } plan)
            return;
        Require(plan.ModelPath == FaceModelPath, "the plan names the face model");
        Require(plan.Textures.Count == 3 && plan.Textures.All(j => j.Image.Width == 16 && j.Image.Height == 16 && j.MaterialPath == FaceMaterialPath) &&
                plan.Textures.Select(j => j.GamePath).SequenceEqual(FaceTextures) &&
                plan.Textures.Select(j => j.Kind).SequenceEqual(["face diffuse texture", "face normal texture", "face mask texture"]),
            "each texture becomes a job twice as wide, at its own path");
        bool Red(FaceTextureJob job, Func<int, byte> expected) => Enumerable.Range(0, 16).All(y => Enumerable.Range(0, 16).All(x => job.Image.Rgba[(y * 16 + x) * 4] == expected(x)));
        var normal = plan.Textures.FirstOrDefault(j => j.Sampler == SkinMaterial.NormalSampler);
        var diffuse = plan.Textures.FirstOrDefault(j => j.Sampler == SkinMaterial.DiffuseSampler);
        Require(normal is not null && Red(normal, x => (byte)(x < 8 ? 255 - 80 : 80)), "the normal map's left half has red inverted");
        Require(diffuse is not null && Red(diffuse, _ => 40), "the diffuse texture's left half is a plain copy");
        Require(SkinModel.Read(plan.Model).MeshesOf(FaceMaterial).Select(m => m.Positions.Length).SequenceEqual([7, 4]), "the plan's model is the split model");

        var wide = new Dictionary<string, byte[]>(face.Materials[0].Textures, StringComparer.OrdinalIgnoreCase);
        var texture = wide[FaceTextures[1]].ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(texture.AsSpan(8), 3000);
        BinaryPrimitives.WriteUInt16LittleEndian(texture.AsSpan(10), 6000);
        wide[FaceTextures[1]] = texture;
        var refused = FaceAsymmetryPlanner.Check(face with { Materials = [face.Materials[0] with { Textures = wide }] }, new HashSet<string>(), sources);
        Require(refused.Kind == FaceCheckKind.Unsupported && refused.Reason == FaceAsymmetryPlanner.TooWideReason && refused.Plan is null,
            "a texture that would be wider than 4096 is refused");
    }

    private static void MainMaterialIsFaceSkin()
    {
        var (face, sources) = Captured();
        // A _fac_a material that isn't face skin comes first: the main material is the face skin one after it.
        string[] otherTextures = [TextureFolder + "v0002_fac_base.tex", TextureFolder + "v0002_fac_norm.tex", TextureFolder + "v0002_fac_mask.tex"];
        var other = new NeckSeamMaterialInput("chara/human/c0801/obj/face/f0002/material/v0002/mt_c0801f0002_fac_a.mtrl",
            NeckSeamScenarios.Material(otherTextures, [(SkinMaterial.SkinTypeKey, SkinMaterial.SkinTypeBody)], []), new Dictionary<string, byte[]>());
        var both = face with { Materials = [other, face.Materials[0]] };
        Require(ReferenceEquals(FaceAsymmetryPlanner.MainMaterial(both), face.Materials[0]), "the main material is the first _fac_a material that is face skin");
        Require(FaceAsymmetryPlanner.MainMaterial(face with { Materials = [other] }) is null, "a face with no face skin _fac_a material has no main material");
        if (Plan(both, sources, "a face with a non-skin _fac_a material first is ready") is { } plan)
            Require(plan.Textures.All(j => j.MaterialPath == FaceMaterialPath), "the plan widens the main material's textures");
    }

    /// <summary> The mappings of a mod whose meta.json is <paramref name="meta"/>, read the way the service reads them. </summary>
    private static InstantEdit.Services.PenumbraMods.ModMetadata.ModMappings Mappings(string meta)
    {
        var root = Path.Combine(Path.GetTempPath(), "ie-face-asymmetry-options-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "meta.json"), meta);
            return InstantEdit.Services.PenumbraMods.ModMetadata.ReadModMappings(root);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary> A FileVersion 4 meta.json with one group "Face" of options, each option's files as (game path, mod-relative file). </summary>
    private static string Meta(params (string Name, string Id, (string GamePath, string File)[] Files)[] options)
    {
        string Files((string GamePath, string File)[] files) => string.Join(", ", files.Select(f => $"\"{f.GamePath}\": \"{f.File}\""));
        var list = string.Join(", ", options.Select(o => $"{{ \"Name\": \"{o.Name}\", \"Id\": \"{o.Id}\", \"Files\": {{ {Files(o.Files)} }} }}"));
        return "{ \"FileVersion\": 4, \"Name\": \"Face Mod\", \"DefaultData\": { \"Files\": {} }, " +
               $"\"Groups\": [ {{ \"Name\": \"Face\", \"Id\": \"4d7e2a91-3f6b-4c08-b5e1-9a2c7d3f8e16\", \"Type\": \"Single\", \"Options\": [ {list} ] }} ] }}";
    }

    private static void OptionWarnings()
    {
        const string smoothModel = "smooth/c0801f0002_fac.mdl", smoothMaterial = "smooth/mt_c0801f0002_fac_a.mtrl";
        var smooth = ("Smooth", "b2c84f17-6e3a-4d95-a0f8-2c7e1b5d9a43", new[] { (FaceModelPath, smoothModel), (FaceMaterialPath, smoothMaterial) });
        var freckles = ("Freckles", "e9a13c62-8b4f-4f71-9d2e-6c0b3a7f5e28", new[] { (FaceModelPath, "freckles/c0801f0002_fac.mdl"), (FaceMaterialPath, smoothMaterial) });
        var scars = ("Scars", "71f5d0b8-2a9c-4e36-8f14-d3b6e9a2c057", new[] { (FaceMaterialPath, "scars/mt_c0801f0002_fac_a.mtrl") });
        (string, string?)[] drawn = [(FaceModelPath, smoothModel), (FaceMaterialPath, smoothMaterial)];

        Require(FaceAsymmetryPlanner.OptionWarnings("Face Mod", drawn, Mappings(Meta(smooth))).Count == 0, "a mod whose options all use the drawn files needs no warning");
        var others = FaceAsymmetryPlanner.OptionWarnings("Face Mod", drawn, Mappings(Meta(smooth, freckles, scars)));
        Require(others.Count == 0, $"other options that map the face's model or material to other files give no warning (got {string.Join(" | ", others)})");
        // A game-data model with this mod's material, and an option that maps another model at its path.
        var plain = ("Plain", "c46a9e03-5d1b-4b8f-92e7-0f3a6c8d1b54", new[] { (FaceMaterialPath, smoothMaterial) });
        var sculpted = ("Sculpted", "8e0b7f25-c3d9-4a16-b4f2-5a9d1e6c3f70", new[] { (FaceModelPath, "sculpted/c0801f0002_fac.mdl") });
        var vanillaModel = FaceAsymmetryPlanner.OptionWarnings("Face Mod", [(FaceModelPath, null), (FaceMaterialPath, smoothMaterial)], Mappings(Meta(plain, sculpted)));
        Require(vanillaModel.Count == 0, $"with a game-data model, another option's model gives no warning (got {string.Join(" | ", vanillaModel)})");

        const string otherFace = "chara/human/c0801/obj/face/f0003/model/c0801f0003_fac.mdl";
        var shared = ("Smooth", "b2c84f17-6e3a-4d95-a0f8-2c7e1b5d9a43", new[] { (FaceModelPath, smoothModel), (FaceMaterialPath, smoothMaterial), (otherFace, smoothModel) });
        var reused = FaceAsymmetryPlanner.OptionWarnings("Face Mod", drawn, Mappings(Meta(shared)));
        Require(reused.SequenceEqual(["Face Mod: c0801f0002_fac.mdl is also used for other faces."]),
            $"a drawn file the mod also maps to another face is named (got {string.Join(" | ", reused)})");
    }

    private static void PlannerKeepsDx11Names()
    {
        var (face, sources) = Captured(flags: [0, 0x8000, 0]);
        if (Plan(face, sources, "a face with a dx11 normal map is ready") is not { } plan)
            return;
        var normal = plan.Textures.FirstOrDefault(j => j.Sampler == SkinMaterial.NormalSampler);
        Require(normal is not null && normal.GamePath == TextureFolder + "--c0801f0002_fac_norm.tex",
            "a dx11 texture is widened at the -- path the game requests");
    }

    private static void SharedTextureMirroredOnce()
    {
        var (face, sources) = Captured([FaceTextures[0], FaceTextures[1], FaceTextures[0]]);
        if (Plan(face, sources, "a face whose diffuse and mask share a texture is ready") is not { } plan)
            return;
        Require(plan.Textures.Count == 2 && plan.Textures.Select(j => j.Sampler).SequenceEqual([SkinMaterial.DiffuseSampler, SkinMaterial.NormalSampler]),
            "a texture two samplers read is widened once");
    }

    private static void RecordsAnchors()
    {
        var (face, captured) = Captured();
        if (Plan(face, captured, "the anchors' face is ready") is not { } plan)
            return;
        var encoded = plan.Textures.ToDictionary(j => j.GamePath, _ => new byte[] { 1, 2, 3 }, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, NeckSeamSource> Sources(string? modelMod, string? textureMod)
        {
            var sources = new Dictionary<string, NeckSeamSource>(StringComparer.OrdinalIgnoreCase)
            {
                [FaceModelPath] = modelMod is null ? GameSource(FaceModelPath) : ModSource(FaceModelPath, modelMod),
            };
            foreach (var path in FaceTextures)
                sources[path] = textureMod is null ? GameSource(path) : ModSource(path, textureMod);
            return sources;
        }
        // Each record as (new file, source game path, source mod folder): the model, then the three textures.
        string Describe(List<PreviewModFile> records) => string.Join(" | ", records.Select(r => $"{r.NewFile} {r.Source.GamePath} {r.Source.ModDirectory}"));
        bool Is(PreviewModFile record, bool newFile, string sourcePath, string mod)
            => record.NewFile == newFile && record.Source.GamePath == sourcePath && record.Source.ModDirectory == mod;
        // As the service warns on apply: from the records, each naming where its file lands.
        IReadOnlyList<string> Warnings(List<PreviewModFile> records) => FaceAsymmetryPlanner.Warnings(records[0].Source, records.Skip(1).Select(r => r.Source));

        var same = FaceAsymmetryPlanner.Records(plan, encoded, Sources("Face Mod", "Face Mod"));
        Require(same.Count == 4 && Is(same[0], false, FaceModelPath, "Face Mod") && same.Skip(1).All(r => Is(r, false, r.GamePath, "Face Mod")),
            $"mod textures are written over their own files ({Describe(same)})");
        Require(same.Select(r => r.GamePath).SequenceEqual([FaceModelPath, .. FaceTextures]) &&
                same.All(r => r.PreviewRelativePath == "Files/" + r.GamePath && r.TextureRewrites.Count == 0) &&
                same.Skip(1).All(r => r.PreviewSha256 == PreviewSource.Hash(new byte[] { 1, 2, 3 })) &&
                same[0].PreviewSha256 == PreviewSource.Hash(plan.Model) && same[0].Kind == "face model" &&
                !same.Any(r => FaceAsymmetryPlanner.IsMaterialKind(r.Kind)),
            "records map the model and each texture at its own path under Files/, hashed, with no rewrites and no material");
        Require(Warnings(same).Count == 0, "textures in the model's mod need no warning");

        var vanillaTextures = FaceAsymmetryPlanner.Records(plan, encoded, Sources("Face Mod", null));
        Require(vanillaTextures.Count == 4 && Is(vanillaTextures[0], false, FaceModelPath, "Face Mod") &&
                vanillaTextures.Skip(1).All(r => Is(r, true, FaceModelPath, "Face Mod")),
            $"game-data textures are added at their own paths beside the mod's model ({Describe(vanillaTextures)})");

        var vanilla = FaceAsymmetryPlanner.Records(plan, encoded, Sources(null, null));
        Require(vanilla.Count == 4 && Is(vanilla[0], false, FaceModelPath, "") && vanilla.Skip(1).All(r => Is(r, false, r.GamePath, "")) &&
                vanilla.All(r => !r.Source.IsModFile),
            $"all game data goes into the fix mod ({Describe(vanilla)})");

        var split = FaceAsymmetryPlanner.Records(plan, encoded, Sources("Face Mod", "Skin Mod"));
        Require(split.Count == 4 && Is(split[0], false, FaceModelPath, "Face Mod") && split.Skip(1).All(r => Is(r, false, r.GamePath, "Skin Mod")),
            $"textures from another mod are written over their files there ({Describe(split)})");
        Require(Warnings(split).Count == 1,
            "textures from another mod warn that it now needs the face model's mod");

        var vanillaModel = FaceAsymmetryPlanner.Records(plan, encoded, Sources(null, "Skin Mod"));
        Require(vanillaModel.Count == 4 && Is(vanillaModel[0], true, FaceTextures[0], "Skin Mod") && vanillaModel.Skip(1).All(r => Is(r, false, r.GamePath, "Skin Mod")),
            $"a game-data model is added beside the mod's first texture ({Describe(vanillaModel)})");
        Require(Warnings(vanillaModel).Count == 0, "a game-data model added to the textures' mod needs no warning");
    }

    private static void RefusesMissingTexture()
    {
        var (face, sources) = Captured();
        var textures = new Dictionary<string, byte[]>(face.Materials[0].Textures, StringComparer.OrdinalIgnoreCase);
        textures.Remove(FaceTextures[2]);
        var check = FaceAsymmetryPlanner.Check(face with { Materials = [face.Materials[0] with { Textures = textures }] }, new HashSet<string>(), sources);
        Require(check.Kind == FaceCheckKind.Unsupported && check.Reason == FaceAsymmetryPlanner.MissingTextureReason && check.Plan is null,
            "a sampler whose texture the capture lacks is refused");
        textures[FaceTextures[2]] = new byte[11];
        check = FaceAsymmetryPlanner.Check(face with { Materials = [face.Materials[0] with { Textures = textures }] }, new HashSet<string>(), sources);
        Require(check.Kind == FaceCheckKind.Unsupported && check.Reason == FaceAsymmetryPlanner.MissingTextureReason && check.Plan is null,
            $"a texture cut off inside its size is refused the same way ({check.Reason})");
    }

    private static void RefusesPreviewSources()
    {
        var (face, sources) = Captured();
        sources[FaceTextures[1]] = ModSource(FaceTextures[1], "IE - Face Asymmetry Preview");
        var check = FaceAsymmetryPlanner.Check(face, new HashSet<string>(["IE - Face Asymmetry Preview"], StringComparer.OrdinalIgnoreCase), sources);
        Require(check.Kind == FaceCheckKind.Unsupported && check.Reason == FaceAsymmetryPlanner.PreviewSourceReason && check.Plan is null,
            "a face whose texture comes from a preview mod is refused");
    }

    private static void AlreadyAsymmetricFace()
    {
        var (face, sources) = Captured(model: SplitFace());
        var check = FaceAsymmetryPlanner.Check(face, new HashSet<string>(), sources);
        Require(check.Kind == FaceCheckKind.Asymmetric && check.Plan is null, $"a face that already has its own sides is Asymmetric (got {check.Kind}: {check.Reason})");
    }

    // ---- Brows and lashes ------------------------------------------------------------------------------

    private const string BrowsMaterial = "/mt_c0801f0002_etc_a.mtrl";
    private const string LashesMaterial = "/mt_c0801f0002_etc_b.mtrl";
    private const string MaterialFolder = "chara/human/c0801/obj/face/f0002/material";
    private const string BrowsMaterialPath = MaterialFolder + BrowsMaterial;
    private static readonly string[] BrowsTextures = [TextureFolder + "c0801f0002_etc_norm.tex", TextureFolder + "c0801f0002_etc_mask.tex"];
    private static readonly Func<int, int, int, float> MirroredU = (_, _, col) => Column(col, 0.01f, 0.45f, 0.9f);
    private static readonly Func<int, int, int, float> SplitU = (side, _, col) => 0.5f + (side == 0 ? 1 : -1) * col * 0.25f;

    /// <summary> A hair.shpk material whose normal and mask samplers read <paramref name="textures"/>. </summary>
    private static byte[] HairMaterial(string[] textures)
    {
        var bytes = NeckSeamScenarios.Material(textures, [], []);
        "hair.shpk"u8.CopyTo(bytes.AsSpan(bytes.AsSpan().IndexOf("skin.shpk"u8)));
        // The builder gives its two samplers the diffuse and normal ids.
        Span<byte> id = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(id, SkinMaterial.NormalSampler);
        var normal = bytes.AsSpan().LastIndexOf(id);
        BinaryPrimitives.WriteUInt32LittleEndian(id, SkinMaterial.DiffuseSampler);
        var diffuse = bytes.AsSpan().LastIndexOf(id);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(normal), SkinMaterial.MaskSampler);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(diffuse), SkinMaterial.NormalSampler);
        return bytes;
    }

    private static FaceMeshSpec StripSpec(string material, Func<int, int, int, float> u, float y)
    {
        var strip = Strip(u, y);
        return new FaceMeshSpec(material, strip.Positions.Select((p, v) => new FaceVertex(p, strip.Uv1[v], Vector2.Zero, strip.RightHanded[v])).ToArray(), strip.Indices, []);
    }

    /// <summary>
    /// A captured face with a skin strip (U from <paramref name="skin"/>) and one strip per hair material of
    /// <paramref name="brows"/>, each reading the brows' normal (red 70) and mask (red 90) textures, 8x8. Every file from Face Mod.
    /// </summary>
    private static (NeckSeamModelInput Face, Dictionary<string, NeckSeamSource> Sources) BrowsCaptured(Func<int, int, int, float> skin,
        params (string Material, Func<int, int, int, float> U)[] brows)
    {
        var meshes = brows.Select((b, i) => StripSpec(b.Material, b.U, 1.70f + i * 0.05f)).Prepend(StripSpec(FaceMaterial, skin, 1.60f)).ToList();
        var (face, sources) = Captured(model: FaceModelBuilder.Build(new FaceModelSpec([new FaceLodSpec(meshes)], FaceData: false)));
        var materials = face.Materials.ToList();
        foreach (var (material, _) in brows)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                [BrowsTextures[0]] = NeckSeamScenarios.Texture(70, 50, 60, 255, 8), [BrowsTextures[1]] = NeckSeamScenarios.Texture(90, 50, 60, 255, 8),
            };
            materials.Add(new NeckSeamMaterialInput(MaterialFolder + material, HairMaterial(BrowsTextures), files));
            sources[MaterialFolder + material] = ModSource(MaterialFolder + material, "Face Mod");
        }
        foreach (var path in BrowsTextures)
            sources[path] = ModSource(path, "Face Mod");
        return (face with { Materials = materials }, sources);
    }

    private static FaceCheck CheckParts(NeckSeamModelInput face, IReadOnlyDictionary<string, NeckSeamSource> sources, FaceParts parts)
        => FaceAsymmetryPlanner.Check(face, new HashSet<string>(StringComparer.OrdinalIgnoreCase), sources, parts);

    private static float UOf(byte[] model, string material, int vertex) => SkinModel.Read(model).MeshesOf(material)[0].Uv1[vertex].X;

    private static void BrowsSplitWithSkin()
    {
        var (face, sources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        var both = CheckParts(face, sources, FaceParts.Skin | FaceParts.Brows);
        Require(both.Kind == FaceCheckKind.Ready && both.Plan is not null, $"a mirrored face with mirrored brows is ready (got {both.Kind}: {both.Reason})");
        if (both.Plan is not { } plan)
            return;
        var browJobs = plan.Textures.Skip(3).ToList();
        Require(plan.Textures.Count == 5 && browJobs.Select(j => j.Kind).SequenceEqual(["brows normal texture", "brows mask texture"]) &&
                browJobs.Select(j => j.GamePath).SequenceEqual(BrowsTextures) &&
                browJobs.All(j => j.MaterialPath == BrowsMaterialPath && j.Image.Width == 16) && plan.Textures.Take(3).All(j => j.MaterialPath == FaceMaterialPath),
            "the brows' normal and mask textures are widened after the skin's, each naming its material");
        bool Red(FaceTextureJob job, Func<int, byte> expected) => Enumerable.Range(0, 16).All(x => job.Image.Rgba[x * 4] == expected(x));
        Require(browJobs.Count == 2 && Red(browJobs[0], x => (byte)(x < 8 ? 255 - 70 : 70)) && Red(browJobs[1], _ => 90),
            "the brows' normal map has red inverted in its mirrored half, the mask is a plain copy");
        Require(Near(UOf(plan.Model, BrowsMaterial, V(0, 1, 2)), 0.95f) && Near(UOf(plan.Model, BrowsMaterial, V(1, 1, 2)), 0.05f) &&
                Near(UOf(plan.Model, FaceMaterial, V(1, 1, 2)), 0.05f),
            "the brows' and the skin's sides each move to their own half");

        var skinOnly = FaceAsymmetryPlanner.Check(face, new HashSet<string>(), sources).Plan;
        Require(skinOnly is not null && skinOnly.Textures.Count == 3 && skinOnly.Textures.All(j => j.MaterialPath == FaceMaterialPath) &&
                Near(UOf(skinOnly.Model, BrowsMaterial, V(1, 1, 2)), 0.9f),
            "with the brows unticked the brows keep their UVs and textures");
        var browsOnly = CheckParts(face, sources, FaceParts.Brows).Plan;
        Require(browsOnly is not null && browsOnly.Textures.Count == 2 && browsOnly.Textures.All(j => j.MaterialPath == BrowsMaterialPath) &&
                Near(UOf(browsOnly.Model, FaceMaterial, V(1, 1, 2)), 0.9f),
            "with the skin unticked only the brows change");
        Require(CheckParts(face, sources, FaceParts.None) is { Kind: FaceCheckKind.Asymmetric, Plan: null }, "no part ticked gives no plan");
    }

    private static void BrowsOnSplitFace()
    {
        // The skin is already split and its textures fit it; the brows still share one UV.
        var (captured, sources) = BrowsCaptured(SplitU, (BrowsMaterial, MirroredU));
        byte[][] fitting = [ColumnTexture(SplitColour), ColumnTexture(SplitNormal), ColumnTexture(SplitColour)];
        var skin = captured.Materials[0] with { Textures = FaceTextures.Select((path, i) => (path, i)).ToDictionary(t => t.path, t => fitting[t.i], StringComparer.OrdinalIgnoreCase) };
        var face = captured with { Materials = [skin, captured.Materials[1]] };
        Require(FaceAsymmetryPlanner.Check(face, new HashSet<string>(), sources).Kind == FaceCheckKind.Asymmetric, "the skin alone needs nothing");
        var check = CheckParts(face, sources, FaceParts.Skin | FaceParts.Brows);
        Require(check.Kind == FaceCheckKind.Ready && check.Plan is not null, $"a split face with mirrored brows is ready (got {check.Kind}: {check.Reason})");
        if (check.Plan is not { } plan)
            return;
        Require(plan.Textures.Count == 2 && plan.Textures.All(j => j.MaterialPath == BrowsMaterialPath),
            "only the brows' textures are in the plan");
        Require(SkinModel.Read(plan.Model).MeshesOf(FaceMaterial)[0].Uv1.SequenceEqual(SkinModel.Read(face.Bytes).MeshesOf(FaceMaterial)[0].Uv1) &&
                Near(UOf(plan.Model, BrowsMaterial, V(1, 1, 2)), 0.05f),
            "the skin's UVs stay as they are while the brows are split");
        var again = CheckParts(face with { Bytes = plan.Model }, sources, FaceParts.Skin | FaceParts.Brows);
        Require(again is { Kind: FaceCheckKind.Asymmetric, Plan: null }, $"once split, the brows are left alone (got {again.Kind}: {again.Reason})");
    }

    private static void AutomaticLeavesModelAlone()
    {
        FaceCheck Auto(NeckSeamModelInput face, IReadOnlyDictionary<string, NeckSeamSource> sources, FaceParts parts = FaceParts.Skin)
            => FaceAsymmetryPlanner.Check(face, new HashSet<string>(StringComparer.OrdinalIgnoreCase), sources, parts, splitModel: false);

        var (mirrored, mirroredSources) = Captured();
        var unsplit = Auto(mirrored, mirroredSources);
        Require(unsplit.Kind == FaceCheckKind.Unsupported && unsplit.Reason == FaceAsymmetryPlanner.UnsplitReason && unsplit.Plan is null,
            $"a face never split is refused without a model split (got {unsplit.Kind}: {unsplit.Reason})");

        var model = SplitFace(sculpt: 0.004f);
        var (split, splitSources) = SplitCaptured([ColumnTexture(OneSide), ColumnTexture(OneSide), ColumnTexture(OneSide)], model: model);
        var textures = Auto(split, splitSources);
        Require(textures.Kind == FaceCheckKind.Ready && textures.Plan is { } plan && plan.Model.SequenceEqual(model) &&
                plan.Textures.Count == 3 && plan.Textures.All(j => j.Image.Width == 16),
            $"a split face's one-side textures are still mirrored, the model kept as it is (got {textures.Kind}: {textures.Reason})");

        // The skin is split with one-side textures; the brows still share one UV and would need the model split.
        var (captured, browsSources) = BrowsCaptured(SplitU, (BrowsMaterial, MirroredU));
        var oneSide = ColumnTexture(OneSide);
        var face = captured with { Materials = [captured.Materials[0] with { Textures = FaceTextures.ToDictionary(p => p, _ => oneSide, StringComparer.OrdinalIgnoreCase) },
            captured.Materials[1]] };
        var skinOnly = Auto(face, browsSources, FaceParts.Skin | FaceParts.Brows);
        Require(skinOnly.Plan is { } skinPlan && skinPlan.Model.SequenceEqual(face.Bytes) && skinPlan.Textures.Count == 3 &&
                skinPlan.Textures.All(j => j.MaterialPath == FaceMaterialPath),
            $"brows that need a split are left alone while the skin's textures go ahead (got {skinOnly.Kind}: {string.Join(" | ", skinOnly.Plan?.Changes ?? [skinOnly.Reason])})");

        var (both, bothSources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        var none = Auto(both, bothSources, FaceParts.Skin | FaceParts.Brows);
        Require(none.Kind == FaceCheckKind.Unsupported && none.Reason == FaceAsymmetryPlanner.UnsplitReason && none.Plan is null,
            $"skin and brows that both need a split are refused (got {none.Kind}: {none.Reason})");
    }

    private static void BrowsRefusedBesideSkin()
    {
        var (face, sources) = BrowsCaptured(MirroredU, (BrowsMaterial, (_, _, col) => Column(col, 0.01f, 0.5f, 1.02f)));
        var alone = CheckParts(face, sources, FaceParts.Brows);
        Require(alone.Kind == FaceCheckKind.Unsupported && alone.Plan is null,
            $"brows reaching outside the texture are refused (got {alone.Kind}: {alone.Reason})");
        var both = CheckParts(face, sources, FaceParts.Skin | FaceParts.Brows);
        Require(both.Kind == FaceCheckKind.Ready && both.Plan is { } plan && plan.Textures.All(j => j.MaterialPath == FaceMaterialPath) &&
                plan.Textures.Count == 3 &&
                Near(UOf(plan.Model, BrowsMaterial, V(1, 1, 2)), 1.02f),
            $"the skin still goes ahead and the brows are left alone (got {both.Kind}: {string.Join(" | ", both.Plan?.Changes ?? [])})");

        // Lashes as a second hair material with textures of their own, reaching outside the texture: the brows are still
        // split, the lashes left as they are.
        var (lashes, mixedSources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU), (LashesMaterial, (_, _, col) => Column(col, 0.01f, 0.5f, 1.02f)));
        var mixed = OwnTextures(lashes, LashesMaterial);
        var brows = CheckParts(mixed, mixedSources, FaceParts.Brows);
        Require(brows.Plan is { } mixedPlan && mixedPlan.Textures.Count == 2 && mixedPlan.Textures.All(j => j.MaterialPath == BrowsMaterialPath) &&
                Near(UOf(mixedPlan.Model, BrowsMaterial, V(1, 1, 2)), 0.05f) && Near(UOf(mixedPlan.Model, LashesMaterial, V(1, 1, 2)), 1.02f),
            $"a hair material that can't be split is left alone beside one that is (got {brows.Kind}: {string.Join(" | ", brows.Plan?.Changes ?? [brows.Reason])})");

        var (mirrored, mirroredSources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        var unread = mirrored with { Materials = [mirrored.Materials[0], mirrored.Materials[1] with { Textures = new Dictionary<string, byte[]>() }] };
        var missing = CheckParts(unread, mirroredSources, FaceParts.Skin | FaceParts.Brows);
        Require(missing.Plan is { } skinPlan && skinPlan.Textures.Count == 3 &&
                Near(UOf(skinPlan.Model, BrowsMaterial, V(1, 1, 2)), 0.9f),
            "brows whose texture can't be read are left alone, UVs included");

        // The other way round: a skin that can't be split leaves the brows their plan.
        float[] plus = [0.7f, 0.1f, 0.4f, 0.9f, 0.3f, 0.6f, 0.2f, 0.8f, 0.5f];
        float[] minus = [0.35f, 0.85f, 0.15f, 0.55f, 0.95f, 0.05f, 0.65f, 0.25f, 0.75f];
        var (noSkin, noSkinSources) = BrowsCaptured((side, row, col) => (side == 0 ? plus : minus)[row * 3 + col], (BrowsMaterial, MirroredU));
        var browsOnly = CheckParts(noSkin, noSkinSources, FaceParts.Skin | FaceParts.Brows);
        Require(browsOnly.Plan is { } browsPlan && browsPlan.Textures.All(j => j.MaterialPath == BrowsMaterialPath),
            $"a refused skin leaves the brows their plan (got {browsOnly.Kind}: {browsOnly.Reason})");
    }

    private static void BrowsWriteFailureLeavesSkin()
    {
        // The brows' sides share their centre vertices, so splitting them inserts duplicates, which a model with a
        // water mesh can't take; the skin needs none.
        var brows = StripSpec(BrowsMaterial, MirroredU, 1.70f);
        var shared = brows with { Indices = brows.Indices.Select(i => i >= 9 && i % 3 == 0 ? i - 9 : i).ToList() };
        var bytes = FaceModelBuilder.Build(new FaceModelSpec([new FaceLodSpec([StripSpec(FaceMaterial, MirroredU, 1.60f), shared])], FaceData: false));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(Tables(bytes).MeshTable - 3 * 60 + 14), 1);
        var (captured, sources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        var face = captured with { Bytes = bytes };
        var alone = CheckParts(face, sources, FaceParts.Brows);
        Require(alone.Kind == FaceCheckKind.Unsupported && alone.Reason == SkinModel.UnknownPartsMessage && alone.Plan is null,
            $"brows the model can't take are refused (got {alone.Kind}: {alone.Reason})");
        var both = CheckParts(face, sources, FaceParts.Skin | FaceParts.Brows);
        Require(both.Plan is { } plan && plan.Textures.All(j => j.MaterialPath == FaceMaterialPath) && plan.Textures.Count == 3 &&
                Near(UOf(plan.Model, FaceMaterial, V(1, 1, 2)), 0.05f) && Near(UOf(plan.Model, BrowsMaterial, V(1, 1, 2)), 0.9f),
            $"brows the model can't take leave the skin its plan (got {both.Kind}: {both.Reason})");
    }

    private static void BrowsShareOneExtent()
    {
        // Two hair materials read the same textures; one uses their whole width, the other half of it.
        var (face, sources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU), (LashesMaterial, (_, _, col) => Column(col, 0.01f, 0.2f, 0.49f)));
        if (CheckParts(face, sources, FaceParts.Brows).Plan is not { } plan)
        {
            Fail("two hair materials sharing their textures are ready");
            return;
        }
        Require(plan.Textures.Count == 2 && plan.Textures.All(j => j.Image.Width == 16) && plan.Textures.Select(j => j.GamePath).SequenceEqual(BrowsTextures),
            "a texture two hair materials read is widened once, at the widest extent, at its own path");
        Require(Near(UOf(plan.Model, LashesMaterial, V(0, 1, 2)), 0.745f) && Near(UOf(plan.Model, BrowsMaterial, V(0, 1, 2)), 0.95f),
            "the material using half the width is split at the shared extent");
    }

    private static void RecordsFollowTheModel()
    {
        var (face, captured) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU));
        if (CheckParts(face, captured, FaceParts.Skin | FaceParts.Brows).Plan is not { } plan)
        {
            Fail("the records' face with brows is ready");
            return;
        }
        var encoded = plan.Textures.ToDictionary(j => j.GamePath, _ => new byte[] { 1 }, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, NeckSeamSource> Sources(string? modelMod, string? skinMod, string? browsMod)
        {
            var sources = new Dictionary<string, NeckSeamSource>(StringComparer.OrdinalIgnoreCase)
            {
                [FaceModelPath] = modelMod is null ? GameSource(FaceModelPath) : ModSource(FaceModelPath, modelMod),
            };
            foreach (var path in FaceTextures)
                sources[path] = skinMod is null ? GameSource(path) : ModSource(path, skinMod);
            foreach (var path in BrowsTextures)
                sources[path] = browsMod is null ? GameSource(path) : ModSource(path, browsMod);
            return sources;
        }
        string Describe(List<PreviewModFile> records) => string.Join(" | ", records.Select(r => $"{r.Kind} {r.NewFile} {r.Source.GamePath} {r.Source.ModDirectory}"));
        bool Is(PreviewModFile record, bool newFile, string sourcePath, string mod)
            => record.NewFile == newFile && record.Source.GamePath == sourcePath && record.Source.ModDirectory == mod;

        // A game-data model and brow textures beside a skin mod's textures: everything lands in the skin mod.
        var skinMod = FaceAsymmetryPlanner.Records(plan, encoded, Sources(null, "Skin Mod", null));
        Require(skinMod.Count == 6 && skinMod[0].Kind == "face model" && Is(skinMod[0], true, FaceTextures[0], "Skin Mod") &&
                skinMod.Skip(1).Take(3).All(r => Is(r, false, r.GamePath, "Skin Mod")) && skinMod.Skip(4).All(r => Is(r, true, FaceTextures[0], "Skin Mod")),
            $"game-data files follow the model into the skin mod ({Describe(skinMod)})");

        // A mod model with game-data textures: every texture is added beside the model.
        var faceMod = FaceAsymmetryPlanner.Records(plan, encoded, Sources("Face Mod", null, null));
        Require(Is(faceMod[0], false, FaceModelPath, "Face Mod") && faceMod.Skip(1).All(r => Is(r, true, FaceModelPath, "Face Mod")),
            $"game-data textures are added beside the mod's model ({Describe(faceMod)})");

        // Textures from mods of their own: written over their files there, and a warning per other mod.
        var apart = FaceAsymmetryPlanner.Records(plan, encoded, Sources("Face Mod", "Skin Mod", "Brow Mod"));
        Require(apart.Skip(1).Take(3).All(r => Is(r, false, r.GamePath, "Skin Mod")) && apart.Skip(4).All(r => Is(r, false, r.GamePath, "Brow Mod")),
            $"each mod texture is written over its own file ({Describe(apart)})");
        Require(FaceAsymmetryPlanner.Warnings(apart[0].Source, apart.Skip(1).Select(r => r.Source))
                    .SequenceEqual(["Skin Mod now needs Face Mod's face model.", "Brow Mod now needs Face Mod's face model."]),
            "each mod with textures written warns that it needs the face model's mod");

        var allGame = FaceAsymmetryPlanner.Records(plan, encoded, Sources(null, null, null));
        Require(allGame.All(r => !r.Source.IsModFile) && allGame.Skip(1).All(r => Is(r, false, r.GamePath, "")),
            $"all game data goes into the fix mod ({Describe(allGame)})");
    }

    /// <summary> The face with the hair material <paramref name="material"/> reading textures of its own instead of the brows'. </summary>
    private static NeckSeamModelInput OwnTextures(NeckSeamModelInput face, string material)
    {
        string[] own = [TextureFolder + "c0801f0002_etc_b_norm.tex", TextureFolder + "c0801f0002_etc_b_mask.tex"];
        var files = own.ToDictionary(p => p, _ => NeckSeamScenarios.Texture(70, 50, 60, 255, 8), StringComparer.OrdinalIgnoreCase);
        return face with
        {
            Materials = face.Materials.Select(m => m.GamePath == MaterialFolder + material ? new NeckSeamMaterialInput(m.GamePath, HairMaterial(own), files) : m).ToList(),
        };
    }

    /// <summary> Widened in place, a texture another material of the face reads would no longer fit that material: its part is refused. </summary>
    private static void SharedTexturesRefusePart()
    {
        var (face, sources) = Captured();
        var other = new NeckSeamMaterialInput(MaterialFolder + "/mt_c0801f0002_fac_b.mtrl",
            NeckSeamScenarios.Material(FaceTextures, [(SkinMaterial.SkinTypeKey, SkinMaterial.SkinTypeBody)], []), new Dictionary<string, byte[]>());
        var skin = FaceAsymmetryPlanner.Check(face with { Materials = [.. face.Materials, other] }, new HashSet<string>(), sources);
        Require(skin.Kind == FaceCheckKind.Unsupported && skin.Reason == FaceAsymmetryPlanner.SharedTextureReason && skin.Plan is null,
            $"a skin whose texture another material reads is refused (got {skin.Kind}: {skin.Reason})");

        // Lashes left alone that read the brows' textures keep the brows as they are; the skin still goes ahead.
        var (mixed, mixedSources) = BrowsCaptured(MirroredU, (BrowsMaterial, MirroredU), (LashesMaterial, (_, _, col) => Column(col, 0.01f, 0.5f, 1.02f)));
        var brows = CheckParts(mixed, mixedSources, FaceParts.Brows);
        Require(brows.Kind == FaceCheckKind.Unsupported && brows.Plan is null,
            $"brows whose textures lashes left alone read are refused (got {brows.Kind}: {brows.Reason})");
        var both = CheckParts(mixed, mixedSources, FaceParts.Skin | FaceParts.Brows);
        Require(both.Plan is { } plan && plan.Textures.All(j => j.MaterialPath == FaceMaterialPath) &&
                Near(UOf(plan.Model, BrowsMaterial, V(1, 1, 2)), 0.9f),
            $"the skin goes ahead and the brows keep their UVs (got {both.Kind}: {string.Join(" | ", both.Plan?.Changes ?? [both.Reason])})");
    }

    // ---- A face already split -------------------------------------------------------------------------

    /// <summary> A face model split this tool's way (+X in U 0.5 to 1, -X its mirror below 0.5), its +X side moved by <paramref name="sculpt"/>. </summary>
    private static byte[] SplitFace(float sculpt = 0, bool swapped = false)
    {
        var strip = Strip((side, _, col) => 0.5f + ((side == 0) != swapped ? 1 : -1) * col * 0.25f);
        var vertices = strip.Positions.Select((p, v) => new FaceVertex(p.X > 0 ? p + new Vector3(sculpt, sculpt, 0) : p, strip.Uv1[v], Vector2.Zero,
            strip.RightHanded[v])).ToArray();
        return FaceModelBuilder.Build(new FaceModelSpec([new FaceLodSpec([new FaceMeshSpec(FaceMaterial, vertices, strip.Indices, [])])], FaceData: false));
    }

    /// <summary> A texture (8x16 by default, a face texture's 1:2) whose red is <paramref name="red"/> of its column. </summary>
    private static byte[] ColumnTexture(Func<int, int> red, int width = 8, int height = 16)
    {
        var header = NeckSeamScenarios.Texture(0, 50, 60, 255, 1);
        var bytes = new byte[80 + width * height * 4];
        header.AsSpan(0, 80).CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        for (var i = 80; i < bytes.Length; i += 4)
        {
            bytes[i] = 60;
            bytes[i + 1] = 50;
            bytes[i + 2] = (byte)red((i - 80) / 4 % width);
            bytes[i + 3] = 255;
        }
        return bytes;
    }

    // One-side: red rises across the texture, on a curve (a straight rise whose ends add up to 255 would mirror as a normal
    // map does). Split: each half mirrors the other; a normal map's mirrored half has red inverted.
    private static readonly Func<int, int> OneSide = x => 20 + 4 * x * x;
    private static readonly Func<int, int> SplitColour = x => 20 + 30 * Math.Min(x, 7 - x);
    private static readonly Func<int, int> SplitNormal = x => x >= 4 ? 40 + 30 * (x - 4) : 255 - (40 + 30 * (3 - x));

    /// <summary> The split face, its material reading <paramref name="paths"/> (base, normal, mask) with the given textures. </summary>
    private static (NeckSeamModelInput Face, Dictionary<string, NeckSeamSource> Sources) SplitCaptured(byte[][] textures, string[]? paths = null, byte[]? model = null)
    {
        paths ??= FaceTextures;
        var (face, sources) = Captured(paths, model: model ?? SplitFace());
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < paths.Length; i++)
            files[paths[i]] = textures[i];
        return (face with { Materials = [face.Materials[0] with { Textures = files }] }, sources);
    }

    private static void TextureLayoutScores()
    {
        double? Score(Func<int, int> red, bool normal = false) => FaceTextureLayout.Score(SeamTextures.Decode(ColumnTexture(red)), normal);
        Require(Score(OneSide) >= FaceTextureLayout.OneSideScore, $"a texture rising across is the one-side layout (score {Score(OneSide)})");
        Require(Score(SplitColour) < 0.05, $"a texture mirrored about its centre is the split layout (score {Score(SplitColour)})");
        Require(Score(SplitNormal, normal: true) < 0.05 && Score(SplitNormal) >= FaceTextureLayout.OneSideScore,
            "a normal map is split when its mirrored half has red inverted, which only counts for normal maps");
        Require(Score(_ => 90) is null, "a plain texture is too even to tell");
        var built = FaceTextureMirror.Build(SeamTextures.Decode(ColumnTexture(OneSide)), 1, normal: true);
        Require(FaceTextureLayout.Score(built, normal: true) < 0.05, "this tool's own mirrored copy scores as split");
    }

    private static void SplitLayoutIsRecognised()
    {
        var sculpted = SkinModel.Read(SplitFace(sculpt: 0.004f)).MeshesOf(FaceMaterial);
        Require(FaceUvLayout.Analyze(sculpted).Kind == FaceLayoutKind.Asymmetric && FaceUvLayout.MirrorsAtCentre(sculpted),
            "a split face whose +X side was sculpted still mirrors its UVs at the centre");
        Require(!FaceUvLayout.MirrorsAtCentre(SkinModel.Read(SplitFace(swapped: true)).MeshesOf(FaceMaterial)),
            "a split face with +X in the left half is another tool's layout");
    }

    private static void SplitFaceTexturesMirrored()
    {
        var model = SplitFace(sculpt: 0.004f);
        var (face, sources) = SplitCaptured([ColumnTexture(OneSide), ColumnTexture(OneSide), ColumnTexture(OneSide)], model: model);
        if (Plan(face, sources, "a split face with one-side textures is ready") is not { } plan)
            return;
        Require(plan.Model.SequenceEqual(model), "the split model is kept as it is");
        Require(plan.Textures.Count == 3 && plan.Textures.All(j => j.Image.Width == 16) && plan.Textures.Select(j => j.GamePath).SequenceEqual(FaceTextures),
            "each one-side texture is mirrored at its own path");
        var records = FaceAsymmetryPlanner.Records(plan, plan.Textures.ToDictionary(j => j.GamePath, _ => new byte[] { 1 }, StringComparer.OrdinalIgnoreCase), sources);
        Require(records.Count == 4 && records[0].PreviewSha256 == PreviewSource.Hash(model) &&
                records.Skip(1).All(r => !r.NewFile && r.Source.GamePath == r.GamePath && r.Source.ModDirectory == "Face Mod"),
            "the model record holds the unchanged model; each texture is written over its own file");

        var (fits, fitsSources) = SplitCaptured([ColumnTexture(SplitColour), ColumnTexture(SplitNormal), ColumnTexture(SplitColour)]);
        var check = FaceAsymmetryPlanner.Check(fits, new HashSet<string>(), fitsSources);
        Require(check.Kind == FaceCheckKind.Asymmetric && check.Plan is null, $"a split face whose textures fit it is left alone (got {check.Kind})");

        var (other, otherSources) = SplitCaptured([ColumnTexture(OneSide), ColumnTexture(OneSide), ColumnTexture(OneSide)], model: SplitFace(swapped: true));
        check = FaceAsymmetryPlanner.Check(other, new HashSet<string>(), otherSources);
        Require(check.Kind == FaceCheckKind.Asymmetric && check.Plan is null, $"another tool's split layout is left alone (got {check.Kind})");

        // This tool's split copies are square: one painted on one side so heavily that it scores one-side stays as it is.
        Func<int, int> painted = x => 20 + x * x;
        var square = ColumnTexture(painted, 16, 16);
        Require(FaceTextureLayout.Score(SeamTextures.Decode(square), false) >= FaceTextureLayout.OneSideScore, "the heavily painted square texture scores one-side");
        var (squareFace, squareSources) = SplitCaptured([square, square, square]);
        check = FaceAsymmetryPlanner.Check(squareFace, new HashSet<string>(), squareSources);
        Require(check.Kind == FaceCheckKind.Asymmetric && check.Plan is null,
            $"a texture that mirroring would make wider than tall is left alone, whatever it scores (got {check.Kind})");
    }

    private static void SplitFaceAsymPathsRewrittenInPlace()
    {
        // A material an earlier version pointed at _asym copies keeps them: they are mirrored where it reads them.
        var paths = FaceTextures.Select(path => path.Replace(".tex", "_asym.tex")).ToArray();
        var (face, sources) = SplitCaptured([ColumnTexture(OneSide), ColumnTexture(OneSide), ColumnTexture(OneSide)], paths);
        if (Plan(face, sources, "a split face whose _asym textures hold one-side images is ready") is not { } plan)
            return;
        Require(plan.Textures.Select(j => j.GamePath).SequenceEqual(paths) && plan.Textures.All(j => j.Image.Width == 16), "each texture is mirrored at its own path");
        var records = FaceAsymmetryPlanner.Records(plan, plan.Textures.ToDictionary(j => j.GamePath, _ => new byte[] { 1 }, StringComparer.OrdinalIgnoreCase), sources);
        Require(records.Skip(1).All(r => !r.NewFile && r.Source.GamePath == r.GamePath && r.Source.ModDirectory == "Face Mod"),
            "a texture mirrored at its own path is written over its own file");
    }

    private static void SplitFaceMixedTextures()
    {
        // The diffuse is one-side, the normal map plain (too even to tell, so it follows the diffuse), the mask already split.
        var (face, sources) = SplitCaptured([ColumnTexture(OneSide), ColumnTexture(_ => 128), ColumnTexture(SplitColour)]);
        if (Plan(face, sources, "a split face with one one-side texture is ready") is not { } plan)
            return;
        Require(plan.Textures.Select(j => j.Sampler).SequenceEqual([SkinMaterial.DiffuseSampler, SkinMaterial.NormalSampler]),
            "the one-side texture and the plain one are mirrored; the split mask is left");
        Require(plan.Textures.Select(j => j.GamePath).SequenceEqual([FaceTextures[0], FaceTextures[1]]),
            "the mirrored textures keep their paths");
    }

    private static void SplitFaceTexturesStillOneSide()
    {
        // The skin seam check skips the textures of a face in this state: its UVs read the wrong places in them.
        var oneSide = ColumnTexture(OneSide);
        Require(FaceAsymmetryPlanner.TexturesStillOneSide(SplitCaptured([oneSide, oneSide, oneSide]).Face),
            "a split face with one-side textures still needs them mirrored");
        Require(!FaceAsymmetryPlanner.TexturesStillOneSide(SplitCaptured([ColumnTexture(SplitColour), ColumnTexture(SplitNormal), ColumnTexture(SplitColour)]).Face),
            "a split face whose textures fit it doesn't");
        Require(!FaceAsymmetryPlanner.TexturesStillOneSide(SplitCaptured([oneSide, oneSide, oneSide], model: SplitFace(swapped: true)).Face),
            "another tool's split layout isn't judged");
        var unsplit = Captured().Face;
        Require(!FaceAsymmetryPlanner.TexturesStillOneSide(unsplit with { Materials = [unsplit.Materials[0] with
                { Textures = FaceTextures.ToDictionary(p => p, _ => oneSide, StringComparer.OrdinalIgnoreCase) }] }),
            "a face not split yet reads one-side textures as made");
        var square = ColumnTexture(x => 20 + x * x, 16, 16);
        Require(!FaceAsymmetryPlanner.TexturesStillOneSide(SplitCaptured([square, square, square]).Face),
            "a split texture painted on one side isn't one-side");
    }

    /// <summary> An image whose texel (x, y) is (x, y, x + y, 200 + x). </summary>
    private static SeamImage Image(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                new[] { (byte)(10 * x), (byte)(10 * y), (byte)(x + y), (byte)(200 + x) }.CopyTo(rgba, (y * width + x) * 4);
        return new SeamImage(width, height, rgba);
    }

    private static byte[] Texel(SeamImage image, int x, int y) => image.Rgba.AsSpan((y * image.Width + x) * 4, 4).ToArray();

    private static void MirrorDoublesWidth()
    {
        var source = Image(4, 8);
        var mirrored = FaceTextureMirror.Build(source, 1, normal: false);
        Require(mirrored.Width == 8 && mirrored.Height == 8, "extent 1 doubles the width and keeps the height");
        if (mirrored.Width != 8 || mirrored.Height != 8)
            return;
        var all = Enumerable.Range(0, 8).SelectMany(y => Enumerable.Range(0, 4).Select(x => (x, y))).ToList();
        Require(all.All(p => Texel(mirrored, 4 + p.x, p.y).SequenceEqual(Texel(source, Math.Max(p.x, 1), p.y))), "the right half is the source");
        Require(all.All(p => Texel(mirrored, 3 - p.x, p.y).SequenceEqual(Texel(source, Math.Max(p.x, 1), p.y))), "the left half is the source flipped, alpha included");
        Require(Enumerable.Range(0, 8).All(y => Texel(mirrored, 3, y).SequenceEqual(Texel(source, 1, y)) && Texel(mirrored, 4, y).SequenceEqual(Texel(source, 1, y))),
            "the centre texels repeat source column 1: column 0 lies outside the face's UVs and often holds junk");
    }

    private static void MirrorInvertsNormalRedOnLeftOnly()
    {
        var source = Image(4, 8);
        var mirrored = FaceTextureMirror.Build(source, 1, normal: true);
        if (mirrored.Width != 8)
        {
            Fail("a normal map mirrors to twice the width");
            return;
        }
        var all = Enumerable.Range(0, 8).SelectMany(y => Enumerable.Range(0, 4).Select(x => (x, y))).ToList();
        Require(all.All(p => Texel(mirrored, 4 + p.x, p.y).SequenceEqual(Texel(source, Math.Max(p.x, 1), p.y))), "a normal map's right half is the source, red kept");
        Require(all.All(p =>
        {
            var (left, from) = (Texel(mirrored, 3 - p.x, p.y), Texel(source, Math.Max(p.x, 1), p.y));
            return left[0] == 255 - from[0] && left.AsSpan(1).SequenceEqual(from.AsSpan(1));
        }), "a normal map's left half inverts red only");
    }

    private static void MirrorHalfExtent()
    {
        var source = Image(8, 8);
        var mirrored = FaceTextureMirror.Build(source, 0.5f, normal: false);
        Require(mirrored.Width == 8 && mirrored.Height == 8, "extent 0.5 keeps the source size");
        if (mirrored.Width != 8 || mirrored.Height != 8)
            return;
        var used = Enumerable.Range(0, 8).SelectMany(y => Enumerable.Range(0, 4).Select(x => (x, y))).ToList();
        Require(used.All(p => Texel(mirrored, 4 + p.x, p.y).SequenceEqual(Texel(source, Math.Max(p.x, 1), p.y))), "extent 0.5: the right half is the used columns");
        Require(used.All(p => Texel(mirrored, 3 - p.x, p.y).SequenceEqual(Texel(source, Math.Max(p.x, 1), p.y))), "extent 0.5: the left half is the used columns flipped");
        Reject(() => FaceTextureMirror.Build(source, 0.75f, normal: false), "an extent other than 0.5 or 1 is refused");
    }

    /// <summary> An odd width at extent 0.5 has a column right on the centre line, which isn't on the flipped side. </summary>
    private static void MirrorMiddleColumn()
    {
        var source = Image(5, 3);
        var mirrored = FaceTextureMirror.Build(source, 0.5f, normal: true);
        byte[] Turned(byte[] texel) => [(byte)(255 - texel[0]), texel[1], texel[2], texel[3]];
        Require(mirrored.Width == 5 && Enumerable.Range(0, 3).All(y =>
                Texel(mirrored, 0, y).SequenceEqual(Turned(Texel(source, 2, y))) && Texel(mirrored, 1, y).SequenceEqual(Turned(Texel(source, 1, y))) &&
                Texel(mirrored, 2, y).SequenceEqual(Texel(source, 1, y)) &&
                Texel(mirrored, 3, y).SequenceEqual(Texel(source, 1, y)) && Texel(mirrored, 4, y).SequenceEqual(Texel(source, 2, y))),
            "an odd width at extent 0.5: the middle column keeps its red, only the columns left of it are inverted");
        var thin = Image(1, 3);
        var doubled = FaceTextureMirror.Build(thin, 1, normal: true);
        Require(doubled.Width == 2 && Enumerable.Range(0, 3).All(y => Texel(doubled, 0, y).SequenceEqual(Turned(Texel(thin, 0, y))) && Texel(doubled, 1, y).SequenceEqual(Texel(thin, 0, y))),
            "a source one column wide has no column 0 to skip");
        Require(FaceTextureMirror.Build(thin, 0.5f, normal: true).Rgba.SequenceEqual(thin.Rgba), "one column at extent 0.5 is all centre line");
    }

    /// <summary> The mirror worked out one column at a time, for many widths: which source column a texel takes hangs on the rounding of doubles. </summary>
    private static void MirrorMatchesEachColumn()
    {
        var random = new Random(20261222);
        var wrong = new List<string>();
        foreach (var width in Enumerable.Range(1, 70).Append(341).Append(1000).Append(2048))
        foreach (var extent in new[] { 0.5f, 1f })
        foreach (var normal in new[] { false, true })
        {
            var height = 1 + random.Next(5);
            var rgba = new byte[width * height * 4];
            random.NextBytes(rgba);
            var source = new SeamImage(width, height, rgba);
            var mirrored = FaceTextureMirror.Build(source, extent, normal);
            var ok = mirrored.Height == height && mirrored.Width == (extent == 1f ? 2 * width : width);
            for (var x = 0; ok && x < mirrored.Width; x++)
            {
                var u = (x + 0.5) / mirrored.Width;
                var s = (u < 0.5 ? 0.5 - u : u - 0.5) * 2 * extent;
                var from = Math.Clamp((int)Math.Floor(s * width), Math.Min(1, width - 1), width - 1);
                for (var y = 0; y < height; y++)
                {
                    var expected = Texel(source, from, y);
                    if (normal && u < 0.5)
                        expected[0] = (byte)(255 - expected[0]);
                    ok &= Texel(mirrored, x, y).SequenceEqual(expected);
                }
            }
            if (!ok)
                wrong.Add($"{width} at {extent}{(normal ? ", normal" : "")}");
        }
        Require(wrong.Count == 0, $"each column of the mirror comes from the source column its centre falls on ({string.Join("; ", wrong)})");
    }

    /// <summary> An uncompressed 2D .tex with every mip level, pixel (x, y) of level m = (seed + m, x, y, 255) in BGRA. </summary>
    private static byte[] Tex(int width, int height, int mips, byte seed)
    {
        var sizes = Enumerable.Range(0, mips).Select(m => Math.Max(1, width >> m) * Math.Max(1, height >> m) * 4).ToArray();
        var bytes = new byte[80 + sizes.Sum()];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), TextureFiles.Uncompressed);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        bytes[14] = (byte)mips;
        var offset = 80;
        for (var m = 0; m < mips; m++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + m * 4), (uint)offset);
            int w = Math.Max(1, width >> m), h = Math.Max(1, height >> m);
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                    new[] { (byte)(seed + m), (byte)x, (byte)y, (byte)255 }.CopyTo(bytes, offset + (y * w + x) * 4);
            offset += sizes[m];
        }
        return bytes;
    }

    private static byte[] TexPixel(byte[] tex, int mip, int x, int y)
    {
        var width = Math.Max(1, BinaryPrimitives.ReadUInt16LittleEndian(tex.AsSpan(8)) >> mip);
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(tex.AsSpan(28 + mip * 4));
        return tex.AsSpan(offset + (y * width + x) * 4, 4).ToArray();
    }

    private static void KeepHalfCopiesBlocks()
    {
        var original = Tex(4, 4, 3, seed: 100);
        var encoded = Tex(8, 4, 3, seed: 10);
        byte[] result;
        try
        {
            result = TextureFiles.KeepHalf(original, encoded, 4);
        }
        catch (Exception e)
        {
            Fail($"KeepHalf copies an uncompressed original into a wider texture (threw {e.GetType().Name}: {e.Message})");
            return;
        }
        Require(result.Length == encoded.Length && result.AsSpan(0, 80).SequenceEqual(encoded.AsSpan(0, 80)), "KeepHalf keeps the wider texture's header and size");
        foreach (var (mip, w, h) in new[] { (0, 4, 4), (1, 2, 2) })
        {
            var cells = Enumerable.Range(0, h).SelectMany(y => Enumerable.Range(0, w).Select(x => (x, y))).ToList();
            Require(cells.Where(p => p.x > 0).All(p => TexPixel(result, mip, w + p.x, p.y).SequenceEqual(TexPixel(original, mip, p.x, p.y))),
                $"mip {mip}'s right half holds the original's pixels");
            Require(cells.Where(p => p.x == 0).All(p => TexPixel(result, mip, w, p.y).SequenceEqual(TexPixel(encoded, mip, w, p.y))),
                $"mip {mip}'s centre column keeps the re-encode, without the original's column 0");
            Require(cells.All(p => TexPixel(result, mip, p.x, p.y).SequenceEqual(TexPixel(encoded, mip, p.x, p.y))),
                $"mip {mip}'s left half is untouched");
        }
    }

    private static void KeepHalfRejectsMismatch()
    {
        var encoded = Tex(8, 8, 3, seed: 10);
        var result = TextureFiles.KeepHalf(Tex(4, 4, 3, seed: 100), encoded, 4);
        Require(result.SequenceEqual(encoded), "KeepHalf leaves a texture of a different height unchanged");
        var wide = Tex(8, 4, 3, seed: 10);
        Require(TextureFiles.KeepHalf(Bc1Tex(4, 4, 3, seed: 100), wide, 4).SequenceEqual(wide), "KeepHalf leaves a texture of another format unchanged");
        var same = Tex(4, 4, 3, seed: 10);
        Require(TextureFiles.KeepHalf(Tex(4, 4, 3, seed: 100), same, 0).SequenceEqual(same), "KeepHalf leaves a texture no wider than the original unchanged");
        Require(TextureFiles.KeepHalf(Tex(4, 4, 3, seed: 100), wide, -4).SequenceEqual(wide), "KeepHalf leaves the texture unchanged for a negative offset");
    }

    /// <summary> A BC1 2D .tex with every mip level, block (bx, by) of level m = (seed, m, bx, by, 1, 2, 3, 4). </summary>
    private static byte[] Bc1Tex(int width, int height, int mips, byte seed)
    {
        static int Blocks(int pixels) => Math.Max(1, (pixels + 3) / 4);
        var sizes = Enumerable.Range(0, mips).Select(m => Blocks(Math.Max(1, width >> m)) * Blocks(Math.Max(1, height >> m)) * 8).ToArray();
        var bytes = new byte[80 + sizes.Sum()];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)Lumina.Data.Files.TexFile.TextureFormat.BC1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        bytes[14] = (byte)mips;
        var offset = 80;
        for (var m = 0; m < mips; m++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + m * 4), (uint)offset);
            int blocksX = Blocks(Math.Max(1, width >> m)), blocksY = Blocks(Math.Max(1, height >> m));
            for (var by = 0; by < blocksY; by++)
                for (var bx = 0; bx < blocksX; bx++)
                    new byte[] { seed, (byte)m, (byte)bx, (byte)by, 1, 2, 3, 4 }.CopyTo(bytes, offset + (by * blocksX + bx) * 8);
            offset += sizes[m];
        }
        return bytes;
    }

    private static byte[] Bc1Block(byte[] tex, int mip, int bx, int by)
    {
        var blocksX = Math.Max(1, (Math.Max(1, BinaryPrimitives.ReadUInt16LittleEndian(tex.AsSpan(8)) >> mip) + 3) / 4);
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(tex.AsSpan(28 + mip * 4));
        return tex.AsSpan(offset + (by * blocksX + bx) * 8, 8).ToArray();
    }

    private static void KeepHalfCopiesBc1Blocks()
    {
        var original = Bc1Tex(8, 8, 4, seed: 100);
        var encoded = Bc1Tex(16, 8, 4, seed: 10);
        byte[] result;
        try
        {
            result = TextureFiles.KeepHalf(original, encoded, 8);
        }
        catch (Exception e)
        {
            Fail($"KeepHalf copies a BC1 original into a wider texture (threw {e.GetType().Name}: {e.Message})");
            return;
        }
        Require(result.Length == encoded.Length && result.AsSpan(0, 80).SequenceEqual(encoded.AsSpan(0, 80)), "KeepHalf keeps the wider BC1 texture's header and size");
        var mip0 = Enumerable.Range(0, 2).SelectMany(by => Enumerable.Range(0, 2).Select(bx => (bx, by))).ToList();
        Require(Enumerable.Range(0, 2).All(by => Bc1Block(result, 0, 3, by).SequenceEqual(Bc1Block(original, 0, 1, by))) &&
                mip0.All(b => Bc1Block(result, 0, b.bx, b.by).SequenceEqual(Bc1Block(encoded, 0, b.bx, b.by))),
            "BC1 mip 0: the original's second block column lands at block column 3, the left half is untouched");
        Require(Enumerable.Range(0, 2).All(by => Bc1Block(result, 0, 2, by).SequenceEqual(Bc1Block(encoded, 0, 2, by))),
            "BC1 mip 0: the blocks at the centre keep the re-encode, without the original's column 0");
        var mip1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(28 + 4));
        Require(result.AsSpan(mip1).SequenceEqual(encoded.AsSpan(mip1)), "BC1 mips 1 to 3 (one block or less wide) keep the re-encode");
    }

    private static void KeepHalfSkipsLevelsWithoutColumns()
    {
        // 2 x 4 into 4 x 4 at 2: mip 1 is one pixel wide, the centre column; mip 2 of the original is less than a pixel wide.
        var original = Tex(2, 4, 3, seed: 100);
        var encoded = Tex(4, 4, 3, seed: 10);
        var result = TextureFiles.KeepHalf(original, encoded, 2);
        Require(Enumerable.Range(0, 2).All(y => TexPixel(result, 1, 1, y).SequenceEqual(TexPixel(encoded, 1, 1, y)) && TexPixel(result, 1, 0, y).SequenceEqual(TexPixel(encoded, 1, 0, y))),
            "a one-pixel-wide mip keeps the re-encode");
        Require(TexPixel(result, 2, 0, 0).SequenceEqual(TexPixel(encoded, 2, 0, 0)), "the smallest mip, narrower than a pixel in the original, keeps the re-encode");

        // 2 x 4 into 8 x 4 at 3: mip 1's offset is half a pixel, so it keeps the re-encode.
        var wide = Tex(8, 4, 3, seed: 10);
        var odd = TextureFiles.KeepHalf(original, wide, 3);
        Require(Enumerable.Range(0, 4).All(y => TexPixel(odd, 0, 3, y).SequenceEqual(TexPixel(wide, 0, 3, y)) && TexPixel(odd, 0, 4, y).SequenceEqual(TexPixel(original, 0, 1, y))),
            "mip 0 lands at an odd offset");
        var mip1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(wide.AsSpan(28 + 4));
        Require(odd.AsSpan(mip1).SequenceEqual(wide.AsSpan(mip1)), "a mip whose offset isn't a whole pixel keeps the re-encode");
    }

    private static void MeshesOfReadsEveryLod()
    {
        FaceVertex[] face0 =
        [
            new(new Vector3(-0.02f, 1.60f, 0.05f), new Vector2(0.10f, 0.20f), new Vector2(0.5f, 0.5f), true),
            new(new Vector3(-0.01f, 1.61f, 0.06f), new Vector2(0.25f, 0.30f), new Vector2(0.5f, 0.5f), true),
            new(new Vector3(0.00f, 1.62f, 0.07f), new Vector2(0.50f, 0.40f), new Vector2(0.5f, 0.5f), false),
            new(new Vector3(0.01f, 1.61f, 0.06f), new Vector2(0.75f, 0.30f), new Vector2(0.5f, 0.5f), false),
            new(new Vector3(0.02f, 1.60f, 0.05f), new Vector2(0.90f, 0.20f), new Vector2(0.5f, 0.5f), true),
            new(new Vector3(0.01f, 1.61f, 0.06f), new Vector2(0.75f, 0.31f), new Vector2(0.5f, 0.5f), false),
        ];
        int[] face0Indices = [0, 1, 2, 2, 1, 3, 3, 4, 2];
        (ushort At, ushort Vertex)[] face0Shape = [(5, 5)];
        FaceVertex[] iris =
        [
            new(new Vector3(-0.03f, 1.63f, 0.06f), new Vector2(0.1f, 0.1f), Vector2.Zero, true),
            new(new Vector3(-0.02f, 1.63f, 0.06f), new Vector2(0.2f, 0.1f), Vector2.Zero, true),
            new(new Vector3(-0.025f, 1.64f, 0.06f), new Vector2(0.15f, 0.2f), Vector2.Zero, true),
        ];
        FaceVertex[] face1 =
        [
            new(new Vector3(-0.02f, 1.60f, 0.05f), new Vector2(0.15f, 0.20f), Vector2.Zero, false),
            new(new Vector3(0.02f, 1.60f, 0.05f), new Vector2(0.85f, 0.20f), Vector2.Zero, true),
            new(new Vector3(0.00f, 1.62f, 0.07f), new Vector2(0.50f, 0.40f), Vector2.Zero, true),
        ];
        int[] triangle = [0, 1, 2];
        var bytes = FaceModelBuilder.Build(new FaceModelSpec(
        [
            new FaceLodSpec([new FaceMeshSpec(FaceMaterial, face0, face0Indices, face0Shape), new FaceMeshSpec(IrisMaterial, iris, triangle, [])]),
            new FaceLodSpec([new FaceMeshSpec(FaceMaterial, face1, [2, 1, 0], [(1, 2)])]),
        ], FaceData: true));

        SkinModel model;
        try
        {
            model = SkinModel.Read(bytes);
        }
        catch (Exception e)
        {
            Fail($"a two-LOD face model reads (threw {e.GetType().Name}: {e.Message})");
            return;
        }
        Require(model.Meshes.Count == 2, "SkinModel.Read still reads LOD 0's two meshes of a two-LOD face model");

        var meshes = model.MeshesOf(FaceMaterial.ToUpperInvariant());
        Require(meshes.Count == 2 && meshes[0].Lod == 0 && meshes[1].Lod == 1, "MeshesOf finds the face material's mesh in LOD 0 and LOD 1");
        if (meshes.Count != 2)
            return;
        Require(meshes[0].MeshIndex == 0 && meshes[1].MeshIndex == 2, "MeshesOf reports each mesh's index in the mesh table");
        Require(meshes[0].Positions.Length == 6 && meshes[1].Positions.Length == 3, "MeshesOf reads each LOD's vertex count");
        Require(Matches(meshes[0].Uv1, face0) && Matches(meshes[1].Uv1, face1), "MeshesOf reads UV set 1 from each LOD's own vertex buffer");
        Require(Positions(meshes[0].Positions, face0) && Positions(meshes[1].Positions, face1), "MeshesOf reads positions from each LOD's own vertex buffer");
        Require(meshes[0].RightHanded.SequenceEqual(face0.Select(v => v.RightHanded))
                && meshes[1].RightHanded.SequenceEqual(face1.Select(v => v.RightHanded)), "MeshesOf reads the binormal handedness");
        Require(meshes[0].Indices.SequenceEqual(face0Indices) && meshes[1].Indices.SequenceEqual([2, 1, 0]),
            "MeshesOf reads each mesh's indices from its LOD's index buffer");
        Require(meshes[0].ShapeValues.SequenceEqual([(5, 5)]), "MeshesOf reads the shape value of LOD 0's face mesh");
        Require(meshes[1].ShapeValues.SequenceEqual([(1, 2)]), "a LOD 1 mesh with the same start index reads its own shape value, not LOD 0's");
        var irisMeshes = model.MeshesOf(IrisMaterial);
        Require(irisMeshes.Count == 1 && irisMeshes[0].Indices.SequenceEqual(triangle), "MeshesOf finds the iris mesh after the face mesh in LOD 0");
    }

    // A 2x2-quad strip per side mirrored around X = 0: vertex V(side, row, col), side 0 = +X, 1 = -X,
    // col 0 on the centre line (each side has its own centre vertices). Triangles 0-7 are +X, 8-15 -X.
    private static int V(int side, int row, int col) => side * 9 + row * 3 + col;

    private static FaceMesh Strip(Func<int, int, int, float> u, float y = 1.60f, int lod = 0, int meshIndex = 0)
    {
        var positions = new Vector3[18];
        var uv = new Vector2[18];
        var indices = new List<int>();
        for (var side = 0; side < 2; side++)
        {
            for (var row = 0; row < 3; row++)
                for (var col = 0; col < 3; col++)
                {
                    positions[V(side, row, col)] = new Vector3((side == 0 ? 1 : -1) * col * 0.01f, y + row * 0.01f, 0.05f);
                    uv[V(side, row, col)] = new Vector2(u(side, row, col), 0.1f + row * 0.1f);
                }
            for (var row = 0; row < 2; row++)
                for (var col = 0; col < 2; col++)
                    indices.AddRange([V(side, row, col), V(side, row, col + 1), V(side, row + 1, col),
                        V(side, row, col + 1), V(side, row + 1, col + 1), V(side, row + 1, col)]);
        }
        return new FaceMesh(lod, meshIndex, positions, uv, Enumerable.Repeat(true, 18).ToArray(), indices.ToArray(), []);
    }

    private static float Column(int col, float centre, float middle, float outer) => col == 0 ? centre : col == 1 ? middle : outer;

    private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-5f;

    private static IEnumerable<int> PositionsOf(FaceMesh mesh, int vertex, bool minusSide)
        => Enumerable.Range(0, mesh.Indices.Length).Where(i => mesh.Indices[i] == vertex && (i >= 24 && i < 48) == minusSide);

    private static void MirroredFaceIsSplit()
    {
        var mesh = Strip((_, _, col) => Column(col, 0.01f, 0.45f, 0.9f));
        var layout = FaceUvLayout.Analyze([mesh]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Extent == 1 && layout.Edits.Count == 1, "a mirrored face strip is Mirrored with extent 1");
        if (layout.Edits.Count != 1)
            return;
        var edit = layout.Edits[0];
        Require(Near(edit.Uv1[V(0, 1, 0)].X, 0.505f) && Near(edit.Uv1[V(1, 1, 0)].X, 0.495f), "the centre vertices move to either side of U 0.5");
        Require(Near(edit.Uv1[V(1, 1, 2)].X, 0.05f) && Near(edit.Uv1[V(0, 1, 2)].X, 0.95f), "the outer vertices move to the texture's edges");
        Require(Near(edit.Uv1[V(1, 2, 2)].Y, 0.3f), "V is kept");
        Require(edit.Flip.Select((f, v) => f == v >= 9).All(b => b), "only -X vertices flip their handedness");
        Require(layout.Duplicated == 0 && edit.Repoint.Count == 0 && edit.Uv1.Length == 18, "a split centre line needs no duplicates");
    }

    private static void SharedCentreVertexIsDuplicated()
    {
        var strip = Strip((side, row, col) => side == 0 && row == 1 && col == 0 ? 0.3f : Column(col, 0.01f, 0.45f, 0.9f));
        var shared = V(0, 1, 0);
        // Like the game's faces: +X right-handed, -X left-handed.
        var mesh = strip with
        {
            Indices = strip.Indices.Select(i => i == V(1, 1, 0) ? shared : i).ToArray(),
            RightHanded = Enumerable.Range(0, 18).Select(v => v < 9).ToArray(),
        };
        var layout = FaceUvLayout.Analyze([mesh]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Duplicated == 1, "a centre vertex both sides use gets one duplicate");
        if (layout.Edits.Count != 1 || layout.Duplicated != 1)
            return;
        var edit = layout.Edits[0];
        Require(edit.DuplicateOf.SequenceEqual([shared]) && edit.Uv1.Length == 19 && edit.Flip.Length == 19, "the duplicate is appended after the mesh's vertices");
        Require(Near(edit.Uv1[18].X, 0.5f - 0.3f / 2), "the duplicate takes the -X UV");
        Require(mesh.RightHanded[shared] != edit.Flip[18] && mesh.RightHanded[V(1, 1, 1)] != edit.Flip[V(1, 1, 1)],
            "the duplicate ends with the +X majority's handedness, like the flipped -X vertices");
        Require(Near(edit.Uv1[shared].X, 0.5f + 0.3f / 2) && !edit.Flip[shared], "the original keeps the +X UV");
        var minus = PositionsOf(mesh, shared, minusSide: true).ToList();
        Require(minus.Count > 0 && edit.Repoint.Count == minus.Count && minus.All(i => edit.Repoint.TryGetValue(i, out var to) && to == 18),
            "the -X triangles' index positions point at the duplicate, the +X ones stay");
        Require(Near(edit.Uv1[V(1, 1, 0)].X, 0.01f) && !edit.Flip[V(1, 1, 0)], "a vertex no triangle uses keeps its UV and doesn't flip");
    }

    private static void CentrePlaneTriangleTakesNeighbourSide()
    {
        var strip = Strip((_, _, col) => Column(col, 0.01f, 0.45f, 0.9f));
        // Vertex 18 on the centre plane; triangle 16 lies in X = 0 and shares an edge with a -X triangle,
        // triangle 17 lies in X = 0 with one +X and one -X vertex and shares an edge with triangle 16 only.
        var mesh = strip with
        {
            Positions = [.. strip.Positions, new Vector3(0, 1.605f, 0.06f)],
            Uv1 = [.. strip.Uv1, new Vector2(0.02f, 0.15f)],
            RightHanded = [.. strip.RightHanded, true],
            Indices = [.. strip.Indices, V(1, 0, 0), V(1, 1, 0), 18, 18, V(1, 1, 0), V(0, 1, 0)],
        };
        var layout = FaceUvLayout.Analyze([mesh]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Edits.Count == 1, "a face with centre-plane triangles is Mirrored");
        if (layout.Edits.Count != 1)
            return;
        var edit = layout.Edits[0];
        Require(Near(edit.Uv1[18].X, 0.5f - 0.02f / 2) && edit.Flip[18], "a centre-plane triangle next to a -X triangle gets -X UVs");
        Require(edit.DuplicateOf.SequenceEqual([V(0, 1, 0)]) && edit.Repoint.Count == 1 && edit.Repoint.TryGetValue(53, out var to) && to == 19,
            "a centre-plane triangle that takes -X from its edge neighbour repoints its +X vertex to a duplicate");
    }

    private static void HalfExtentFace()
    {
        var layout = FaceUvLayout.Analyze([Strip((_, _, col) => Column(col, 0.01f, 0.2f, 0.49f))]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Extent == 0.5f && layout.Edits.Count == 1, "a face using U <= 0.5 has extent 0.5");
        if (layout.Edits.Count == 1)
            Require(Near(layout.Edits[0].Uv1[V(0, 1, 1)].X, 0.7f) && Near(layout.Edits[0].Uv1[V(1, 1, 1)].X, 0.3f), "extent 0.5 fills each half of the texture");
    }

    private static void AlreadyAsymmetric()
    {
        var layout = FaceUvLayout.Analyze([Strip((side, _, col) => 0.5f + (side == 0 ? 1 : -1) * col * 0.25f)]);
        Require(layout.Kind == FaceLayoutKind.Asymmetric && layout.Edits.Count == 0, "a face whose sides use separate halves is Asymmetric with no edits");
    }

    private static void NotMirrored()
    {
        float[] plus = [0.7f, 0.1f, 0.4f, 0.9f, 0.3f, 0.6f, 0.2f, 0.8f, 0.5f];
        float[] minus = [0.35f, 0.85f, 0.15f, 0.55f, 0.95f, 0.05f, 0.65f, 0.25f, 0.75f];
        var layout = FaceUvLayout.Analyze([Strip((side, row, col) => (side == 0 ? plus : minus)[row * 3 + col])]);
        Require(layout.Kind == FaceLayoutKind.Unsupported
            && layout.Edits.Count == 0, "a face whose U doesn't follow X is Unsupported");
    }

    private static void TwoMeshesOneExtent()
    {
        var low = Strip((_, _, col) => Column(col, 0.01f, 0.2f, 0.49f));
        var high = Strip((_, _, col) => Column(col, 0.01f, 0.5f, 0.99f), y: 1.70f, meshIndex: 1);
        var lod1 = Strip((_, _, col) => Column(col, 0.01f, 0.2f, 0.49f), lod: 1, meshIndex: 2);
        var layout = FaceUvLayout.Analyze([low, high, lod1]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Extent == 1 && layout.Edits.Count == 3, "two LOD 0 meshes share one extent and LOD 1 gets an edit");
        if (layout.Edits.Count != 3)
            return;
        Require(layout.Edits.Select(e => e.MeshIndex).SequenceEqual([0, 1, 2]), "each edit names its mesh");
        Require(Near(layout.Edits[0].Uv1[V(0, 1, 1)].X, 0.6f) && Near(layout.Edits[1].Uv1[V(0, 1, 2)].X, 0.995f)
            && Near(layout.Edits[2].Uv1[V(1, 1, 1)].X, 0.4f), "every mesh uses extent 1");
    }

    private static void ShapeVertexTakesTriangleSide()
    {
        var strip = Strip((_, _, col) => Column(col, 0.01f, 0.45f, 0.9f));
        // Vertex 18 replaces -X positions of V(1,1,1), vertex 19 replaces +X positions of V(0,1,1).
        var mesh = strip with
        {
            Positions = [.. strip.Positions, strip.Positions[V(1, 1, 1)] + new Vector3(0, 0, 0.001f), strip.Positions[V(0, 1, 1)] + new Vector3(0, 0, 0.001f)],
            Uv1 = [.. strip.Uv1, new Vector2(0.45f, 0.2f), new Vector2(0.45f, 0.2f)],
            RightHanded = [.. strip.RightHanded, true, true],
            ShapeValues = [.. PositionsOf(strip, V(1, 1, 1), minusSide: true).Select(i => (i, 18)), .. PositionsOf(strip, V(0, 1, 1), minusSide: false).Select(i => (i, 19))],
        };
        var layout = FaceUvLayout.Analyze([mesh]);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Duplicated == 0 && layout.Edits.Count == 1, "a face with shape vertices on each side is Mirrored without duplicates");
        if (layout.Edits.Count == 1)
        {
            var edit = layout.Edits[0];
            Require(Near(edit.Uv1[18].X, 0.5f - 0.45f / 2) && edit.Flip[18], "a shape vertex replacing -X positions gets the -X UV and flips");
            Require(Near(edit.Uv1[19].X, 0.5f + 0.45f / 2) && !edit.Flip[19], "a shape vertex replacing +X positions gets the +X UV");
        }

        // Vertex 18 also replaces one +X position, like the game's nose shape keys on a shared centre vertex.
        var both = mesh with { ShapeValues = [.. mesh.ShapeValues, (PositionsOf(strip, V(0, 1, 1), minusSide: false).First(), 18)] };
        var shared = FaceUvLayout.Analyze([both]);
        Require(shared.Kind == FaceLayoutKind.Mirrored && shared.Duplicated == 1 && shared.Edits.Count == 1,
            "a shape vertex replacing positions on both sides gets one duplicate");
        if (shared.Edits.Count != 1 || shared.Duplicated != 1)
            return;
        var split = shared.Edits[0];
        var minus = PositionsOf(strip, V(1, 1, 1), minusSide: true).Select(i => (i, 18)).ToHashSet();
        Require(split.DuplicateOf.SequenceEqual([18]) && Near(split.Uv1[18].X, 0.5f + 0.45f / 2) && Near(split.Uv1[20].X, 0.5f - 0.45f / 2),
            "the shape vertex keeps the +X UV and its duplicate takes the -X UV");
        Require(!split.Flip[18] && both.RightHanded[18] != split.Flip[20], "the shape vertex's duplicate ends with the +X majority's handedness");
        Require(split.ShapeRepoint.Count == minus.Count && minus.All(k => split.ShapeRepoint.TryGetValue(k, out var to) && to == 20) && split.Repoint.Count == 0,
            "exactly the -X shape values naming the shape vertex point at its duplicate");
    }

    private static void SharedShapeVertexIsDuplicated()
    {
        // Vertex 0 is the shared centre vertex; vertex 5, its shape replacement, replaces it on both sides.
        var spec = SplitModel(faceData: true);
        var face0 = spec.Lods[0].Meshes[0];
        var vertices = face0.Vertices.ToArray();
        vertices[5] = vertices[5] with { Position = new Vector3(0, 1.60f, 0.071f), Uv1 = new Vector2(0.30f, 0.20f) };
        var bytes = FaceModelBuilder.Build(new FaceModelSpec([new FaceLodSpec([face0 with { Vertices = vertices, Shape = [(0, 5), (3, 5)] }])], FaceData: true));
        var model = SkinModel.Read(bytes);
        var before = model.MeshesOf(FaceMaterial);
        var layout = FaceUvLayout.Analyze(before);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Edits.Count == 1 && layout.Edits[0].DuplicateOf.SequenceEqual([0, 5]),
            "a shared centre vertex and its shape replacement both get duplicates");
        if (layout.Edits.Count != 1 || layout.Duplicated != 2)
            return;
        Require(layout.Edits[0].ShapeRepoint.Count == 1 && layout.Edits[0].ShapeRepoint[(3, 5)] == 7, "the -X shape value points at the replacement's duplicate");
        try
        {
            var after = SkinModel.Read(model.WithFaceSplit(layout.Edits)).MeshesOf(FaceMaterial);
            Require(after.Count == 1 && after[0].Positions.Length == 8 && after[0].ShapeValues.SequenceEqual([(0, 5), (3, 7)]) && after[0].Indices[3] == 6,
                "after the split the -X shape value names the duplicate and the +X one is unchanged");
            Require(after.Count == 1 && after[0].Positions[7] == before[0].Positions[5] && Near(after[0].Uv1[7].X, 0.5f - 0.3f / 2),
                "the shape replacement's duplicate copies its position and takes the -X UV");
        }
        catch (Exception e)
        {
            Fail($"a face whose shape vertex is used on both sides splits (threw {e.GetType().Name}: {e.Message})");
        }

        var wrong = layout.Edits[0] with { ShapeRepoint = new Dictionary<(int At, int Vertex), int> { [(4, 5)] = 7 } };
        Reject(() => model.WithFaceSplit([wrong]), "a shape re-point that matches no shape value is refused");
    }

    // LOD 0: a face mesh whose centre vertex 0 triangles of both sides use (vertex 5 a shape key's +X
    // replacement), then an iris; LOD 1: a face mesh whose centre vertex both (degenerate) triangles use.
    private static FaceModelSpec SplitModel(bool faceData)
    {
        FaceVertex[] face0 =
        [
            new(new Vector3(0.00f, 1.60f, 0.07f), new Vector2(0.30f, 0.20f), new Vector2(0.11f, 0.12f), true),
            new(new Vector3(0.01f, 1.60f, 0.06f), new Vector2(0.60f, 0.20f), new Vector2(0.21f, 0.22f), true),
            new(new Vector3(0.02f, 1.61f, 0.05f), new Vector2(0.80f, 0.30f), new Vector2(0.31f, 0.32f), true),
            new(new Vector3(-0.01f, 1.60f, 0.06f), new Vector2(0.60f, 0.20f), new Vector2(0.41f, 0.42f), false),
            new(new Vector3(-0.02f, 1.61f, 0.05f), new Vector2(0.80f, 0.30f), new Vector2(0.51f, 0.52f), false),
            new(new Vector3(0.01f, 1.60f, 0.061f), new Vector2(0.60f, 0.20f), new Vector2(0.61f, 0.62f), true),
        ];
        FaceVertex[] iris =
        [
            new(new Vector3(-0.03f, 1.63f, 0.06f), new Vector2(0.1f, 0.1f), new Vector2(0.13f, 0.14f), true),
            new(new Vector3(-0.02f, 1.63f, 0.06f), new Vector2(0.2f, 0.1f), new Vector2(0.23f, 0.24f), true),
            new(new Vector3(-0.025f, 1.64f, 0.06f), new Vector2(0.15f, 0.2f), new Vector2(0.33f, 0.34f), true),
        ];
        FaceVertex[] face1 =
        [
            new(new Vector3(0.00f, 1.60f, 0.07f), new Vector2(0.30f, 0.20f), new Vector2(0.71f, 0.72f), true),
            new(new Vector3(0.02f, 1.61f, 0.05f), new Vector2(0.80f, 0.30f), new Vector2(0.81f, 0.82f), true),
            new(new Vector3(-0.02f, 1.61f, 0.05f), new Vector2(0.80f, 0.30f), new Vector2(0.91f, 0.92f), false),
        ];
        return new FaceModelSpec(
        [
            new FaceLodSpec([new FaceMeshSpec(FaceMaterial, face0, [0, 1, 2, 0, 4, 3], [(1, 5)]), new FaceMeshSpec(IrisMaterial, iris, [0, 1, 2], [])]),
            new FaceLodSpec([new FaceMeshSpec(FaceMaterial, face1, [0, 1, 1, 0, 2, 2], [])]),
        ], faceData);
    }

    private static void FaceSplitRoundTrips() => CheckFaceSplit(faceData: true);

    private static void FaceSplitWithoutFaceData() => CheckFaceSplit(faceData: false);

    private static void CheckFaceSplit(bool faceData)
    {
        var label = faceData ? "with face data" : "without face data";
        var spec = SplitModel(faceData);
        var bytes = FaceModelBuilder.Build(spec);
        var model = SkinModel.Read(bytes);
        var before = model.MeshesOf(FaceMaterial);
        var irisBefore = model.MeshesOf(IrisMaterial);
        var layout = FaceUvLayout.Analyze(before);
        Require(layout.Kind == FaceLayoutKind.Mirrored && layout.Edits.Count == 2 && layout.Edits.All(e => e.DuplicateOf.Length == 1),
            $"the split model is Mirrored with one duplicate per face mesh ({label})");
        if (layout.Edits.Count != 2)
            return;

        byte[] split;
        IReadOnlyList<FaceMesh> after, irisAfter;
        try
        {
            split = model.WithFaceSplit(layout.Edits);
            var read = SkinModel.Read(split);
            after = read.MeshesOf(FaceMaterial);
            irisAfter = read.MeshesOf(IrisMaterial);
        }
        catch (Exception e)
        {
            Fail($"the split model reads back {label} (threw {e.GetType().Name}: {e.Message})");
            return;
        }
        Require(after.Count == 2 && after[0].Positions.Length == 7 && after[1].Positions.Length == 4, $"each face mesh gains its duplicate ({label})");
        if (after.Count != 2 || after[0].Positions.Length != 7 || after[1].Positions.Length != 4)
            return;

        // The LOD table sits before every insertion, at the same place in both files.
        var lodTable = Tables(bytes).MeshTable - 3 * 60;
        uint U32(byte[] file, int at) => BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at));
        for (var lod = 0; lod < spec.Lods.Count; lod++)
        {
            var at = lodTable + lod * 60;
            var where = $"LOD {lod} ({label})";
            // Each duplicated stream grows by its duplicates' bytes padded to 8; the builder's strides are 20 and 36.
            var growth = (uint)layout.Edits.Where(e => before.Single(m => m.MeshIndex == e.MeshIndex).Lod == lod)
                .Sum(e => new[] { 20, 36 }.Sum(stride => (e.DuplicateOf.Length * stride + 7) / 8 * 8));
            Require(growth > 0 && U32(split, 40 + lod * 4) == U32(bytes, 40 + lod * 4) + growth && U32(split, at + 44) == U32(split, 40 + lod * 4),
                $"the header's and the LOD's vertex buffer sizes grow by the padded duplicates in {where}");
            Require(U32(split, 16 + lod * 4) == U32(split, at + 52) && U32(split, 28 + lod * 4) == U32(split, at + 56),
                $"the header's vertex and index offsets match the LOD's in {where}");
            Require(U32(split, at + 52) + U32(split, at + 44) <= U32(split, at + 56), $"the vertex data ends before the index data in {where}");
            Require(U32(bytes, at + 32) == U32(bytes, at + 56) ? U32(split, at + 32) == U32(split, at + 56) : U32(split, at + 32) == U32(bytes, at + 32),
                $"the edge geometry offset keeps its place at the index data in {where}");
        }

        for (var k = 0; k < 2; k++)
        {
            var (old, now, edit) = (before[k], after[k], layout.Edits[k]);
            var count = old.Positions.Length;
            int Source(int v) => v < count ? v : edit.DuplicateOf[v - count];
            var all = Enumerable.Range(0, now.Positions.Length);
            var where = $"LOD {old.Lod} ({label})";
            Require(now.Uv1.SequenceEqual(edit.Uv1), $"UV set 1 is the edit's in {where}");
            Require(all.All(v => now.RightHanded[v] == (old.RightHanded[Source(v)] != edit.Flip[v])), $"handedness flips exactly where asked in {where}");
            Require(all.All(v => now.Positions[v] == old.Positions[Source(v)]), $"positions are kept and the duplicate copies its source in {where}");
            Require(now.Indices[3] == count && Enumerable.Range(0, now.Indices.Length).All(i => now.Indices[i] == (edit.Repoint.TryGetValue(i, out var to) ? to : old.Indices[i])),
                $"the -X triangle points at the new vertex and every other index is kept in {where}");
            Require(now.ShapeValues.SequenceEqual(old.ShapeValues), $"shape values are kept in {where}");
            var uv2 = RawUv2(split, now.MeshIndex, now.Lod);
            var oldUv2 = RawUv2(bytes, old.MeshIndex, old.Lod);
            Require(all.All(v => uv2[v] == oldUv2[Source(v)]), $"UV set 2 is untouched and copied to the duplicate in {where}");
        }
        Require(irisAfter.Count == 1 && irisAfter[0].Positions.SequenceEqual(irisBefore[0].Positions) && irisAfter[0].Uv1.SequenceEqual(irisBefore[0].Uv1)
            && irisAfter[0].Indices.SequenceEqual(irisBefore[0].Indices) && irisAfter[0].RightHanded.SequenceEqual(irisBefore[0].RightHanded)
            && RawUv2(split, 1, 0).SequenceEqual(RawUv2(bytes, 1, 0)), $"the iris mesh after the edited face mesh reads as before ({label})");

        var (_, table, entries) = Tables(split);
        if (!faceData)
        {
            Require(entries == 0, "a model without face data still has none after the split");
            return;
        }
        var face0 = spec.Lods[0].Meshes[0].Vertices;
        var iris = spec.Lods[0].Meshes[1].Vertices;
        var face1 = spec.Lods[1].Meshes[0].Vertices;
        var expected = face0.Append(face0[0]).Concat(iris).Concat(face1).Append(face1[0]).Select(v => v.Position).ToList();
        Require(entries == expected.Count && Enumerable.Range(0, entries).All(i => FaceDataPosition(split, table, i) == expected[i]),
            "face data gains the duplicates' entries at their global indices, the later entries shifted by one and two");
    }

    private static void FaceSplitRefusesPastU16()
    {
        var vertices = Enumerable.Range(0, ushort.MaxValue)
            .Select(v => new FaceVertex(new Vector3(v * 1e-5f, 1.6f, 0.05f), new Vector2(0.5f, 0.5f), Vector2.Zero, true)).ToArray();
        var model = SkinModel.Read(FaceModelBuilder.Build(new FaceModelSpec([new FaceLodSpec([new FaceMeshSpec(FaceMaterial, vertices, [0, 1, 2], [])])], FaceData: false)));
        var edit = new FaceMeshEdit(0, new Vector2[ushort.MaxValue + 1], new bool[ushort.MaxValue + 1], [0], new Dictionary<int, int>(), new Dictionary<(int At, int Vertex), int>());
        try
        {
            model.WithFaceSplit([edit]);
            Fail("a duplicate that would take a mesh past 65535 vertices is refused");
        }
        catch (NotSupportedException e)
        {
            Require(e.Message == SkinModel.TooManyVerticesMessage, "a duplicate that would take a mesh past 65535 vertices is refused");
        }
        catch (Exception e)
        {
            Fail($"a duplicate past 65535 vertices is refused with NotSupportedException (threw {e.GetType().Name}: {e.Message})");
        }
    }

    private static void FaceSplitMovesUnusedLodOffsets()
    {
        // Like many mod faces: one LOD, with the header's LOD 1 and 2 vertex and index offsets at the end of LOD 0's index data.
        var spec = SplitModel(faceData: true);
        var bytes = FaceModelBuilder.Build(spec with { Lods = [spec.Lods[0]] });
        // The header's slots, then the unused LOD table entries' edge, vertex and index data offsets.
        var lodTable = Tables(bytes).MeshTable - 3 * 60;
        int[] slots = [16 + 4, 16 + 8, 28 + 4, 28 + 8, lodTable + 60 + 32, lodTable + 60 + 52, lodTable + 60 + 56, lodTable + 120 + 52, lodTable + 120 + 56];
        var vertexAt = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16));
        var indexAt = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28));
        foreach (var at in slots)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), (uint)bytes.Length);
        try
        {
            var model = SkinModel.Read(bytes);
            var layout = FaceUvLayout.Analyze(model.MeshesOf(FaceMaterial));
            if (layout.Edits.Count != 1 || layout.Duplicated == 0)
            {
                Fail($"the single-LOD face needs a duplicate (got {layout.Kind}, {layout.Duplicated} duplicates)");
                return;
            }
            var split = model.WithFaceSplit(layout.Edits);
            Require(split.Length > bytes.Length && slots.All(at => BinaryPrimitives.ReadUInt32LittleEndian(split.AsSpan(at)) == split.Length),
                "a single-LOD face's unused LOD offsets in the header and LOD table move with the inserted bytes");
            // The other six of the 15: face data entries go in before the geometry, copied vertices before the index data; LOD 2's edge offset is none.
            uint Now(int at) => BinaryPrimitives.ReadUInt32LittleEndian(split.AsSpan(at));
            Require(new[] { 16, lodTable + 52 }.All(at => Now(at) == vertexAt + (uint)layout.Duplicated * 16) &&
                    new[] { 28, lodTable + 32, lodTable + 56 }.All(at => Now(at) == indexAt + (uint)(split.Length - bytes.Length)) && Now(lodTable + 120 + 32) == 0,
                "the used LOD's offsets move by what was inserted before them, and an edge geometry offset of 0 stays 0");
        }
        catch (Exception e)
        {
            Fail($"a single-LOD face with offsets for its unused LODs splits (threw {e.GetType().Name}: {e.Message})");
        }
    }

    private static void FaceSplitRefusesUnknownParts()
    {
        var bytes = FaceModelBuilder.Build(SplitModel(faceData: false));
        var lodTable = Tables(bytes).MeshTable - 3 * 60;
        // A water, shadow, terrain shadow or fog mesh count in either LOD, or LOD 1's face mesh outside every LOD's range.
        var cases = new List<(string Label, int At)>
        {
            ("a water mesh", lodTable + 14), ("a shadow mesh", lodTable + 18), ("a terrain shadow mesh", lodTable + 22), ("a fog mesh", lodTable + 60 + 26),
            ("a mesh outside every LOD", lodTable + 60 + 2),
        };
        foreach (var (label, at) in cases)
        {
            var patched = bytes.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(at), (ushort)(label == "a mesh outside every LOD" ? 0 : 1));
            SkinModel model;
            FaceLayout layout;
            try
            {
                model = SkinModel.Read(patched);
                layout = FaceUvLayout.Analyze(model.MeshesOf(FaceMaterial));
            }
            catch (Exception e)
            {
                Fail($"a model with {label} reads (threw {e.GetType().Name}: {e.Message})");
                continue;
            }
            if (layout.Duplicated == 0)
            {
                Fail($"the model with {label} still needs a duplicate");
                continue;
            }
            try
            {
                model.WithFaceSplit(layout.Edits);
                Fail($"a split with duplicates is refused for a model with {label}");
            }
            catch (NotSupportedException e)
            {
                Require(e.Message == SkinModel.UnknownPartsMessage, $"a split with duplicates is refused for a model with {label} (got {e.Message})");
            }
            catch (Exception e)
            {
                Fail($"a split with duplicates is refused with NotSupportedException for a model with {label} (threw {e.GetType().Name}: {e.Message})");
            }
        }

        var water = bytes.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(water.AsSpan(lodTable + 14), 1);
        var uv = Enumerable.Range(0, 6).Select(v => new Vector2(0.05f + v * 0.1f, 0.5f)).ToArray();
        try
        {
            SkinModel.Read(water).WithFaceSplit([new FaceMeshEdit(0, uv, new bool[6], [], new Dictionary<int, int>(), new Dictionary<(int At, int Vertex), int>())]);
        }
        catch (Exception e)
        {
            Fail($"a UV-only edit still works on a model with a water mesh (threw {e.GetType().Name}: {e.Message})");
        }
        var (face, sources) = Captured(model: water);
        var check = FaceAsymmetryPlanner.Check(face, new HashSet<string>(), sources);
        Require(check.Kind == FaceCheckKind.Unsupported && check.Reason == SkinModel.UnknownPartsMessage && check.Plan is null,
            $"the planner refuses a face with parts the split can't move (got {check.Kind}: {check.Reason})");
    }

    private static void UvOnlyEditKeepsBytes()
    {
        var bytes = FaceModelBuilder.Build(SplitModel(faceData: true));
        var model = SkinModel.Read(bytes);
        var before = model.MeshesOf(FaceMaterial)[0];
        var uv = Enumerable.Range(0, 6).Select(v => new Vector2(0.05f + v * 0.1f, 0.9f - v * 0.1f)).ToArray();
        bool[] flip = [false, true, false, true, true, false];
        var result = model.WithFaceSplit([new FaceMeshEdit(0, uv, flip, [], new Dictionary<int, int>(), new Dictionary<(int At, int Vertex), int>())]);

        // Mesh 0's stream 1 holds the binormal at 12 (handedness byte 15) and UV set 1 xy at 20..27.
        var mesh = Tables(bytes).MeshTable;
        var stream = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)) + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(mesh + 24));
        int stride = bytes[mesh + 33];
        bool Allowed(int at)
        {
            var within = (at - stream) % stride;
            return at >= stream && (at - stream) / stride < 6 && (within == 15 || within is >= 20 and < 28);
        }
        var changed = Enumerable.Range(0, bytes.Length).Where(i => bytes[i] != result[i]).ToList();
        Require(result.Length == bytes.Length && changed.Count > 0 && changed.All(Allowed), "an edit without duplicates changes only UV set 1 xy and handedness bytes");
        var read = SkinModel.Read(result).MeshesOf(FaceMaterial)[0];
        Require(read.Uv1.SequenceEqual(uv) && read.RightHanded.Select((r, v) => r != before.RightHanded[v]).SequenceEqual(flip),
            "the UV-only edit reads back with its UVs and flips");
    }

    /// <summary> Mesh table, face data table and face data count of a builder model (no element ids, no extra LODs). </summary>
    private static (int MeshTable, int FaceData, int FaceDataCount) Tables(byte[] bytes)
    {
        int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
        int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        var strings = 68 + U16(12) * 136;
        var header = strings + 8 + I32(strings + 4);
        var meshTable = header + 56 + U16(header + 24) * 32 + 3 * 60;
        var cursor = meshTable + U16(header + 4) * 36 + U16(header + 6) * 4 + bytes[header + 26] * 20 + U16(header + 8) * 16 + U16(header + 38) * 12
            + U16(header + 10) * 4 + U16(header + 12) * 4 + U16(header + 14) * 4 + U16(header + 44) * 2
            + U16(header + 16) * 16 + U16(header + 18) * 12 + U16(header + 20) * 4;
        cursor += 4 + I32(cursor);
        return (meshTable, cursor + bytes[header + 43] * 32, I32(header + 48));
    }

    /// <summary> UV set 2 (uv0.zw, stream 1 offset 28) of a builder model's mesh, straight from the vertex buffer. </summary>
    private static Vector2[] RawUv2(byte[] bytes, int meshIndex, int lod)
    {
        var mesh = Tables(bytes).MeshTable + meshIndex * 36;
        var first = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16 + lod * 4)) + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(mesh + 24));
        int stride = bytes[mesh + 33];
        return Enumerable.Range(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(mesh)))
            .Select(v => new Vector2(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(first + v * stride + 28)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(first + v * stride + 32))))
            .ToArray();
    }

    private static Vector3 FaceDataPosition(byte[] bytes, int table, int entry)
        => new(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(table + entry * 16)), BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(table + entry * 16 + 4)),
            BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(table + entry * 16 + 8)));

    private static bool Matches(Vector2[] read, FaceVertex[] expected)
        => read.Length == expected.Length && read.Zip(expected).All(p => Vector2.Distance(p.First, p.Second.Uv1) < 1e-6f);

    private static bool Positions(Vector3[] read, FaceVertex[] expected)
        => read.Length == expected.Length && read.Zip(expected).All(p => Vector3.Distance(p.First, p.Second.Position) < 1e-6f);
}
