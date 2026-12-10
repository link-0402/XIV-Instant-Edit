using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Live;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A mod built offline, read back as builder items and saved again through the mod editor's path:
/// what the reader gives is what was built, its compile is what the build wrote, and an edit writes
/// only what it changed (the mod's own files and colour tables stay as they are).
/// </summary>
internal static class LiveSaveScenarios
{
    private static readonly GameDataService.GameItem TopItem = new() { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body };
    private static readonly RaceGender HyurM   = new(PlayerRace.Midlander, PlayerGender.Male);
    private static readonly RaceGender ElezenM = new(PlayerRace.Elezen, PlayerGender.Male);
    private static readonly RaceGender LalaM   = new(PlayerRace.Lalafell, PlayerGender.Male);

    private const string TopModel = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const ushort Bc7 = 0x6432, Bc5 = 0x6230, Bc3 = 0x3431;

    private static readonly Guid ColourGroup = Guid.Parse("8c2f6a1e-4d37-4b90-a5e2-7f13c9d40a01");
    private static readonly Guid ColourRed   = Guid.Parse("8c2f6a1e-4d37-4b90-a5e2-7f13c9d40a02");
    private static readonly Guid ColourBlue  = Guid.Parse("8c2f6a1e-4d37-4b90-a5e2-7f13c9d40a03");

    private static readonly IReadOnlyDictionary<string, ResourceReplacement?> NoneBefore = new Dictionary<string, ResourceReplacement?>();
    private static readonly IReadOnlyDictionary<string, (OptionRef Option, string GamePath)> NoneApplied = new Dictionary<string, (OptionRef Option, string GamePath)>();
    private static readonly IReadOnlySet<string> NoneShared = new HashSet<string>();

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-live-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await RoundTripFiles(root);
            await LiveEditWrites(root);
            await CustomTableKept(root);
            await RoundTripMeta(root);
            await LiveEqpEdit(root);
            await FixedPartWrites(root);
            await HeldItemSavedOnceFixed(root);
            await KeptEditFollowsItsOption(root);
            await EditModeVariants(root, oneFirst: false);
            await EditModeVariants(root, oneFirst: true);
            await RemoveKeepsSharedFiles(root);
            await LiveAddEmote(root);
            await DyeableBuildAndSave(root);
            await OptionMaterialSurvivesEdits(root);
            await FilesMarksAnItemsFiles(root);
            await EffectBuilt(root);
            await EffectSavedLive(root);
            await EffectWithPartToggles(root);
            await EffectWithoutModel(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>What a build wrote reads back as the item it was built from, and compiles to the files it wrote.</summary>
    private static async Task RoundTripFiles(string root)
    {
        var mod = await Build(root, "Round Trip");
        var meta = PenumbraModMeta.Load(mod);
        var read = Read(mod);
        var item = read.Items.SingleOrDefault(i => i.Subject is GearSubject { Item.ModelId: 6000 });
        Require(item != null, $"the built top reads back as one item ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");

        var races = item!.Models.Select(m => m.RaceGender).ToHashSet();
        Require(races.SetEquals([HyurM, ElezenM, LalaM]), $"it has the races it was built for ({string.Join(", ", races.Select(r => r.RaceCode))})");
        Require(item.Models.Single(m => m.RaceGender == LalaM).UseDummy && item.Models.Where(m => m.RaceGender != LalaM).All(m => !m.UseDummy),
            "Lalafell is a dummy, the others are models");

        var a = MaterialNamed(item, "_a");
        var b = MaterialNamed(item, "_b");
        Require(a != null && b != null && a.ShaderType == ShaderType.Character && b.ShaderType == ShaderType.Character,
            $"both materials read back with their shader ({string.Join(", ", item.Materials.Select(m => $"{m.Name}:{m.ShaderType}"))})");
        Require(Slot(a!, TextureType.Normal)?.Compression == TextureCompression.Bc7 && Slot(a!, TextureType.Diffuse)?.Compression == TextureCompression.Bc3,
            $"the normal reads as BC7 and the diffuse as BC3 ({Slot(a!, TextureType.Normal)?.Compression}, {Slot(a!, TextureType.Diffuse)?.Compression})");
        Require(Slot(a!, TextureType.Mask)?.UseWhiteDummy == true, "the mask reads as a placeholder");

        var variants = Slot(b!, TextureType.Diffuse);
        var group = variants?.VariantGroup is { } groupId ? read.Groups.FirstOrDefault(g => g.Id == groupId) : null;
        Require(variants is { UseVariants: true } && variants.VariantPaths.Count == 2 && group != null
                && group.Options.Select(o => o.Name).Order(StringComparer.Ordinal).SequenceEqual(["Blue", "Red"]),
            $"the variant diffuse reads back as two files in its group of two options ({variants?.VariantPaths.Count}, {string.Join(", ", group?.Options.Select(o => o.Name) ?? [])})");

        var compile = Compile(item, read);
        var written = meta.AllFiles().Select(f => WriteConflict.KeyFor(f.Option, f.GamePath)).ToHashSet(StringComparer.Ordinal);
        var made = compile.Files.Keys.ToHashSet(StringComparer.Ordinal);
        Require(made.SetEquals(written) && compile.Unplaced.Count == 0,
            $"the read item compiles to the files the build wrote (missing: {string.Join(", ", written.Except(made))}; extra: {string.Join(", ", made.Except(written))})");
        Require(LiveReconciler.Plan(compile, Compile(item, read), NoneBefore, NoneApplied, NoneShared).IsEmpty,
            "reconciled against itself, nothing changes");
    }

    /// <summary>A compression edit writes a new texture for that entry only; the mod's own file stays.</summary>
    private static async Task LiveEditWrites(string root)
    {
        var mod = await Build(root, "Live Edit");
        var (normalPath, ownRel, replacements, report) = await EditNormal(mod);
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"the edit is written ({Describe(report)})");

        var after = PenumbraModMeta.Load(mod);
        Require(after.TryGetFile(OptionRef.Default, normalPath, out var rel) && !PathNormalizer.SameRel(rel, ownRel)
                && rel.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase),
            $"the normal's entry points at a new file under instant_edit ({rel})");
        Require(TexHeader.TryRead(PathNormalizer.ToDiskPath(mod, rel), out var head) && head.Format == Bc5, $"the new file is BC5 ({head.FormatName})");
        Require(TexHeader.TryRead(PathNormalizer.ToDiskPath(mod, ownRel), out var own) && own.Format == Bc7, "the mod's own normal is still on disk as it was");
        Require(replacements.Count == 1, $"the save sets one replacement ({replacements.Count})");
    }

    /// <summary>
    /// A material whose colour table is the mod's own: a texture edit leaves the material alone, and a
    /// material edit clones the mod's material, so the table is carried over.
    /// </summary>
    private static async Task CustomTableKept(string root)
    {
        var mod = await Build(root, "Custom Table");
        var item = Read(mod).Items.Single(i => i.Subject is GearSubject);
        var materialPath = MaterialNamed(item, "_a")!.FromMod;
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, materialPath, out var materialRel), $"the material is in the mod ({materialPath})");
        var materialDisk = PathNormalizer.ToDiskPath(mod, materialRel);

        var info = MtrlReader.Read(File.ReadAllBytes(materialDisk));
        Require(info.ShaderDataParsed && info.DataSet.Length > 0, $"the built material has a colour table ({info.DataSet.Length} bytes)");
        var table = info.DataSet.Select((_, i) => (byte)(i * 7 + 3)).ToArray();
        info.DataSet = table;
        File.WriteAllBytes(materialDisk, MaterialPatcher.Write(info));
        var custom = File.ReadAllBytes(materialDisk);
        Require(MtrlReader.Read(custom).DataSet.AsSpan().SequenceEqual(table), "the mod's own colour table is in its material");

        var (normalPath, _, _, report) = await EditNormal(mod);
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"the texture edit is written ({Describe(report)})");
        var afterTexture = PenumbraModMeta.Load(mod);
        Require(afterTexture.TryGetFile(OptionRef.Default, materialPath, out var stillRel) && PathNormalizer.SameRel(stillRel, materialRel)
                && File.ReadAllBytes(materialDisk).AsSpan().SequenceEqual(custom),
            "a texture edit leaves the mod's material as it is");
        Require(MtrlReader.Read(custom) is var material && TextureNames(material).Contains(normalPath)
                && afterTexture.TryGetFile(OptionRef.Default, normalPath, out var newNormal) && newNormal.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase),
            "the material points at the normal's game path, whose entry is the new texture");

        // A material edit: the material is made again from the mod's own.
        var read = Read(mod);
        var top = read.Items.Single(i => i.Subject is GearSubject);
        var baseline = Compile(top, read);
        MaterialNamed(top, "_a")!.Translucent = true;
        var plan = LiveReconciler.Plan(baseline, Compile(top, read), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count > 0 && plan.Set.All(r => r.Authored != null && r.CloneModMaterial),
            $"a material edit sets the material, cloned from the mod's ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
        var rewrite = await new WriteJob(Request(mod, Live(plan, PenumbraModMeta.Load(mod)))).Task;
        Require(rewrite.FatalError == null && !rewrite.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"the material edit is written ({Describe(rewrite)})");
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, materialPath, out var rewrittenRel), "the material is still in the mod");
        var rewritten = MtrlReader.Read(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rewrittenRel)));
        Require(rewritten.DataSet.AsSpan().SequenceEqual(table), "the rewritten material keeps the mod's colour table");
        Require((rewritten.MaterialFlags1 & InstantEdit.Services.Materials.Presets.PresetChecks.Translucent) != 0, "and has the edit");
        Require(!PathNormalizer.SameRel(rewrittenRel, materialRel) && File.ReadAllBytes(materialDisk).AsSpan().SequenceEqual(custom),
            $"the rewritten material is a new file; the mod's own is left as it was ({rewrittenRel})");
    }

    // ── Make dyeable ─────────────────────────────────────────────────────────

    /// <summary>
    /// A top made dyeable from a two-colour diffuse with a transparent corner: the build writes no diffuse, an index, a
    /// normal with the corner in its blue, a mask from its mask slot of variants and a material with a dye table, and a
    /// coat's copy of the material gets the same table; a live save turning Make dyeable on in a mod built without it
    /// writes the same.
    /// </summary>
    private static async Task DyeableBuildAndSave(string root)
    {
        const string name = "mt_c0101e6000_top_a";
        var sources = Path.Combine(root, "Dyeable Sources");
        var cache = Path.Combine(root, "Dyeable Cache");
        Directory.CreateDirectory(sources);
        var diffuse = Path.Combine(sources, "top_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(64, 64))
        {
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                    image[x, y] = x < 32 ? new(0xE8, 0xC8, 0xD8, (byte)(x < 8 && y < 8 ? 0 : 255)) : new(0x2A, 0x24, 0x30, 255);
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, diffuse);
        }
        var normal = Path.Combine(sources, "top_n.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(64, 64, new(128, 128, 255, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, normal);
        var model = Path.Combine(sources, "top.mdl");
        File.WriteAllBytes(model, InstantEdit.TestSupport.TestModels.TwoMeshModel());

        var mat = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), name);
        mat.Option = PackPlace.Default;
        foreach (var tex in mat.Textures)
        {
            tex.UseWhiteDummy = true;
            tex.Option        = PackPlace.Default;
        }
        var diffuseSlot = Slot(mat, TextureType.Diffuse)!;
        diffuseSlot.UseWhiteDummy = false;
        diffuseSlot.SourcePath    = diffuse;
        DyeableSetup.Enable(mat, diffuseSlot);
        var normalSlot = Slot(mat, TextureType.Normal)!;
        normalSlot.UseWhiteDummy  = false;
        normalSlot.SourcePath     = normal;
        normalSlot.Compression    = TextureCompression.None;
        normalSlot.GreenDirection = NormalGreenMode.OpenGl;
        // A mask of variants: made from the dyeable diffuse instead, once, in the default files.
        var maskSlot = Slot(mat, TextureType.Mask)!;
        maskSlot.UseWhiteDummy = false;
        maskSlot.UseVariants   = true;
        maskSlot.VariantGroup  = ColourGroup;
        maskSlot.VariantPaths  = [Path.Combine(sources, "red_m.png"), Path.Combine(sources, "blue_m.png")];
        foreach (var path in maskSlot.VariantPaths)
            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(64, 64, new(255, 128, 255, 255)))
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);

        var subject = new GearSubject(TopItem);
        var coatSubject = new GearSubject(CoatItem);
        ItemBuildRequest Item(bool dyeable)
        {
            var copy = mat.Clone();
            Slot(copy, TextureType.Diffuse)!.UseDyeable = dyeable;
            if (!dyeable)
            {
                Slot(copy, TextureType.Mask)!.UseVariants   = false;
                Slot(copy, TextureType.Mask)!.UseWhiteDummy = true;
            }
            return new()
            {
                Subject             = subject,
                Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default }],
                Materials           = [copy],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            };
        }
        // A coat whose meshes use the top's material: a copy pointing at the top's textures, made dyeable from the top's source.
        var topItem = Item(dyeable: true);
        var coatMat = MaterialCopy.For(topItem.Materials[0], subject, coatSubject, [], shareTextures: true);
        var coatItem = new ItemBuildRequest
        {
            Subject             = coatSubject,
            Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default }],
            Materials           = [coatMat],
            ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
            NativeRaces         = [HyurM],
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            SharedDyeables      = new Dictionary<int, DyeableBuildSource> { [0] = DyeableSetup.SourceFor(topItem, 0)! },
        };
        async Task<(string Mod, BuildReport Report)> BuildMod(string modName, bool dyeable)
        {
            var modRoot = Path.Combine(root, "Mods");
            Directory.CreateDirectory(modRoot);
            var report = await new BuildJob(new BuildRequest
            {
                ModRoot         = modRoot,
                ModName         = modName,
                DisplayName     = modName,
                PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
                CacheDirectory  = cache,
                Meta            = new ModMetaInfo(),
                Items           = dyeable ? [Item(dyeable), coatItem] : [Item(dyeable)],
            }).Task;
            Require(report.FatalError == null && report.Failed == 0,
                $"the {modName} mod is built ({report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
            return (Path.Combine(modRoot, modName), report);
        }

        string TexturePath(TextureType type) => PathNormalizer.GamePath(subject.TextureGamePath(MaterialNaming.ComposeTextureName(name, MaterialNaming.DefaultPostfix(type))));
        var materialPath = PathNormalizer.GamePath(subject.MaterialGamePath(subject.MaterialNameFor(name, HyurM), HyurM));
        var coatMaterialPath = PathNormalizer.GamePath(coatSubject.MaterialGamePath(coatSubject.MaterialNameFor(coatMat.Name, HyurM), HyurM));
        void CheckMod(string mod, string who)
        {
            var meta = PenumbraModMeta.Load(mod);
            byte[]? Bytes(string gamePath) => meta.TryGetFile(OptionRef.Default, gamePath, out var rel) ? File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)) : null;
            var maskEntries = meta.AllFiles().Where(f => PathNormalizer.SameGamePath(f.GamePath, TexturePath(TextureType.Mask))).ToList();
            Require(maskEntries.Count == 1 && maskEntries[0].Option == OptionRef.Default && Bytes(TexturePath(TextureType.Mask)) is { } maskTex
                    && InstantEdit.Services.Previews.TextureDecoder.Decode(maskTex, int.MaxValue) is { Width: 64 },
                $"{who}: the mask of variants is written once, made from the dyeable diffuse ({maskEntries.Count})");
            var coat = Bytes(coatMaterialPath) is { } coatMtrl ? MtrlReader.Read(coatMtrl) : null;
            Require(coat != null && InstantEdit.Services.Materials.MaterialDocument.From(coat).Table?.Dye != null
                    && TextureNames(coat).Contains(TexturePath(TextureType.Index)) && !TextureNames(coat).Any(p => p.Contains("_base", StringComparison.Ordinal)),
                $"{who}: the coat's copy has a dye table, the top's index and no diffuse ({string.Join(", ", coat == null ? [] : TextureNames(coat))})");
            var material = Bytes(materialPath) is { } mtrl ? MtrlReader.Read(mtrl) : null;
            Require(material != null && InstantEdit.Services.Materials.MaterialDocument.From(material).Table?.Dye != null,
                $"{who}: the material has a dye table");
            Require(material != null && !TextureNames(material).Contains(TexturePath(TextureType.Diffuse)) && TextureNames(material).Contains(TexturePath(TextureType.Index)),
                $"{who}: the material points at the index and at no diffuse ({string.Join(", ", material == null ? [] : TextureNames(material))})");
            Require(Bytes(TexturePath(TextureType.Index)) is { } index && InstantEdit.Services.Previews.TextureDecoder.Decode(index, int.MaxValue) is { Width: 64, Height: 64 },
                $"{who}: the index is made at the diffuse's size");
            var normalTex = Bytes(TexturePath(TextureType.Normal)) is { } n ? InstantEdit.Services.Previews.TextureDecoder.Decode(n, int.MaxValue) : null;
            Require(normalTex != null && normalTex.Bgra[(2 * 64 + 2) * 4] == 0 && normalTex.Bgra[(40 * 64 + 40) * 4] == 255 && normalTex.Bgra[(40 * 64 + 40) * 4 + 1] == 128,
                $"{who}: the normal has the transparent corner in its blue");
        }

        var (built, buildReport) = await BuildMod("Dyeable", dyeable: true);
        Require(buildReport.Entries.Any(e => e.Detail == "not written (made dyeable)")
                && buildReport.Entries.Any(e => e.Category == BuildCategory.Material && e.Detail?.Contains("made dyeable from top_d.png: ", StringComparison.Ordinal) == true),
            $"the build reports the diffuse made dyeable ({string.Join("; ", buildReport.Entries.Select(e => $"{e.Label}: {e.Detail}"))})");
        Require(!PenumbraModMeta.Load(built).TryGetFile(OptionRef.Default, TexturePath(TextureType.Diffuse), out _), "the build writes no diffuse");
        CheckMod(built, "the build");

        // The same top built without Make dyeable, then saved with it turned on.
        var (plain, _) = await BuildMod("Dyeable Later", dyeable: false);
        var inputs = new LiveCompileInputs
        {
            OptionOf   = p => p == PackPlace.Default ? OptionRef.Default : null,
            PresetPath = MaterialPresetLibrary.FindPresetPath,
        };
        var compile = LiveCompiler.Compile(Item(dyeable: true), inputs);
        var coatCompile = LiveCompiler.Compile(coatItem, inputs);
        var topRecipe = compile.Files.Values.Single(r => r.Authored != null);
        var coatRecipe = coatCompile.Files.Values.Single(r => r.Authored != null);
        Require(topRecipe.Dyeable != null && coatRecipe.Dyeable?.Key() == topRecipe.Dyeable.Key()
                && coatRecipe.Authored!.Textures.Where(t => t.Type == TextureType.Diffuse).All(t => !t.IsShared)
                && coatCompile.Files.Values.All(r => r.Generated?.Kind != GeneratedKind.Texture),
            "live compile: the coat's copy takes the top's source, points at no diffuse and writes no texture of its own");
        var maskRecipes = compile.Files.Values.Where(r => PathNormalizer.SameGamePath(r.GamePath, TexturePath(TextureType.Mask))).ToList();
        Require(maskRecipes.Count == 1 && maskRecipes[0].Generated?.Dyeable?.Key() == topRecipe.Dyeable?.Key(),
            $"live compile: the mask of variants is one recipe, made from the dyeable diffuse ({maskRecipes.Count})");
        var meta = PenumbraModMeta.Load(plain);
        var recipes = compile.Files.Values.Concat(coatCompile.Files.Values).Select(r =>
        {
            var recipe = r.Clone();
            recipe.IsNew = !meta.TryGetFile(OptionRef.Parse(recipe.Option), recipe.GamePath, out _);
            return recipe;
        }).ToList();
        Task<WriteReport> Save()
        {
            var request = new WriteRequest
            {
                ModPath         = plain,
                ModFolderName   = Path.GetFileName(plain),
                Meta            = PenumbraModMeta.Load(plain),
                PreviousLedger  = StudioProjectStore.LoadLedger(plain) ?? new WriteLedger(),
                Sidecar         = new StudioProject(),
                CreatedHere     = true,
                Vanilla         = Vanilla(),
                PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
                CacheDirectory  = cache,
            };
            request.Replacements.AddRange(recipes);
            return new WriteJob(request).Task;
        }
        var report = await Save();
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"the live save is written ({Describe(report)})");
        Require(report.Entries.Any(e => e.Detail == "not written (made dyeable)")
                && report.Entries.Any(e => e.Detail?.Contains("made dyeable from top_d.png: ", StringComparison.Ordinal) == true),
            $"the live save reports the diffuse made dyeable ({string.Join("; ", report.Entries.Select(e => $"{e.Label}: {e.Detail}"))})");
        CheckMod(plain, "the live save");

        var again = await Save();
        Require(again.FatalError == null && again.FilesWritten == 0, $"saved again unchanged, nothing is written ({again.FilesWritten})");

        // The diffuse saved again with its halves swapped: the index, mask, material and normal follow it.
        var written = File.GetLastWriteTimeUtc(diffuse);
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(64, 64))
        {
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                    image[x, y] = x >= 32 ? new(0xE8, 0xC8, 0xD8, (byte)(x < 8 && y < 8 ? 0 : 255)) : new(0x2A, 0x24, 0x30, (byte)(x < 8 && y < 8 ? 0 : 255));
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, diffuse);
        }
        File.SetLastWriteTimeUtc(diffuse, written.AddMinutes(1));
        var resaved = await Save();
        var rewritten = resaved.Entries.Where(e => e.Outcome == WriteOutcome.Ok).Select(e => e.Label).Order(StringComparer.Ordinal).ToList();
        Require(resaved.FatalError == null && rewritten.SequenceEqual(new[]
                {
                    "mt_c0101e6000_top_a.mtrl", "mt_c0101e6000_top_a_id.tex", "mt_c0101e6000_top_a_mask.tex", "mt_c0101e6000_top_a_normal.tex",
                    Path.GetFileName(coatMaterialPath),
                }.Order(StringComparer.Ordinal)),
            $"a diffuse saved again rewrites the index, the mask, the material, the normal and the coat's copy ({string.Join(", ", rewritten)})");
    }

    // ── Metadata and part toggles ────────────────────────────────────────────

    private const ulong TopEqp = 0x3F00_0000_0000_003F;
    private static readonly FeatureSubject Hair = new(SubjectKind.Hair, HyurM, 205);

    /// <summary>The built mod's metadata reads back onto its items, and their compile is what the build wrote.</summary>
    private static async Task RoundTripMeta(string root)
    {
        var mod = await BuildMeta(root, "Meta Round Trip");
        var meta = PenumbraModMeta.Load(mod);
        var read = Read(mod);
        var top = read.Items.SingleOrDefault(i => i.Subject is GearSubject);
        var hair = read.Items.SingleOrDefault(i => i.Subject is FeatureSubject { Kind: SubjectKind.Hair });
        Require(top != null && hair != null, $"the top and the hair read back ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");
        Require(top!.Meta.EqpEntry == TopEqp && top.Meta.VanillaModelsOff.Count == 0, $"the top's Eqp flags read back ({top.Meta.EqpEntry:X})");
        Require(hair!.Meta.EstByRace.GetValueOrDefault(HyurM.RaceCode) == 12, $"the hair's skeleton entry reads back ({string.Join(", ", hair.Meta.EstByRace)})");
        Require(read.PartToggles.ContainsKey(top.Key) && read.Groups.All(g => g.Name != "Top Parts") && read.KeptGroups.All(g => g.Name != "Top Parts"),
            "the part toggle group is the top's, not a group of the user's");
        Require(read.ManipulationsByItem.GetValueOrDefault(top.Key)?.Count > 0 && read.ManipulationsByItem.GetValueOrDefault(hair.Key)?.Count == 1,
            "each item holds its entries");

        var compiles = read.Items.Select(i => CompileMeta(i, read)).ToList();
        var made = compiles.SelectMany(c => c.Manipulations).ToDictionary(m => ModMetaMerger.ManipulationKey(m.Option, m.Identity), m => m.Json);
        var written = meta.FileCarriers().SelectMany(o => meta.Manipulations(o).Select(j => (Option: o, Json: j)))
            .ToDictionary(m => ModMetaMerger.ManipulationKey(m.Option, PenumbraModMeta.IdentityOf(m.Json)), m => m.Json);
        var differ = written.Keys.Union(made.Keys).Where(k => !made.TryGetValue(k, out var a) || !written.TryGetValue(k, out var b) || !Newtonsoft.Json.Linq.JToken.DeepEquals(a, b)).ToList();
        Require(written.Count >= 4 && differ.Count == 0,
            $"the read items compile to the manipulations the build wrote ({written.Count} written; differ: {string.Join(", ", differ)})");

        var group = compiles.SelectMany(c => c.Groups).SingleOrDefault();
        var builtGroup = group == null ? null : meta.CopyGroup(group.Id.ToString());
        Require(group != null && builtGroup != null && (string?)builtGroup["Name"] == group.Name
                && (builtGroup["Options"] as Newtonsoft.Json.Linq.JArray)?.Select(o => (string?)o["Name"]).SequenceEqual(group.Options.Select(o => o.Name)) == true,
            $"and the part toggle group, at the id the build gave it ({group?.Name})");
        Require(read.Items.All(i => LiveReconciler.Plan(CompileMeta(i, read), CompileMeta(i, read), NoneBefore, NoneApplied, NoneShared).IsEmpty),
            "reconciled against itself, no metadata changes");
    }

    /// <summary>New Eqp flags on the read top write that one entry of meta.json, and nothing else.</summary>
    private static async Task LiveEqpEdit(string root)
    {
        var mod = await BuildMeta(root, "Eqp Edit");
        var read = Read(mod);
        var top = read.Items.Single(i => i.Subject is GearSubject);
        var baseline = CompileMeta(top, read);
        top.Meta.EqpEntry = 0x0F;
        var plan = LiveReconciler.Plan(baseline, CompileMeta(top, read), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Write.Count == 1 && plan.Set.Count == 0 && plan.SetGroups.Count == 0, $"the edit writes one entry ({plan.Write.Count}, {plan.Set.Count} files)");

        var before = Manipulations(PenumbraModMeta.Load(mod));
        var filesBefore = Files(PenumbraModMeta.Load(mod));
        var request = Request(mod, []);
        request.Manipulations.AddRange(plan.Write.Select(m => new ManipulationEdit
        {
            Option = m.Option.Serialize(), Identity = m.Identity, Json = m.Json.ToString(Newtonsoft.Json.Formatting.None), Label = m.Label,
        }));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Conflicts.Count == 0, $"the entry is written ({Describe(report)})");

        var after = Manipulations(PenumbraModMeta.Load(mod));
        var changed = before.Keys.Union(after.Keys)
            .Where(k => !before.TryGetValue(k, out var a) || !after.TryGetValue(k, out var b) || !Newtonsoft.Json.Linq.JToken.DeepEquals(a, b)).ToList();
        var key = ModMetaMerger.ManipulationKey(plan.Write[0].Option, plan.Write[0].Identity);
        Require(changed.SequenceEqual([key]) && after[key]["Manipulation"]?["Entry"]?.ToObject<ulong>() == 0x0F,
            $"meta.json holds the new entry, and only that entry changed ({string.Join(", ", changed)})");
        Require(Files(PenumbraModMeta.Load(mod)).Count == filesBefore.Count, "and no file entry changed");
    }

    private static Dictionary<string, Newtonsoft.Json.Linq.JObject> Manipulations(PenumbraModMeta meta)
        => meta.FileCarriers().SelectMany(o => meta.Manipulations(o).Select(j => (Option: o, Json: j)))
            .ToDictionary(m => ModMetaMerger.ManipulationKey(m.Option, PenumbraModMeta.IdentityOf(m.Json)), m => m.Json);

    private static List<ModImcOverride> TopVariants() => [TopVariant(1), TopVariant(2)];

    private static ModImcOverride TopVariant(byte variant) => new()
    {
        Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
    };

    /// <summary>
    /// A top for Hyur men (native) and Elezen men (not, so an Eqdp entry) from a model whose parts are
    /// tagged atr_tv_a and atr_tv_b, with Eqp flags, variants pointed at v0001 and a material of
    /// placeholders; and a hairstyle for Hyur men with its skeleton entry.
    /// </summary>
    private static async Task<string> BuildMeta(string root, string name)
    {
        var sources = Path.Combine(root, name + " Sources");
        Directory.CreateDirectory(sources);
        var model = Path.Combine(sources, "tagged_top.mdl");
        File.WriteAllBytes(model, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"], [
            new ModCheckFixtures.Mesh(0, new ModCheckFixtures.Submesh("atr_tv_a"), new ModCheckFixtures.Submesh("atr_tv_b")),
        ]));
        var hairModel = Path.Combine(sources, "hair.mdl");
        File.WriteAllBytes(hairModel, InstantEdit.TestSupport.TestModels.TwoMeshModel());

        var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a");
        foreach (var tex in material.Textures)
            tex.UseWhiteDummy = true;

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject             = new GearSubject(TopItem),
                    Models              = new List<RaceModelEntry>
                    {
                        new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default },
                        new() { Race = ElezenM.Race, Gender = ElezenM.Gender, SourcePath = model, Option = PackPlace.Default },
                    },
                    Materials           = new List<MaterialSetup> { material },
                    ModelMaterialSlots  = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 } },
                    NativeRaces         = new HashSet<RaceGender> { HyurM },
                    MaterialRaces       = [HyurM],
                    MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM, [ElezenM.RaceCode] = HyurM },
                    VanillaEqdp         = new Dictionary<string, ushort> { [HyurM.RaceCode] = 0x3FF },
                    ImcOverrides        = TopVariants(),
                    EqpOverride         = new ModEqpOverride { Slot = EquipSlot.Body, SetId = 6000, Entry = TopEqp },
                },
                new()
                {
                    Subject            = Hair,
                    Models             = new List<RaceModelEntry> { new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = hairModel, Option = PackPlace.Default } },
                    Materials          = new List<MaterialSetup>(),
                    ModelMaterialSlots = new List<ModelMaterialSlot>(),
                    NativeRaces        = new HashSet<RaceGender> { HyurM },
                    EstOverrides       = [new ModEstOverride { RaceGender = HyurM, SetId = 205, SkeletonId = 12 }],
                },
            },
        }).Task;
        Require(build.FatalError == null && build.Failed == 0, $"the mod with metadata is built ({build.FatalError}{string.Join("; ", build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return Path.Combine(modRoot, name);
    }

    /// <summary>A read item of <see cref="BuildMeta"/>'s mod compiled as <c>PortSession.ItemRequest</c> asks for it, metadata included.</summary>
    private static LiveCompile CompileMeta(PortItem item, ModItems read)
    {
        var models = item.Models.Select(m => m.Clone()).ToList();
        var materials = item.Materials.Select(m => m.Clone()).ToList();
        string Place(string? own, string? parent = null) => own ?? parent ?? item.Meta.Option ?? PackPlace.Default;
        for (int i = 0; i < models.Count; i++)
            models[i].Option = Place(item.Models[i].Option);
        for (int m = 0; m < materials.Count; m++)
        {
            materials[m].Option = Place(item.Materials[m].Option);
            for (int t = 0; t < materials[m].Textures.Count; t++)
                materials[m].Textures[t].Option = Place(item.Materials[m].Textures[t].Option, item.Materials[m].Option);
        }
        var files = new ModelFileCache();
        var attributes = item.Subject is GearSubject
            ? models.Where(m => !m.UseDummy).SelectMany(m => files.Read(m.SourcePath).Attributes).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>();
        var request = new ItemBuildRequest
        {
            Option              = Place(null),
            Subject             = item.Subject,
            Models              = models,
            Materials           = materials,
            ModelMaterialSlots  = Enumerable.Range(0, materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces         = new HashSet<RaceGender> { HyurM },
            MaterialRaces       = item.Subject is GearSubject ? [HyurM] : [null],
            MaterialRaceByModel = models.Select(m => m.RaceGender).Distinct().ToDictionary(r => r.RaceCode, _ => HyurM),
            VanillaEqdp         = new Dictionary<string, ushort> { [HyurM.RaceCode] = 0x3FF },
            ImcOverrides        = item.Subject is GearSubject ? TopVariants() : null,
            EqpOverride         = item.Subject is GearSubject && item.Meta.EqpEntry is { } eqp ? new ModEqpOverride { Slot = EquipSlot.Body, SetId = 6000, Entry = eqp } : null,
            EstOverrides        = item.Subject is FeatureSubject feature
                ? item.Meta.EstByRace.Select(e => new ModEstOverride { RaceGender = RaceInfo.FromCode(ushort.Parse(e.Key, System.Globalization.CultureInfo.InvariantCulture))!.Value, SetId = feature.Id, SkeletonId = e.Value }).ToList()
                : null,
            PartAttributes      = attributes,
        };
        return LiveCompiler.Compile(request, new LiveCompileInputs
        {
            OptionOf       = read.Ids.OptionOf,
            PresetPath     = MaterialPresetLibrary.FindPresetPath,
            Groups         = read.Groups,
            VariantOptions = read.VariantOptions,
            PartToggles    = read.PartToggles,
        });
    }

    // ── Held parts and removal ───────────────────────────────────────────────

    private static readonly GameDataService.GameItem CoatItem = new() { RowId = 2, Name = "Coat", ModelId = 6001, Slot = EquipSlot.Body };

    /// <summary>A held part writes nothing through the write path; once fixed, it is written.</summary>
    private static async Task FixedPartWrites(string root)
    {
        var mod = await Build(root, "Held Part");
        var read = Read(mod);
        var item = read.Items.Single(i => i.Subject is GearSubject);
        var elezenPath = new GearSubject(TopItem).ModelGamePath(ElezenM);
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, elezenPath, out var elezenRel), $"the built mod has the Elezen model ({elezenPath})");

        var baseline = Compile(item, read);
        int index = item.Models.FindIndex(m => m.RaceGender == ElezenM);
        item.Models[index].SourcePath = string.Empty;
        var held = new Dictionary<Target, string> { [new Target(TargetKind.Model, item.Key, index)] = "Top / Elezen: model file not found." };
        var plan = LiveReconciler.Plan(baseline, Compile(item, read, held), NoneBefore, NoneApplied, NoneShared);
        Require(!plan.Set.Any(r => PathNormalizer.GamePath(r.GamePath) == elezenPath) && !plan.Clear.Any(c => PathNormalizer.GamePath(c.GamePath) == elezenPath),
            $"the held model is neither set nor cleared ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
        var report = await new WriteJob(Request(mod, Live(plan, PenumbraModMeta.Load(mod)))).Task;
        Require(report.FatalError == null && PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, elezenPath, out var keptRel) && PathNormalizer.SameRel(keptRel, elezenRel),
            $"the mod keeps its Elezen model while it is held ({Describe(report)})");

        var source = Path.Combine(root, "Held Part Sources", "elezen.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        item.Models[index].SourcePath = source;
        var fixedPlan = LiveReconciler.Plan(baseline, Compile(item, read), NoneBefore, NoneApplied, NoneShared);
        Require(fixedPlan.Set.Count == 1 && PathNormalizer.GamePath(fixedPlan.Set[0].GamePath) == elezenPath,
            $"fixed, the model's recipe is set ({string.Join(", ", fixedPlan.Set.Select(r => r.GamePath))})");
        var written = await new WriteJob(Request(mod, Live(fixedPlan, PenumbraModMeta.Load(mod)))).Task;
        Require(written.FatalError == null && !written.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"the fixed model is written ({Describe(written)})");
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, elezenPath, out var newRel) && !PathNormalizer.SameRel(newRel, elezenRel)
                && File.Exists(PathNormalizer.ToDiskPath(mod, newRel)),
            $"the Elezen entry points at the new file ({newRel})");
    }

    /// <summary>
    /// Through the mod window's store: an edit held back for a problem is saved once the problem clears,
    /// with no other edit, after the store is told the session's items were checked again.
    /// </summary>
    private static async Task HeldItemSavedOnceFixed(string root)
    {
        var mod = await Build(root, "Recheck");
        var elezenPath = new GearSubject(TopItem).ModelGamePath(ElezenM);

        // A mod editor without the plugin's host: its session, sync and mod, as the window has them.
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), new ModSync(editor, session));
        session.Attach(project);
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, 1), new ModFileFactsCache(), Vanilla(), CancellationToken.None);

        var issues = new List<PortIssue>();
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => issues };
        Require(store.Refresh(), "the store reads the mod");
        var items = store.Merge([]);
        var item = items.Single(i => i.Subject is GearSubject);
        int index = item.Models.FindIndex(m => m.RaceGender == ElezenM);
        var source = Path.Combine(root, "Recheck Sources", "elezen.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        item.Models[index].SourcePath = source;
        issues.Add(new PortIssue(Severity.Error, new Target(TargetKind.Model, item.Key, index), "Top / Elezen: model file not found."));
        bool Saved() => session.FindReplacement(elezenPath, OptionRef.Default) != null;

        store.Save(items, store.ModName, store.ModDescription);
        Require(!Saved() && store.NotSaved.ContainsKey(item.Key), "an edit with a problem is held back, not saved");

        issues.Clear();
        store.Save(items, store.ModName, store.ModDescription);
        Require(!Saved(), "with the problem gone but not checked again, nothing is saved: the item did not change");

        Require(store.Recheck(), "checked again, the store says the held item is to be saved");
        store.Save(items, store.ModName, store.ModDescription);
        Require(Saved() && !store.NotSaved.ContainsKey(item.Key) && !store.Recheck(),
            "the next save writes it, with no other edit, and it is no longer held");

        // Written, the model made from the file of the user's own is let go of: the mod has the copy.
        var request = Request(mod, project.Sidecar.Replacements.Select(r => r.Clone()).ToList());
        var report = await new WriteJob(request).Task;
        project.AdoptLedger(report.NewLedger!);
        var adopted = session.AdoptWritten(request.Replacements);
        Require(report.FatalError == null && adopted.Contains(WriteConflict.KeyFor(OptionRef.Default, elezenPath)) && !Saved()
                && project.Sidecar.Replacements.All(r => !SourceLinks.LinksOutside(r, mod)),
            $"written, the model's recipe is let go of and nothing links outside the mod ({Describe(report)})");
        File.Delete(source);

        // Read again, the item is the mod as it is now: an unrelated edit of it puts no recipe back at the
        // model's place from what the window kept of the item before.
        project.RefreshFromDisk(force: true);
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, 2), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        Require(store.Refresh(), "the store reads the mod again");
        var fresh = store.Merge([]);
        var top = fresh.Single(i => i.Subject is GearSubject);
        var elezen = top.Models.Single(m => m.RaceGender == ElezenM);
        Require(SourceLinks.IsInMod(elezen.SourcePath, mod), $"the Elezen model reads from the mod's copy ({elezen.SourcePath})");
        MaterialNamed(top, "_a")!.Translucent = true;
        store.Save(fresh, store.ModName, store.ModDescription);
        Require(project.Sidecar.Replacements.Count > 0 && !Saved(),
            $"an unrelated edit of the item sets its own recipes and nothing at the model's place ({string.Join(", ", project.Sidecar.Replacements.Select(r => r.GamePath))})");
    }

    /// <summary>
    /// Through the mod window's session and store, on a mod without ids (its options are addressed by position):
    /// what the store keeps of an edit in two options follows them when they trade places, and again when a
    /// group before them goes. The item saved again as the mod has it takes the edit out of both options, and
    /// sets in neither what the other one had at its address.
    /// </summary>
    private static async Task KeptEditFollowsItsOption(string root)
    {
        const string name = "Positions";
        var mod = await Build(root, name);

        // As a mod from elsewhere made before groups and options had ids, with a group before the colours.
        var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
        var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        var groups = json["Groups"]!.AsArray();
        foreach (var group in groups)
        {
            group!.AsObject().Remove("Id");
            foreach (var option in group["Options"]!.AsArray())
                option!.AsObject().Remove("Id");
        }
        groups.Insert(0, new JsonObject
        {
            ["Type"]    = "Single",
            ["Name"]    = "Fit",
            ["Options"] = new JsonArray(new JsonObject { ["Name"] = "Loose" }, new JsonObject { ["Name"] = "Tight" }),
        });
        File.WriteAllText(metaPath, json.ToJsonString());
        File.Delete(Path.Combine(mod, StudioProject.FileName));

        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), new ModSync(editor, session));
        session.Attach(project);
        int generation = 0;
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [] };

        OptionRef Where(string option) => project.Meta.Groups.Single(g => g.Name == "Colour").Options.Single(o => o.Name == option).Ref;
        string SetUp() => string.Join(", ", project.Sidecar.Replacements.Select(r => $"{OptionRef.Parse(r.Option)}|{Path.GetFileName(r.SourcePath)}"));
        bool InAnOption() => project.Sidecar.Replacements.Any(r => !OptionRef.Parse(r.Option).IsDefault);
        bool InBothColours() => project.Sidecar.Replacements.Where(r => !OptionRef.Parse(r.Option).IsDefault).Select(r => OptionRef.Parse(r.Option))
            .ToHashSet().SetEquals([Where("Red"), Where("Blue")]);
        string SourceAt(OptionRef option) => project.Sidecar.Replacements.Single(r => OptionRef.Parse(r.Option) == option).SourcePath;

        // The mod as it is on disk, read again: the items as the window shows them once nothing waits.
        PortItem ReadTop(out List<PortItem> items)
        {
            session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, ++generation), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
            Require(store.Refresh(), $"{name}: the store reads the mod ({generation})");
            items = store.Merge([]);
            return items.Single(i => i.Subject is GearSubject);
        }
        // The colours' images, one in each option, set to another compression.
        void EditColours(PortItem top) => Slot(MaterialNamed(top, "_b")!, TextureType.Diffuse)!.Compression = TextureCompression.Bc7;

        var top = ReadTop(out var items);
        Require(Where("Red") == new OptionRef("#1", "#0") && Where("Blue") == new OptionRef("#1", "#1"),
            $"{name}: the mod's options are addressed by position ({Where("Red")}, {Where("Blue")})");

        // Saved, then Red moves below Blue: the two trade addresses.
        EditColours(top);
        store.Save(items, store.ModName, store.ModDescription);
        Require(InBothColours(), $"{name}: the edit is set up in both colours ({SetUp()})");
        var red = SourceAt(Where("Red"));
        Require(session.MoveOption(Where("Red"), 1) && Where("Red") == new OptionRef("#1", "#1") && InBothColours() && SourceAt(Where("Red")) == red,
            $"{name}: Red moves down, and what is set up for each colour follows it ({SetUp()})");

        // The item with the colours as the mod has them, saved again for another edit of it.
        top = ReadTop(out items);
        MaterialNamed(top, "_a")!.Translucent = true;
        store.Save(items, store.ModName, store.ModDescription);
        Require(project.Sidecar.Replacements.Count > 0 && !InAnOption(),
            $"{name}: set back after the colours traded places, the edit is taken out of both and neither gets the other's file ({SetUp()})");

        // Again, and the group before the colours goes: both are addressed one group up.
        EditColours(top);
        store.Save(items, store.ModName, store.ModDescription);
        Require(InBothColours(), $"{name}: the edit is set up in both colours again ({SetUp()})");
        red = SourceAt(Where("Red"));
        session.RemoveGroup("#0", deleteFiles: false);
        Require(Where("Red") == new OptionRef("#0", "#1") && InBothColours() && SourceAt(Where("Red")) == red,
            $"{name}: with the group before them gone, the colours are one group up and their set-ups follow ({Where("Red")}; {SetUp()})");

        top = ReadTop(out items);
        MaterialNamed(top, "_a")!.Translucent = true;
        store.Save(items, store.ModName, store.ModDescription);
        Require(project.Sidecar.Replacements.Count > 0 && !InAnOption(),
            $"{name}: set back after the group went, the edit is taken out of both colours ({SetUp()})");
    }

    /// <summary>
    /// Through the mod window's session and store: a texture slot switched to variants gets one group with
    /// an option per image, written and read back as that slot of variants, and further revalidates, saves
    /// and reads make no more groups or options; with <paramref name="oneFirst"/>, one image is added and
    /// saved before the others.
    /// </summary>
    private static async Task EditModeVariants(string root, bool oneFirst)
    {
        var name = oneFirst ? "Variants One First" : "Variants At Once";
        var mod = await Build(root, name);
        var sources = Path.Combine(root, name + " Images");
        var images = new[] { "01 Gold", "02 Rose", "03 Pearl", "04 Jade" }.Select((folder, i) =>
        {
            Directory.CreateDirectory(Path.Combine(sources, folder));
            var path = Path.Combine(sources, folder, "top_norm.tex");
            File.WriteAllBytes(path, TextureEditScenarios.Tex(Bc7, 32, 32, 1, (byte)(150 + i * 10)));
            return path;
        }).ToList();

        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        var sync = new ModSync(editor, session);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), sync);
        session.Attach(project);
        int generation = 1;
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, generation), new ModFileFactsCache(), Vanilla(), CancellationToken.None);

        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [] };
        var pack = new PortSession(null!, store);
        Require(store.Refresh(), $"{name}: the store reads the mod");
        pack.Items.AddRange(store.Merge([]));

        TextureSlot Normal() => Slot(MaterialNamed(pack.Items.Single(i => i.Subject is GearSubject), "_a")!, TextureType.Normal)!;
        void Tick()
        {
            pack.SyncEditedVariants();   // what the mod window does each time it checks the items again
            pack.Flush();
        }
        async Task Write()
        {
            session.Flush();
            var request = Request(mod, project.Sidecar.Replacements.Select(r => r.Clone()).ToList());
            var report = await new WriteJob(request).Task;
            Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"{name}: the save is written ({Describe(report)})");
            project.AdoptLedger(report.NewLedger!);
            session.AdoptWritten(request.Replacements);
            typeof(ModSync).GetField("_writtenRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sync, session.SetUpRevision);
            project.RefreshFromDisk(force: true);
            session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, ++generation), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
            store.Refresh();
            var merged = store.Merge(pack.Items);
            pack.Items.Clear();
            pack.Items.AddRange(merged);
            pack.RefreshVariantFiles();
        }
        async Task Settle()
        {
            for (int i = 0; i < 3; i++)
            {
                Tick();
                Tick();
                await Write();
            }
            Tick();
        }

        var normal = Normal();
        var normalPath = normal.GamePath;
        normal.UseWhiteDummy = false;
        normal.UseVariants   = true;
        normal.VariantPaths  = oneFirst ? [images[0]] : [.. images.Take(3)];
        pack.MarkDirty();
        await Settle();
        if (oneFirst)
        {
            var one = Normal();
            Require(PenumbraModMeta.Load(mod).Groups.All(g => !g.Name.EndsWith("Normal", StringComparison.Ordinal)),
                $"{name}: one image makes no group yet ({string.Join(", ", PenumbraModMeta.Load(mod).Groups.Select(g => g.Name))})");
            Require(one.UseVariants && one.VariantPaths.Count == 1, $"{name}: the slot keeps its one image of variants ({one.UseVariants}, {one.VariantPaths.Count})");
            Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, normalPath, out _), $"{name}: the mod keeps its own normal meanwhile ({normalPath})");
            one.VariantPaths.AddRange(images.Skip(1).Take(2));
            pack.MarkDirty();
            await Settle();
        }
        else
        {
            // One more image once the group is written: one more option in it.
            Normal().VariantPaths.Add(images[3]);
            pack.MarkDirty();
            await Settle();
        }
        int count = oneFirst ? 3 : 4;

        var groups = PenumbraModMeta.Load(mod).Groups.Where(g => g.Name.EndsWith("Normal", StringComparison.Ordinal)).ToList();
        Require(groups.Count == 1 && groups[0].Options.Count == count
                && groups[0].Options.Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == count,
            $"{name}: the mod has one group for the normal, with an option per image ({string.Join("; ", groups.Select(g => $"{g.Name}: {string.Join(", ", g.Options.Select(o => o.Name))}"))})");
        var packGroups = pack.Groups.Where(g => g.Name.EndsWith("Normal", StringComparison.Ordinal)).ToList();
        Require(packGroups.Count == 1 && packGroups[0].Options.Count == count,
            $"{name}: the window shows that one group with an option per image ({string.Join("; ", packGroups.Select(g => $"{g.Name}: {string.Join(", ", g.Options.Select(o => $"{o.Name}|{o.Key}"))}"))})");
        var read = Normal();
        Require(read.UseVariants && read.VariantPaths.Count == count && read.VariantGroup == packGroups.FirstOrDefault()?.Id,
            $"{name}: the slot reads back as its images of variants in that group ({read.UseVariants}, {read.VariantPaths.Count})");
    }

    /// <summary>
    /// A material's file pasted into an option (Copy in the set-up, Paste on the option): the set-up stays the
    /// default files' material, and a later edit of it, saved through the mod window, leaves the option's copy as it was.
    /// </summary>
    private static async Task OptionMaterialSurvivesEdits(string root)
    {
        const string name = "Option Material";
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var (materialPath, defaultRel) = meta.AllFiles().Where(f => f.Option.IsDefault && f.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal))
            .Select(f => (f.GamePath, meta.TryGetFile(OptionRef.Default, f.GamePath, out var rel) ? rel : string.Empty)).First();
        var red = meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == "Red").Ref;
        var clip = ModPaste.CopyFiles(meta, mod, name, OptionRef.Default, [(materialPath, defaultRel)]);
        var plan = ModPaste.Plan(clip, PasteTarget.Into(red), clip.Name, null, meta, mod, new HashSet<string>(), _ => true, (_, _) => false);
        ModPaste.Write(mod, plan);
        ModPaste.Apply(meta, plan);
        meta.Save(mod, backupFirst: false);
        Require(PenumbraModMeta.Load(mod).TryGetFile(red, materialPath, out var redRel), $"{name}: Red has its own copy of material a");
        var redBytes = File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, redRel));

        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        var sync = new ModSync(editor, session);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), sync);
        session.Attach(project);
        int generation = 1;
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, generation), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [] };
        var pack = new PortSession(null!, store);
        Require(store.Refresh(), $"{name}: the store reads the mod");
        pack.Items.AddRange(store.Merge([]));

        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        var setUp = MaterialNamed(Top(), "_a");
        Require(setUp is { Option: null } && Top().Materials.Count(m => m.Name == setUp.Name) == 1,
            $"{name}: material a reads back as one set-up, the default files' own ({setUp?.Option ?? "null"})");

        var defaultBytes = File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, defaultRel));
        setUp!.Translucent = true;
        pack.MarkDirty();
        for (int i = 0; i < 3; i++)
        {
            pack.Flush();
            session.Flush();
            var request = Request(mod, project.Sidecar.Replacements.Select(r => r.Clone()).ToList());
            var report = await new WriteJob(request).Task;
            Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"{name}: the save is written ({Describe(report)})");
            project.AdoptLedger(report.NewLedger!);
            session.AdoptWritten(request.Replacements);
            typeof(ModSync).GetField("_writtenRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sync, session.SetUpRevision);
            project.RefreshFromDisk(force: true);
            session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, ++generation), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
            store.Refresh();
            var merged = store.Merge(pack.Items);
            pack.Items.Clear();
            pack.Items.AddRange(merged);
        }

        var after = PenumbraModMeta.Load(mod);
        Require(after.TryGetFile(red, materialPath, out var redAfter) && PathNormalizer.SameRel(redAfter, redRel)
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, redAfter)).SequenceEqual(redBytes),
            $"{name}: after an edit of material a is saved, Red still has its own copy, as it was");
        Require(after.TryGetFile(OptionRef.Default, materialPath, out var defaultAfter)
                && !File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, defaultAfter)).SequenceEqual(defaultBytes),
            $"{name}: the edit went into the default files' material");
        Require(MaterialNamed(Top(), "_a") is { Option: null }, $"{name}: material a stays the default files' own");
    }

    /// <summary>
    /// What an item marks in the mod window's Files view (<c>ModStore.FilesOf</c>), as the store reads the mod.
    /// The top and the coat share a normal; the mod also has a female copy of the top's material that no
    /// model of it names, and a file no option uses.
    /// </summary>
    private static async Task FilesMarksAnItemsFiles(string root)
    {
        const string name = "Files Marks";
        var (mod, normalPath) = await BuildShared(root, name);
        var built = PenumbraModMeta.Load(mod);
        var material = built.AllFiles().Single(f => f.GamePath.EndsWith("mt_c0101e6000_top_a.mtrl", StringComparison.Ordinal));
        var femalePath = material.GamePath.Replace("c0101", "c0201", StringComparison.Ordinal);
        var femaleRel = Path.Combine("female", Path.GetFileName(femalePath));
        Directory.CreateDirectory(Path.Combine(mod, "female"));
        File.Copy(PathNormalizer.ToDiskPath(mod, material.RelPath), Path.Combine(mod, femaleRel));
        built.SetFile(OptionRef.Default, femalePath, femaleRel);
        built.Save(mod, backupFirst: false);
        File.WriteAllBytes(Path.Combine(mod, "leftover.tex"), TextureEditScenarios.Tex(Bc7, 4, 4, 1, 9));

        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        var sync = new ModSync(editor, session);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), sync);
        session.Attach(project);
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, 1), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [] };
        Require(store.Refresh(), $"{name}: the store reads the mod");

        var source = new FileSceneSource(session.Graph, project.Meta, OptionPrecedence.For(project.Meta, string.Empty, null));
        var coatModel = TopModel.Replace("e6000", "e6001", StringComparison.Ordinal);
        var coatMaterial = material.GamePath.Replace("e6000", "e6001", StringComparison.Ordinal);
        FilesScene Scene(uint key) => FileSceneBuilder.ForMod(source, FilePick.ForFiles($"item:{key}", store.FilesOf(key) ?? []));
        static bool Marks(FilesScene scene, string gamePath)
            => scene.Find(gamePath, OptionRef.Default) is { } card && scene.Scene.Find(card) is { Marked: true };
        string Marked(FilesScene scene)
            => string.Join(", ", scene.Scene.Cards.Where(c => c.Marked).SelectMany(c => scene.EntriesOf(c.Id)).Select(e => e.GamePath).Distinct().Order(StringComparer.Ordinal));

        var top = Scene(TopItem.RowId);
        Require(Marks(top, TopModel) && Marks(top, material.GamePath) && Marks(top, normalPath),
            $"{name}: the top marks its model, its material and its normal ({Marked(top)})");
        Require(!Marks(top, coatModel) && !Marks(top, coatMaterial), $"{name}: the top marks no file of the coat's own");
        Require(store.Read.Items.Single(i => i.Key == TopItem.RowId).Materials.Any(m => m.ModPaths.ContainsValue(femalePath)) && !Marks(top, femalePath),
            $"{name}: a copy of its material that the top's set-up does not write is not marked");

        var coat = Scene(CoatItem.RowId);
        Require(Marks(coat, coatModel) && Marks(coat, coatMaterial) && Marks(coat, normalPath),
            $"{name}: the coat marks its model, its material and the normal it reads from the top ({Marked(coat)})");
        Require(!Marks(coat, TopModel) && !Marks(coat, material.GamePath), $"{name}: the coat marks no other file of the top's");

        Require(top.UnusedCount == 1 && !top.Scene.Cards.Any(c => c.Marked && c.UsedBy is { Count: 0 }),
            $"{name}: the file no option uses is listed and not marked ({top.UnusedCount})");
        Require(store.FilesOf(77) == null, $"{name}: an item the mod does not have has no files");
    }

    /// <summary>Sets a get-only auto property of an object made without its constructor.</summary>
    private static void SetBacking(object target, string property, object value)
        => target.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>Removing one of two items that share a texture takes its own entries out, keeps the shared one, and is backed up.</summary>
    private static async Task RemoveKeepsSharedFiles(string root)
    {
        var (mod, normalPath) = await BuildShared(root, "Shared Texture");
        var read = Read(mod);
        var top = read.Items.SingleOrDefault(i => i.Subject is GearSubject { Item.ModelId: 6000 });
        var coat = read.Items.SingleOrDefault(i => i.Subject is GearSubject { Item.ModelId: 6001 });
        Require(top != null && coat != null, $"both items read back ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))})");

        var topCompile = Compile(top!, read);
        var files = ItemRemoval.FilesOf(topCompile, [], [Compile(coat!, read)]);
        Require(files.Any(f => f.GamePath == TopModel) && files.All(f => f.GamePath != normalPath),
            $"the top's files are its own, not the shared normal ({string.Join(", ", files.Select(f => f.GamePath))})");

        var before = PenumbraModMeta.Load(mod);
        Require(before.TryGetFile(OptionRef.Default, TopModel, out var modelRel), "the built mod has the top's model");
        Require(before.TryGetFile(OptionRef.Default, normalPath, out var normalRel), $"the built mod has the shared normal ({normalPath})");
        var materials = topCompile.Files.Values.Where(r => r.Authored != null).Select(r => PathNormalizer.GamePath(r.GamePath)).ToList();
        Require(materials.Count > 0 && materials.All(m => files.Any(f => f.GamePath == m)), "the top's materials go with it");

        var config = Path.Combine(root, "Config Shared Texture");
        var cache = Path.Combine(root, "Cache Shared Texture");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var store = new InstantEdit.Studio.Services.Backups.ModBackupStore(config);
        var result = ItemRemoval.Apply(ModProject.Load(mod), store, cache, "Top", files, read.ManipulationsByItem.GetValueOrDefault(top!.Key) ?? [], [], null);

        var after = PenumbraModMeta.Load(mod);
        Require(result.Files >= 1 + materials.Count && !after.TryGetFile(OptionRef.Default, TopModel, out _)
                && materials.All(m => !after.TryGetFile(OptionRef.Default, m, out _)),
            $"the top's model and material entries are gone ({result.Files} taken out)");
        Require(after.TryGetFile(OptionRef.Default, normalPath, out var stillRel) && PathNormalizer.SameRel(stillRel, normalRel)
                && File.Exists(PathNormalizer.ToDiskPath(mod, stillRel)),
            "the shared normal's entry and file stay");

        var backup = store.For(mod).FirstOrDefault(e => e.Label == "Remove Top");
        Require(backup != null, $"a backup named Remove Top exists ({string.Join(", ", store.For(mod).Select(e => e.Label))})");
        var restored = store.Restore(backup!.Id, mod, cache, new FakeReloader());
        var back = PenumbraModMeta.Load(mod);
        Require(restored.Skipped.Count == 0 && back.TryGetFile(OptionRef.Default, TopModel, out var backRel) && PathNormalizer.SameRel(backRel, modelRel)
                && File.Exists(PathNormalizer.ToDiskPath(mod, backRel)) && materials.All(m => back.TryGetFile(OptionRef.Default, m, out _)),
            $"restoring the backup brings the entries and files back (skipped: {string.Join(", ", restored.Skipped)})");
    }

    /// <summary>The top (material a, with a normal) and a coat whose material points at the top's normal.</summary>
    private static async Task<(string Mod, string NormalPath)> BuildShared(string root, string name)
    {
        var sources = Path.Combine(root, name + " Sources");
        Directory.CreateDirectory(sources);
        var model = Path.Combine(sources, "top.mdl");
        File.WriteAllBytes(model, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var normal = Path.Combine(sources, "normal.tex");
        File.WriteAllBytes(normal, TextureEditScenarios.Tex(Bc7, 64, 64, 1, 140));

        var preset = MaterialPresets.All.First(p => p.Name == "Gear with Diffuse");
        var a = MaterialSetup.FromPreset(preset, "mt_c0101e6000_top_a");
        var c = MaterialSetup.FromPreset(preset, "mt_c0101e6001_top_a");
        foreach (var tex in a.Textures.Concat(c.Textures))
            tex.UseWhiteDummy = true;
        var topNormal = Slot(a, TextureType.Normal)!;
        topNormal.UseWhiteDummy = false;
        topNormal.SourcePath    = normal;
        topNormal.Compression   = TextureCompression.Auto;
        var normalPath = PathNormalizer.GamePath(new GearSubject(TopItem).TextureGamePath(MaterialNaming.ComposeTextureName(a.Name, topNormal.Postfix)));
        var coatNormal = Slot(c, TextureType.Normal)!;
        coatNormal.UseWhiteDummy  = false;
        coatNormal.SharedGamePath = normalPath;

        ItemBuildRequest Item(GameDataService.GameItem gear, MaterialSetup material) => new()
        {
            Subject             = new GearSubject(gear),
            Models              = new List<RaceModelEntry> { new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default } },
            Materials           = new List<MaterialSetup> { material },
            ModelMaterialSlots  = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 } },
            NativeRaces         = new HashSet<RaceGender> { HyurM },
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
        };

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest> { Item(TopItem, a), Item(CoatItem, c) },
        }).Task;
        Require(build.FatalError == null, $"the mod is built ({build.FatalError})");
        return (Path.Combine(modRoot, name), normalPath);
    }

    // ── Animations ───────────────────────────────────────────────────────────

    private static readonly AnimationTarget DanceTarget = new(AnimationSubject.EmoteTag | 900, "Fake Dance", 0, "/fakedance",
        [new AnimationTimelineRef(1, "emote/fake_dance", "Loop", true, null)]);

    /// <summary>
    /// An emote added to the built mod reads as its item with no files; its files saved through the
    /// write path are in the mod, and the mod reads back as the emote, compiling to what was written.
    /// </summary>
    private static async Task LiveAddEmote(string root)
    {
        var mod = await Build(root, "Add Emote");
        var dance = new AnimationSubject(DanceTarget);
        var added = new AddedItem { Key = dance.Key, Name = dance.DisplayName, Option = OptionRef.Default.Serialize() };
        var fresh = Read(mod, [added]);
        var item = fresh.Items.SingleOrDefault(i => i.Subject is AnimationSubject);
        Require(item?.Animation is { HasWork: false } && item.Meta.Option == PackPlace.Default,
            $"the added emote reads as its item, with no files yet ({string.Join(", ", fresh.Items.Select(i => i.Subject.DisplayName))})");
        var baseline = CompileEmote(item!);
        Require(baseline.Files.Count == 0, "it compiles to nothing");

        var sources = Path.Combine(root, "Add Emote Sources");
        Directory.CreateDirectory(sources);
        var papSource = Path.Combine(sources, "dance.pap");
        var tmbSource = Path.Combine(sources, "dance.tmb");
        File.WriteAllBytes(papSource, Enumerable.Range(0, 64).Select(i => (byte)(i * 3)).ToArray());
        File.WriteAllBytes(tmbSource, Enumerable.Range(0, 32).Select(i => (byte)(i * 5 + 1)).ToArray());
        var row = item!.Animation!.Timelines.Single(t => t.Key == "emote/fake_dance");
        row.PapSource = papSource;
        row.TmbSource = tmbSource;
        item.Animation.Races = ["0101"];
        var plan = LiveReconciler.Plan(baseline, CompileEmote(item), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 2 && plan.Clear.Count == 0, $"the emote's files are set ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");
        var report = await new WriteJob(Request(mod, Live(plan, PenumbraModMeta.Load(mod)))).Task;
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"they are written ({Describe(report)})");

        const string papPath = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance.pap";
        const string tmbPath = "chara/action/emote/fake_dance.tmb";
        var meta = PenumbraModMeta.Load(mod);
        bool hasPap = meta.TryGetFile(OptionRef.Default, papPath, out var papRel);
        bool hasTmb = meta.TryGetFile(OptionRef.Default, tmbPath, out var tmbRel);
        Require(hasPap && hasTmb
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, papRel)).AsSpan().SequenceEqual(File.ReadAllBytes(papSource))
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, tmbRel)).AsSpan().SequenceEqual(File.ReadAllBytes(tmbSource)),
            $"the mod has the pap and the tmb at the emote's paths ({papRel}, {tmbRel})");

        var read = Read(mod, [added]);
        var back = read.Items.SingleOrDefault(i => i.Subject is AnimationSubject);
        var backRow = back?.Animation?.Timelines.FirstOrDefault(t => t.Key == "emote/fake_dance");
        static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        Require(backRow != null && Same(backRow.PapSource, PathNormalizer.ToDiskPath(mod, papRel)) && Same(backRow.TmbSource, PathNormalizer.ToDiskPath(mod, tmbRel))
                && back!.Animation!.Races.SequenceEqual(["0101"]),
            $"the mod reads back as the emote with its files ({backRow?.PapSource}, {backRow?.TmbSource})");
        var compile = CompileEmote(back!);
        var written = new[] { WriteConflict.KeyFor(OptionRef.Default, papPath), WriteConflict.KeyFor(OptionRef.Default, tmbPath) };
        Require(compile.Files.Keys.Order(StringComparer.Ordinal).SequenceEqual(written.Order(StringComparer.Ordinal))
                && LiveReconciler.Plan(compile, CompileEmote(back!), NoneBefore, NoneApplied, NoneShared).IsEmpty,
            $"and compiles to what was written, with nothing to save ({string.Join(", ", compile.Files.Keys)})");
    }

    /// <summary>An animation item's request as <c>PortSession.ItemRequest</c> makes it, for Hyur men alone.</summary>
    private static LiveCompile CompileEmote(PortItem item) => LiveCompiler.Compile(new ItemBuildRequest
    {
        Option             = item.Meta.Option ?? PackPlace.Default,
        Subject            = item.Subject,
        Models             = new List<RaceModelEntry>(),
        Materials          = new List<MaterialSetup>(),
        ModelMaterialSlots = new List<ModelMaterialSlot>(),
        NativeRaces        = new HashSet<RaceGender>(),
        AnimationFiles     = InstantEdit.Studio.Services.Animation.AnimationPathPlanner.Plan(item.Animation!, [HyurM.RaceCode], path => path),
    }, new LiveCompileInputs
    {
        OptionOf   = place => place == PackPlace.Default ? OptionRef.Default : null,
        PresetPath = MaterialPresetLibrary.FindPresetPath,
    });

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Reads the mod, sets material a's normal to BC5, saves and writes it.</summary>
    private static async Task<(string NormalPath, string OwnRel, List<ResourceReplacement> Replacements, WriteReport Report)> EditNormal(string mod)
    {
        var read = Read(mod);
        var item = read.Items.Single(i => i.Subject is GearSubject);
        var normal = Slot(MaterialNamed(item, "_a")!, TextureType.Normal)!;
        var normalPath = PathNormalizer.GamePath(normal.GamePath);
        var meta = PenumbraModMeta.Load(mod);
        Require(meta.TryGetFile(OptionRef.Default, normalPath, out var ownRel), $"the normal is one of the mod's files ({normalPath})");
        var filesBefore = Files(meta);

        var baseline = Compile(item, read);
        normal.Compression = TextureCompression.Bc5;
        var plan = LiveReconciler.Plan(baseline, Compile(item, read), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 1 && plan.Clear.Count == 0 && PathNormalizer.GamePath(plan.Set[0].GamePath) == normalPath,
            $"the edit sets the normal's recipe only ({string.Join(", ", plan.Set.Select(r => r.GamePath))})");

        var replacements = Live(plan, meta);
        var report = await new WriteJob(Request(mod, replacements)).Task;

        var filesAfter = Files(PenumbraModMeta.Load(mod));
        var changed = filesBefore.Keys.Union(filesAfter.Keys)
            .Where(k => !filesBefore.TryGetValue(k, out var x) || !filesAfter.TryGetValue(k, out var y) || !PathNormalizer.SameRel(x, y)).ToList();
        Require(changed.SequenceEqual([WriteConflict.KeyFor(OptionRef.Default, normalPath)]),
            $"meta.json changes at the normal's entry only ({string.Join(", ", changed)})");
        return (normalPath, ownRel, replacements, report);
    }

    private static Dictionary<string, string> Files(PenumbraModMeta meta)
        => meta.AllFiles().ToDictionary(f => WriteConflict.KeyFor(f.Option, f.GamePath), f => f.RelPath, StringComparer.Ordinal);

    private static List<string> TextureNames(MtrlInfo material)
        => material.TextureOffsets.Select(t => PathNormalizer.GamePath(t.Path)).ToList();

    /// <summary>What <c>ModSession.ApplyLive</c> puts in the sidecar for a plan's sets (with nothing in it before).</summary>
    private static List<ResourceReplacement> Live(LivePlan plan, PenumbraModMeta meta)
    {
        Require(plan.Clear.Count == 0, "the plan takes nothing out");
        return plan.Set.Select(set =>
        {
            var recipe = set.Clone();
            recipe.GamePath = PathNormalizer.GamePath(recipe.GamePath);
            recipe.IsNew = !meta.TryGetFile(OptionRef.Parse(recipe.Option), recipe.GamePath, out _);
            return recipe;
        }).ToList();
    }

    private static WriteRequest Request(string mod, List<ResourceReplacement> replacements)
    {
        var request = new WriteRequest
        {
            ModPath         = mod,
            ModFolderName   = Path.GetFileName(mod),
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            Vanilla         = Vanilla(),
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
        };
        request.Replacements.AddRange(replacements);
        return request;
    }

    private static string Describe(WriteReport report)
        => $"{report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == WriteOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))}";

    private static MaterialSetup? MaterialNamed(PortItem item, string suffix)
        => item.Materials.FirstOrDefault(m => Path.GetFileNameWithoutExtension(m.FromMod.Length > 0 ? m.FromMod : m.Name).EndsWith(suffix, StringComparison.Ordinal));

    private static TextureSlot? Slot(MaterialSetup material, TextureType type) => material.Textures.FirstOrDefault(t => t.Type == type);

    private static FakeVanillaFiles Vanilla() => new FakeVanillaFiles().Add(TopModel, InstantEdit.TestSupport.TestModels.TwoMeshModel());

    // ── An item's effect ─────────────────────────────────────────────────────

    private const string GameEffect    = "vfx/test/eff/glow.avfx";
    private const string EffectTexture = "vfx/test/texture/glow_t.atex";

    private static readonly ItemEffectTarget TopEffect = new(6000, ItemEffectSlot.Body);
    private static readonly byte[] GameEffectBytes  = [9, 8, 7, 6];
    private static readonly byte[] GlowBytes        = [1, 2, 3, 4];
    private static readonly byte[] GlowTextureBytes = TextureEditScenarios.Tex(Bc3, 16, 16, 1, 140);   // an open mod's writer checks a texture it copies

    /// <summary>
    /// A build with an effect: its file under its number with the file it needs (or a copy of the game's), the
    /// item's rows naming the number, and the mod read back as the item with that effect, which compiles to
    /// what the build wrote.
    /// </summary>
    private static async Task EffectBuilt(string root)
    {
        foreach (var (name, materials, fromGame) in new[] { ("Effect Built", false, false), ("Effect Built Materials", true, false), ("Effect Built Game", false, true) })
        {
            string which = fromGame ? "from the game" : materials ? "with materials" : "without materials";
            var mod = await BuildEffectMod(root, name, materials, fromGame ? new ItemEffectSetup { GamePath = GameEffect } : LibraryEffect(root, name));
            var meta = PenumbraModMeta.Load(mod);
            string effectPath = TopEffect.EffectPath(1);
            bool hasEffect = meta.TryGetFile(OptionRef.Default, effectPath, out var rel);
            bool hasTexture = meta.TryGetFile(OptionRef.Default, EffectTexture, out var textureRel);
            Require(hasEffect && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)).SequenceEqual(fromGame ? GameEffectBytes : GlowBytes)
                    && (fromGame ? !hasTexture : hasTexture && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, textureRel)).SequenceEqual(GlowTextureBytes)),
                $"effect built {which}: the effect's file is under its number, {(fromGame ? "a copy of the game's" : "beside the file it needs")} ({rel}, {textureRel})");
            var rows = ImcRows(meta);
            Require(rows.SequenceEqual(TopRows(materials, effect: true)),
                $"effect built {which}: every row names the number, the default row with the game's own folder ({string.Join(" ", rows)})");

            var vanilla = EffectVanilla();
            var read = Read(mod, vanilla: vanilla);
            var top = read.Items.SingleOrDefault(i => i.Subject is GearSubject);
            Require(top?.Meta.Effect is { Number: 1, GamePath: "" } effect && effect.Files.Count == 0 && hasEffect
                    && SamePath(effect.File, PathNormalizer.ToDiskPath(mod, rel)) && top.Materials.Count == (materials ? 1 : 0),
                $"effect built {which}: the mod reads back as the top with that effect, its file the mod's own ({top?.Meta.Effect?.Number}, {top?.Meta.Effect?.File})");
            if (top == null)
                continue;

            var compile = CompileEffect(top, read, meta);
            var differ = MetaDiffers(compile, meta);
            Require(differ.Count == 0, $"effect built {which}: the read item compiles to the rows the build wrote (differ: {string.Join(", ", differ)})");
            var written = Files(meta).Keys.ToHashSet(StringComparer.Ordinal);
            var made = compile.Files.Keys.ToHashSet(StringComparer.Ordinal);
            string[] notMade = fromGame ? [] : [WriteConflict.KeyFor(OptionRef.Default, EffectTexture)];
            Require(made.IsSubsetOf(written) && written.Except(made).SequenceEqual(notMade)
                    && compile.Files.GetValueOrDefault(WriteConflict.KeyFor(OptionRef.Default, effectPath)) is { } own && !SourceLinks.LinksOutside(own, mod),
                $"effect built {which}: and to its files, the effect's own among them (not made: {string.Join(", ", written.Except(made))}; extra: {string.Join(", ", made.Except(written))})");
            var again = Read(mod, vanilla: vanilla).Items.Single(i => i.Subject is GearSubject);
            Require(LiveReconciler.Plan(compile, CompileEffect(again, read, meta), NoneBefore, NoneApplied, NoneShared,
                    new LiveMetaState { Holds = HoldsOf(read, top) }).IsEmpty,
                $"effect built {which}: saved as read, nothing changes");
        }
    }

    /// <summary>
    /// An effect set on an item of an open mod, written through the mod editor's session and read back: a game
    /// effect and one of the user's own with the file it needs, on an item without and with materials. Then
    /// Remove effect, in a window opened later.
    /// </summary>
    private static async Task EffectSavedLive(string root)
    {
        foreach (var (name, materials, fromGame) in new[] { ("Game", false, true), ("Library", false, false), ("Library Materials", true, false) })
        {
            string which = $"effect saved ({name})";
            var mod = await BuildEffectMod(root, "Effect Live " + name, materials, null);
            var vanilla = EffectVanilla();
            var meta = PenumbraModMeta.Load(mod);
            Require(ImcRows(meta).SequenceEqual(TopRows(materials, effect: false)), $"{which}: the mod starts with the rows its materials need, and no other");

            var (project, session) = AdoptionScenarios.Open(mod);
            var read = Read(mod, vanilla: vanilla);
            var top = read.Items.Single(i => i.Subject is GearSubject);
            var baseline = CompileEffect(top, read, meta);
            top.Meta.Effect = fromGame ? new ItemEffectSetup { GamePath = GameEffect } : LibraryEffect(root, "Effect Live " + name);
            var plan = LiveReconciler.Plan(baseline, CompileEffect(top, read, meta), NoneBefore, NoneApplied, NoneShared,
                new LiveMetaState { Holds = HoldsOf(read, top) });
            string effectPath = TopEffect.EffectPath(1);
            string effectKey = WriteConflict.KeyFor(OptionRef.Default, effectPath);
            string[] sets = fromGame ? [effectPath] : [effectPath, EffectTexture];
            Require(plan.Set.Select(s => PathNormalizer.GamePath(s.GamePath)).Order(StringComparer.Ordinal).SequenceEqual(sets)
                    && plan.Set.All(s => !s.Removes && SourceLinks.LinksOutside(s, mod))
                    && plan.Write.Count == 3 && plan.Write.All(m => !m.Removes) && plan.Clear.Count == 0 && plan.Unwrite.Count == 0,
                $"{which}: the save sets the effect's files and writes the item's rows ({string.Join(", ", plan.Set.Select(s => s.GamePath))}; {plan.Write.Count} rows)");

            Require(session.ApplyLive(plan), $"{which}: the save changes the mod's set-up");
            session.Flush();
            var request = SessionRequest(project, vanilla);
            var report = await new WriteJob(request).Task;
            Require(report.FatalError == null && report.Failed == 0 && report.Conflicts.Count == 0, $"{which}: it is written ({Describe(report)})");
            project.AdoptLedger(report.NewLedger!);
            project.RefreshFromDisk(force: true);
            var adopted = session.AdoptWritten(request.Replacements);
            Require(project.Sidecar.Replacements.Count == 0 && adopted.Contains(effectKey) && adopted.Count == sets.Length,
                $"{which}: written, the effect's files are the mod's own and nothing is set up from a file outside it ({string.Join(", ", adopted)})");

            meta = PenumbraModMeta.Load(mod);
            bool hasEffect = meta.TryGetFile(OptionRef.Default, effectPath, out var rel);
            Require(hasEffect && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)).SequenceEqual(fromGame ? GameEffectBytes : GlowBytes)
                    && (fromGame || meta.TryGetFile(OptionRef.Default, EffectTexture, out var textureRel)
                        && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, textureRel)).SequenceEqual(GlowTextureBytes)),
                $"{which}: the mod has the effect's file under its number, {(fromGame ? "a copy of the game's" : "with the file it needs")} ({rel})");
            var rows = ImcRows(meta);
            Require(rows.SequenceEqual(TopRows(materials, effect: true)), $"{which}: and the rows naming it ({string.Join(" ", rows)})");
            if (!hasEffect)
                continue;

            // Read back: the item has the effect as the mod's own file, and compiles to what the mod holds.
            var after = Read(mod, vanilla: vanilla);
            var saved = after.Items.Single(i => i.Subject is GearSubject);
            Require(saved.Meta.Effect is { Number: 1, GamePath: "" } has && has.Files.Count == 0 && SamePath(has.File, PathNormalizer.ToDiskPath(mod, rel)),
                $"{which}: read back, the item has the effect under its number as the mod's own file ({saved.Meta.Effect?.Number}, {saved.Meta.Effect?.File})");
            var compile = CompileEffect(saved, after, meta);
            var differ = MetaDiffers(compile, meta);
            Require(differ.Count == 0 && compile.Files.GetValueOrDefault(effectKey) is { } own && !SourceLinks.LinksOutside(own, mod)
                    && !compile.Files.ContainsKey(WriteConflict.KeyFor(OptionRef.Default, EffectTexture)),
                $"{which}: and compiles to the rows the mod holds and its own effect file (differ: {string.Join(", ", differ)})");
            var next = new LivePlan();
            next.Write.AddRange(compile.Manipulations);
            Require(!session.ApplyLive(next) && LiveReconciler.Plan(compile, CompileEffect(Read(mod, vanilla: vanilla).Items.Single(i => i.Subject is GearSubject), after, meta),
                    NoneBefore, NoneApplied, NoneShared, new LiveMetaState { Holds = HoldsOf(after, saved) }).IsEmpty,
                $"{which}: the next save of the item changes nothing");

            // Remove effect, in a window opened later: the file's entry and the rows the effect added go.
            var (project2, session2) = AdoptionScenarios.Open(mod);
            saved.Meta.Effect = null;
            var gone = LiveReconciler.Plan(compile, CompileEffect(saved, after, meta), NoneBefore, NoneApplied, NoneShared,
                new LiveMetaState { Holds = HoldsOf(after, saved) });
            Require(gone.Set.Count == 1 && gone.Set[0].Removes && PathNormalizer.GamePath(gone.Set[0].GamePath) == effectPath
                    && gone.Write.Count == 3 && gone.Write.Count(m => m.Removes) == (materials ? 1 : 3) && gone.Clear.Count == 0,
                $"{which}: Remove effect takes out the file's entry and the rows the effect added ({string.Join(", ", gone.Set.Select(s => s.GamePath))}; {gone.Write.Count(m => m.Removes)} of {gone.Write.Count} rows out)");
            Require(session2.ApplyLive(gone), $"{which}: removing it changes the mod's set-up");
            session2.Flush();
            var request2 = SessionRequest(project2, vanilla);
            var report2 = await new WriteJob(request2).Task;
            Require(report2.FatalError == null && report2.Failed == 0 && report2.Conflicts.Count == 0, $"{which}: the removal is written ({Describe(report2)})");

            var metaAfter = PenumbraModMeta.Load(mod);
            var rowsAfter = ImcRows(metaAfter);
            Require(!metaAfter.TryGetFile(OptionRef.Default, effectPath, out _) && rowsAfter.SequenceEqual(TopRows(materials, effect: false))
                    && (fromGame || metaAfter.TryGetFile(OptionRef.Default, EffectTexture, out _)),
                $"{which}: the mod is back to the rows it had, without the effect's entry ({string.Join(" ", rowsAfter)})");
            var cleared = Read(mod, vanilla: vanilla).Items.Single(i => i.Subject is GearSubject);
            Require(cleared.Meta.Effect == null && cleared.Meta.IsEmpty, $"{which}: read back, the item has no effect");
        }
    }

    /// <summary>
    /// An effect on a top whose parts are tagged. Where the game's variants agree, the part toggle group carries
    /// the item's whole entry, the number and the folder included: from a build, and when the effect is set in
    /// an open mod, whose group made by a build is no reason to refuse it; Remove effect puts the group back to
    /// the mask alone. Where the variants differ, a build with the effect makes no group.
    /// </summary>
    private static async Task EffectWithPartToggles(string root)
    {
        const string which = "effect with part toggles";
        var made = PartToggleGroups.IdFor(EquipSlot.Body, 6000);
        (int, int, int, int)[] numbered = [(0, 2, 1, 2), (1, 2, 1, 2), (2, 2, 1, 2)];
        PortItem TopOf(ModItems items) => items.Items.Single(i => i.Subject is GearSubject);

        // Built with the effect.
        var built = await BuildEffectMod(root, "Effect Parts Built", false, LibraryEffect(root, "Effect Parts Built"), tagged: true, agree: true);
        var builtMeta = PenumbraModMeta.Load(built);
        var vanilla = EffectVanilla(agree: true);
        Require(GroupEntry(builtMeta.CopyGroup(made.ToString())) is (2, 1, 2, false) && ImcRows(builtMeta).SequenceEqual(numbered),
            $"{which}: a build's group carries the item's entry, the number and the folder included ({GroupEntry(builtMeta.CopyGroup(made.ToString()))})");
        var builtRead = Read(built, vanilla: vanilla);
        var builtTop = TopOf(builtRead);
        Require(builtTop.Meta.Effect is { Number: 1 } && builtRead.PartToggles.GetValueOrDefault(builtTop.Key) is { } own && Guid.TryParse(own, out var ownId) && ownId == made,
            $"{which}: read back, the item has its effect, and the group is its part toggles at the id a build gives it");
        Require(ItemEffectModWrite.Problem(builtMeta, OptionRef.Default, TopEffect, made.ToString()) == null
                && ItemEffectModWrite.Problem(builtMeta, OptionRef.Default, TopEffect) != null,
            $"{which}: that group is no reason to refuse the item an effect in the open mod, as any other IMC group on it is");
        var builtCompile = CompileEffect(builtTop, builtRead, builtMeta, agree: true);
        var builtDiffer = MetaDiffers(builtCompile, builtMeta);
        Require(builtDiffer.Count == 0 && builtCompile.Groups.SingleOrDefault()?.Imc is { OnlyAttributes: false, Entry: { VfxId: 1, MaterialId: 2 } }
                && LiveReconciler.Plan(builtCompile, CompileEffect(TopOf(Read(built, vanilla: vanilla)), builtRead, builtMeta, agree: true), NoneBefore, NoneApplied, NoneShared,
                    new LiveMetaState { Holds = HoldsOf(builtRead, builtTop) }).IsEmpty,
            $"{which}: the read item compiles to the rows and the group the build wrote (differ: {string.Join(", ", builtDiffer)})");

        // Set in an open mod whose group, made by a build, changes the mask alone.
        var mod = await BuildEffectMod(root, "Effect Parts Live", false, null, tagged: true, agree: true);
        var meta = PenumbraModMeta.Load(mod);
        Require(GroupEntry(meta.CopyGroup(made.ToString())) is { MaskOnly: true } && ImcRows(meta).Count == 0,
            $"{which}: without an effect the build's group changes the mask alone, and the mod has no rows");
        var (project, session) = AdoptionScenarios.Open(mod);
        var read = Read(mod, vanilla: vanilla);
        var top = TopOf(read);
        Require(ItemEffectModWrite.Problem(meta, OptionRef.Default, TopEffect, made.ToString()) == null, $"{which}: the open mod takes an effect on the item");

        // Where that group could not carry the effect's entry it refuses the effect, as any other IMC group does (ruled 2026-12-09).
        SetupEffectNumber Probe(bool agree) => new(TopEffect, 1, PlaceRows(meta, agree)(top, TopEffect), Fixed: false, null);
        Require(SetupEffectPlan.PartsCarry(Probe(agree: true), EquipSlot.Body, false, null, inOption: false)
                && !SetupEffectPlan.PartsCarry(Probe(agree: true), EquipSlot.Body, false, null, inOption: true)
                && !SetupEffectPlan.PartsCarry(Probe(agree: false), EquipSlot.Body, false, null, inOption: false),
            $"{which}: the group can carry an effect's entry only where the variants agree and the item is in no option");
        int asked = 0;
        Require(SetupEffectPlan.ModProblem(meta, OptionRef.Default, TopEffect, made, () => true) == null
                && ItemEffectModWrite.Problem(meta, OptionRef.Default, TopEffect) is { } groupSays
                && SetupEffectPlan.ModProblem(meta, OptionRef.Default, TopEffect, made, () => false) == groupSays
                && SetupEffectPlan.ModProblem(meta, OptionRef.Default, TopEffect, Guid.Empty, () => { asked++; return true; }) == groupSays && asked == 0,
            $"{which}: where it can't, the open mod refuses the effect with the group's sentence, as for a group not made here");
        var baseline = CompileEffect(top, read, meta, agree: true);
        top.Meta.Effect = LibraryEffect(root, "Effect Parts Live");
        var plan = LiveReconciler.Plan(baseline, CompileEffect(top, read, meta, agree: true), NoneBefore, NoneApplied, NoneShared,
            new LiveMetaState { Holds = HoldsOf(read, top) });
        Require(plan.SetGroups.Count == 1 && GroupEntry(Newtonsoft.Json.Linq.JObject.Parse(plan.SetGroups[0].Json)) is (2, 1, 2, false)
                && plan.ClearGroups.Count == 0 && plan.Write.Count == 3 && plan.Write.All(m => !m.Removes),
            $"{which}: the save rewrites the group with the item's entry, beside its rows ({plan.SetGroups.Count} groups, {plan.Write.Count} rows)");

        Require(session.ApplyLive(plan), $"{which}: the save changes the mod's set-up");
        session.Flush();
        var request = SessionRequest(project, vanilla);
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Failed == 0 && report.Conflicts.Count == 0, $"{which}: it is written ({Describe(report)})");
        project.AdoptLedger(report.NewLedger!);
        project.RefreshFromDisk(force: true);
        session.AdoptWritten(request.Replacements);

        meta = PenumbraModMeta.Load(mod);
        var written = meta.CopyGroup(made.ToString());
        Require(GroupEntry(written) is (2, 1, 2, false) && ImcRows(meta).SequenceEqual(numbered)
                && (written?["Options"] as Newtonsoft.Json.Linq.JArray)?.Select(o => (string?)o["Name"]).SequenceEqual(["A", "B"]) == true,
            $"{which}: written, the mod's group carries the number and the folder, with the parts it had ({GroupEntry(written)})");
        var after = Read(mod, vanilla: vanilla);
        var saved = TopOf(after);
        var compile = CompileEffect(saved, after, meta, agree: true);
        var differ = MetaDiffers(compile, meta);
        var next = new LivePlan();
        next.Write.AddRange(compile.Manipulations);
        next.SetGroups.AddRange(compile.Groups.Select(g => new OwnedGroup { Id = g.Id.ToString(), Json = ModMetaWriter.GroupJson(g), Label = compile.Label }));
        Require(saved.Meta.Effect is { Number: 1 } && after.PartToggles.ContainsKey(saved.Key) && differ.Count == 0 && !session.ApplyLive(next)
                && LiveReconciler.Plan(compile, CompileEffect(TopOf(Read(mod, vanilla: vanilla)), after, meta, agree: true), NoneBefore, NoneApplied, NoneShared,
                    new LiveMetaState { Holds = HoldsOf(after, saved) }).IsEmpty,
            $"{which}: read back, the item has its effect and its part toggles, and the next save changes nothing (differ: {string.Join(", ", differ)})");

        // Remove effect, in a window opened later: the rows go, and the group changes the mask alone again.
        var (project2, session2) = AdoptionScenarios.Open(mod);
        saved.Meta.Effect = null;
        var gone = LiveReconciler.Plan(compile, CompileEffect(saved, after, meta, agree: true), NoneBefore, NoneApplied, NoneShared,
            new LiveMetaState { Holds = HoldsOf(after, saved) });
        Require(gone.SetGroups.Count == 1 && GroupEntry(Newtonsoft.Json.Linq.JObject.Parse(gone.SetGroups[0].Json)) is { MaskOnly: true }
                && gone.ClearGroups.Count == 0 && gone.Write.Count == 3 && gone.Write.All(m => m.Removes),
            $"{which}: Remove effect takes the rows out and puts the group back to the mask alone ({gone.SetGroups.Count} groups, {gone.Write.Count(m => m.Removes)} rows out)");
        Require(session2.ApplyLive(gone), $"{which}: removing it changes the mod's set-up");
        session2.Flush();
        var report2 = await new WriteJob(SessionRequest(project2, vanilla)).Task;
        Require(report2.FatalError == null && report2.Failed == 0 && report2.Conflicts.Count == 0, $"{which}: the removal is written ({Describe(report2)})");
        var metaAfter = PenumbraModMeta.Load(mod);
        Require(GroupEntry(metaAfter.CopyGroup(made.ToString())) is { MaskOnly: true } && ImcRows(metaAfter).Count == 0
                && !metaAfter.TryGetFile(OptionRef.Default, TopEffect.EffectPath(1), out _),
            $"{which}: the mod is back to a group of the mask alone, without rows or the effect's entry ({GroupEntry(metaAfter.CopyGroup(made.ToString()))})");

        // Variants reading different folders: a group would point them all at one.
        var differing = await BuildEffectMod(root, "Effect Parts Differ", false, LibraryEffect(root, "Effect Parts Differ"), tagged: true);
        var differingMeta = PenumbraModMeta.Load(differing);
        Require(differingMeta.CopyGroup(made.ToString()) == null && differingMeta.Groups.Count == 0 && ImcRows(differingMeta).SequenceEqual(TopRows(false, effect: true)),
            $"{which}: where the variants differ, a build with the effect writes its rows and makes no group ({differingMeta.Groups.Count} groups)");
    }

    /// <summary>
    /// An effect on a top with no model, as a build writes it: the mod reads back as the top with that effect and the
    /// rows naming it. Remove effect, in a window opened later, takes out the effect's entry and the rows; so does
    /// removing the item.
    /// </summary>
    private static async Task EffectWithoutModel(string root)
    {
        string effectPath = TopEffect.EffectPath(1);
        string effectKey = WriteConflict.KeyFor(OptionRef.Default, effectPath);
        var vanilla = EffectVanilla();
        foreach (bool wholeItem in new[] { false, true })
        {
            string name = wholeItem ? "Effect Alone Item" : "Effect Alone";
            string which = wholeItem ? "effect without a model, item removed" : "effect without a model";
            var mod = await BuildEffectMod(root, name, false, LibraryEffect(root, name), withModel: false);
            var meta = PenumbraModMeta.Load(mod);
            Require(meta.TryGetFile(OptionRef.Default, effectPath, out _) && ImcRows(meta).SequenceEqual(TopRows(false, effect: true)),
                $"{which}: the build writes the effect's file and the rows naming it ({string.Join(" ", ImcRows(meta))})");

            var read = Read(mod, vanilla: vanilla);
            var top = read.Items.SingleOrDefault(i => i.Subject is GearSubject);
            Require(top?.Meta.Effect is { Number: 1 } && top.Models.Count == 0 && HoldsOf(read, top).Count == 3,
                $"{which}: read back as the top with its effect and its rows ({string.Join(", ", read.Items.Select(i => i.Subject.DisplayName))}; {top?.Meta.Effect?.Number})");
            if (top == null)
                continue;
            var compile = CompileEffect(top, read, meta);
            Require(compile.Files.ContainsKey(effectKey) && MetaDiffers(compile, meta).Count == 0,
                $"{which}: the read item compiles to its effect's file and rows (differ: {string.Join(", ", MetaDiffers(compile, meta))})");

            if (!wholeItem)
            {
                var (project, session) = AdoptionScenarios.Open(mod);
                top.Meta.Effect = null;
                var gone = LiveReconciler.Plan(compile, CompileEffect(top, read, meta), NoneBefore, NoneApplied, NoneShared,
                    new LiveMetaState { Holds = HoldsOf(read, top) });
                Require(gone.Set.Count == 1 && gone.Set[0].Removes && PathNormalizer.GamePath(gone.Set[0].GamePath) == effectPath
                        && gone.Write.Count == 3 && gone.Write.All(m => m.Removes),
                    $"{which}: Remove effect takes out the effect's entry and its rows ({gone.Set.Count} files, {gone.Write.Count(m => m.Removes)} rows out)");
                Require(session.ApplyLive(gone), $"{which}: removing it changes the mod's set-up");
                session.Flush();
                var report = await new WriteJob(SessionRequest(project, vanilla)).Task;
                Require(report.FatalError == null && report.Failed == 0 && report.Conflicts.Count == 0, $"{which}: the removal is written ({Describe(report)})");
            }
            else
            {
                var config = Path.Combine(root, "Config " + name);
                var cache = Path.Combine(root, "Cache " + name);
                Directory.CreateDirectory(config);
                Directory.CreateDirectory(cache);
                var files = ItemRemoval.FilesOf(compile, [], []);
                ItemRemoval.Apply(ModProject.Load(mod), new InstantEdit.Studio.Services.Backups.ModBackupStore(config), cache, "Top", files,
                    read.ManipulationsByItem.GetValueOrDefault(top.Key) ?? [], [], null);
            }

            var after = PenumbraModMeta.Load(mod);
            Require(!after.TryGetFile(OptionRef.Default, effectPath, out _) && ImcRows(after).Count == 0,
                $"{which}: the mod has neither the effect's entry nor its rows ({string.Join(" ", ImcRows(after))})");
        }
    }

    /// <summary>What an IMC group writes to every variant, as (material folder, effect, sound), and whether it changes the mask alone.</summary>
    private static (int Material, int Vfx, int Sound, bool MaskOnly)? GroupEntry(Newtonsoft.Json.Linq.JObject? group)
        => group?["DefaultEntry"] is Newtonsoft.Json.Linq.JObject entry
            ? ((int)entry["MaterialId"]!, (int)entry["VfxId"]!, (int)entry["SoundId"]!, (bool?)group["OnlyAttributes"] == true)
            : null;

    /// <summary>
    /// The set's IMC file as the game has it: the body's variants read material folders 2, 2 and 3 and play
    /// sounds 2, 2 and 1 (folder 2 and sound 2 throughout with <paramref name="agree"/>), with no effect; the
    /// other four parts are plain.
    /// </summary>
    private static byte[] TopImc(bool agree = false)
    {
        (byte Material, byte Sound)[] body = agree ? [(2, 2), (2, 2), (2, 2)] : [(2, 2), (2, 2), (3, 1)];
        var bytes = new byte[4 + body.Length * 5 * 6];
        bytes[0] = (byte)(body.Length - 1);   // the variants after the default one
        bytes[2] = 0x1F;                      // five parts
        for (int v = 0; v < body.Length; v++)
            for (int p = 0; p < 5; p++)
            {
                int at = 4 + (v * 5 + p) * 6;
                bool own = p == TopEffect.Part;
                int mask = 0x3FF | (own ? body[v].Sound << 10 : 0);
                bytes[at]     = own ? body[v].Material : (byte)1;
                bytes[at + 2] = (byte)mask;
                bytes[at + 3] = (byte)(mask >> 8);
            }
        return bytes;
    }

    /// <summary>The top's rows a mod should hold, as (variant, material folder, effect, sound).</summary>
    private static (int, int, int, int)[] TopRows(bool materials, bool effect)
    {
        if (!effect)
            return materials ? new[] { (1, 1, 0, 2), (2, 1, 0, 1) } : Array.Empty<(int, int, int, int)>();
        return materials ? new[] { (0, 2, 1, 2), (1, 1, 1, 2), (2, 1, 1, 1) } : new[] { (0, 2, 1, 2), (1, 2, 1, 2), (2, 3, 1, 1) };
    }

    /// <summary>The top's IMC rows in the mod's default files, by variant: (variant, material folder, effect, sound).</summary>
    private static List<(int Variant, int Material, int Vfx, int Sound)> ImcRows(PenumbraModMeta meta)
        => meta.Manipulations(OptionRef.Default).Where(j => (string?)j["Type"] == "Imc").Select(j => j["Manipulation"]!)
            .Select(m => ((int)m["Variant"]!, (int)m["Entry"]!["MaterialId"]!, (int)m["Entry"]!["VfxId"]!, (int)m["Entry"]!["SoundId"]!))
            .OrderBy(row => row.Item1).ToList();

    private static FakeVanillaFiles EffectVanilla(bool agree = false) => Vanilla().Add(TopEffect.ImcPath, TopImc(agree)).Add(GameEffect, GameEffectBytes);

    /// <summary>An effect file of the user's own and the texture it needs, in a folder outside the mod.</summary>
    private static ItemEffectSetup LibraryEffect(string root, string name)
    {
        var folder = Path.Combine(root, name + " Effects");
        Directory.CreateDirectory(folder);
        var glow = Path.Combine(folder, "glow.avfx");
        var texture = Path.Combine(folder, "glow_t.atex");
        File.WriteAllBytes(glow, GlowBytes);
        File.WriteAllBytes(texture, GlowTextureBytes);
        var setup = new ItemEffectSetup { File = glow, Label = "Glow" };
        setup.Files[EffectTexture] = texture;
        return setup;
    }

    /// <summary>The rows the top's place gives it: the game's, in an open mod under the mod's own.</summary>
    private static Func<PortItem, ItemEffectTarget, ItemEffectRows?> PlaceRows(PenumbraModMeta? meta, bool agree = false)
        => (_, target) => ItemEffectRows.From(target, TopImc(agree), meta == null ? Array.Empty<JsonNode?>() : ItemEffectModWrite.Overrides(meta, OptionRef.Default));

    /// <summary>
    /// The top's request as <c>PortSession.ItemRequest</c> makes it, as far as its models (with their part tags),
    /// materials, effect and rows go. <paramref name="rows"/> are the rows its place gives it; a build also reads
    /// a game effect's bytes.
    /// </summary>
    private static ItemBuildRequest EffectRequest(PortItem item, Func<PortItem, ItemEffectTarget, ItemEffectRows?> rows, Func<string, byte[]?>? readGame = null,
        bool agree = false)
    {
        var models = item.Models.Select(m => m.Clone()).ToList();
        var materials = item.Materials.Select(m => m.Clone()).ToList();
        foreach (var model in models)
            model.Option ??= PackPlace.Default;
        foreach (var material in materials)
        {
            material.Option ??= PackPlace.Default;
            foreach (var texture in material.Textures)
                texture.Option ??= material.Option;
        }

        // The game's variants pointed at v0001, as GameDataService.GetImcOverridesForcingV1 reads them.
        List<ModImcOverride>? imc = ItemEffectRows.From(TopEffect, TopImc(agree), [])!.Rows.Where(row => row.Variant != 0).Select(row => new ModImcOverride
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = row.Variant, DecalId = row.Entry.DecalId, VfxId = row.Entry.VfxId,
            MaterialAnimationId = row.Entry.MaterialAnimationId, AttributeMask = row.Entry.AttributeMask, SoundId = row.Entry.SoundId,
        }).ToList();
        ItemEffectBuild? effect = null;
        if (item.Meta.Effect is { } setup && SetupEffectPlan.Numbers([item], rows).GetValueOrDefault(item.Key) is { } number)
            (effect, imc) = SetupEffectPlan.Build(setup, number, EquipSlot.Body, materials.Count > 0, imc, readGame);

        var files = new ModelFileCache();
        return new ItemBuildRequest
        {
            Subject             = item.Subject,
            Models              = models,
            Materials           = materials,
            ModelMaterialSlots  = Enumerable.Range(0, materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces         = new HashSet<RaceGender> { HyurM },
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = models.Select(m => m.RaceGender).Distinct().ToDictionary(r => r.RaceCode, _ => HyurM),
            VanillaEqdp         = new Dictionary<string, ushort> { [HyurM.RaceCode] = 0x3FF },
            ImcOverrides        = imc,
            Effect              = effect,
            PartAttributes      = models.Where(m => !m.UseDummy).SelectMany(m => files.Read(m.SourcePath).Attributes).ToHashSet(StringComparer.Ordinal),
        };
    }

    private static LiveCompile CompileEffect(PortItem item, ModItems read, PenumbraModMeta meta, bool agree = false)
        => LiveCompiler.Compile(EffectRequest(item, PlaceRows(meta, agree), agree: agree), new LiveCompileInputs
        {
            OptionOf       = read.Ids.OptionOf,
            PresetPath     = MaterialPresetLibrary.FindPresetPath,
            Groups         = read.Groups,
            VariantOptions = read.VariantOptions,
            PartToggles    = read.PartToggles,
        });

    /// <summary>
    /// The top for Hyur men from a model of one material, with or without that material set up (placeholders),
    /// and <paramref name="effect"/>, built as a mod. <paramref name="tagged"/>: the model's parts carry
    /// atr_tv_a and atr_tv_b; <paramref name="agree"/>: the game's variants read one folder and play one sound.
    /// </summary>
    private static async Task<string> BuildEffectMod(string root, string name, bool materials, ItemEffectSetup? effect, bool tagged = false, bool agree = false,
        bool withModel = true)
    {
        var sources = Path.Combine(root, name + " Sources");
        Directory.CreateDirectory(sources);
        var model = Path.Combine(sources, "top.mdl");
        File.WriteAllBytes(model, tagged
            ? ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"], [new ModCheckFixtures.Mesh(0, new ModCheckFixtures.Submesh("atr_tv_a"), new ModCheckFixtures.Submesh("atr_tv_b"))])
            : ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"]));

        var item = new PortItem(new GearSubject(TopItem));
        if (withModel)
            item.Models.Add(new RaceModelEntry { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model });
        if (materials)
        {
            var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a");
            foreach (var tex in material.Textures)
                tex.UseWhiteDummy = true;
            item.Materials.Add(material);
        }
        item.Meta.Effect = effect;

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest> { EffectRequest(item, PlaceRows(null, agree), EffectVanilla(agree).TryReadBytes, agree) },
        }).Task;
        Require(build.FatalError == null && build.Failed == 0,
            $"the mod {name} is built ({build.FatalError}{string.Join("; ", build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return Path.Combine(modRoot, name);
    }

    /// <summary>A write of the mod's set-ups and metadata edits, as <c>ModSession.CreateWriteRequest</c> takes it.</summary>
    private static WriteRequest SessionRequest(ModProject project, FakeVanillaFiles vanilla)
    {
        var request = new WriteRequest
        {
            ModPath         = project.FolderPath,
            ModFolderName   = project.FolderName,
            Meta            = PenumbraModMeta.Load(project.FolderPath),
            PreviousLedger  = project.Sidecar.Ledger.Clone(),
            Sidecar         = StudioProjectStore.DeepClone(project.Sidecar),
            CreatedHere     = true,
            Vanilla         = vanilla,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
        };
        request.Replacements.AddRange(project.Sidecar.Replacements.Select(r => r.Clone()));
        request.Manipulations.AddRange(project.Sidecar.Manipulations.Select(m => m.Clone()));
        request.OwnedGroups.AddRange(project.Sidecar.OwnedGroups.Select(g => g.Clone()));
        return request;
    }

    /// <summary>The keys of the mod's entries for an item, as read: the rows a save may take out.</summary>
    private static HashSet<string> HoldsOf(ModItems read, PortItem item)
        => (read.ManipulationsByItem.GetValueOrDefault(item.Key) ?? []).Select(h => ModMetaMerger.ManipulationKey(h.Option, h.Identity))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The keys at which a compile's metadata entries and the mod's differ.</summary>
    private static List<string> MetaDiffers(LiveCompile compile, PenumbraModMeta meta)
    {
        var written = Manipulations(meta);
        var made = compile.Manipulations.ToDictionary(m => ModMetaMerger.ManipulationKey(m.Option, m.Identity), m => m.Json);
        return written.Keys.Union(made.Keys)
            .Where(k => !made.TryGetValue(k, out var a) || !written.TryGetValue(k, out var b) || !Newtonsoft.Json.Linq.JToken.DeepEquals(a, b)).ToList();
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // ── The mod ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The top for Hyur and Elezen men from a two-mesh model, a dummy for Lalafell men, material a
    /// with a BC7 normal, a BC3 diffuse and placeholders, and material b with a diffuse of two variants.
    /// </summary>
    private static async Task<string> Build(string root, string name)
    {
        var sources = Path.Combine(root, name + " Sources");
        Directory.CreateDirectory(Path.Combine(sources, "colours"));
        string Source(string file, byte[] bytes)
        {
            var path = Path.Combine(sources, file);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var model = Source("top.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var normal = Source("normal.tex", TextureEditScenarios.Tex(Bc7, 64, 64, 1, 100));
        var diffuse = Source("diffuse.tex", TextureEditScenarios.Tex(Bc3, 64, 64, 1, 110));
        var red = Source(Path.Combine("colours", "red.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 120));
        var blue = Source(Path.Combine("colours", "blue.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 130));

        var preset = MaterialPresets.All.First(p => p.Name == "Gear with Diffuse");
        var a = MaterialSetup.FromPreset(preset, "mt_c0101e6000_top_a");
        var b = MaterialSetup.FromPreset(preset, "mt_c0101e6000_top_b");
        foreach (var tex in a.Textures.Concat(b.Textures))
            tex.UseWhiteDummy = true;
        Set(a, TextureType.Normal, normal);
        Set(a, TextureType.Diffuse, diffuse);
        var variants = Slot(b, TextureType.Diffuse)!;
        variants.UseWhiteDummy = false;
        variants.UseVariants   = true;
        variants.VariantGroup  = ColourGroup;
        variants.VariantPaths  = [red, blue];

        var baseModel = VanillaModelReader.Read(InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject             = new GearSubject(TopItem),
                    Models              = new List<RaceModelEntry>
                    {
                        new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default },
                        new() { Race = ElezenM.Race, Gender = ElezenM.Gender, SourcePath = model, Option = PackPlace.Default },
                        new() { Race = LalaM.Race, Gender = LalaM.Gender, UseDummy = true, Option = PackPlace.Default },
                    },
                    Materials           = new List<MaterialSetup> { a, b },
                    ModelMaterialSlots  = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 } },
                    NativeRaces         = new HashSet<RaceGender> { HyurM, ElezenM, LalaM },
                    MaterialRaces       = [HyurM],
                    MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM, [ElezenM.RaceCode] = HyurM, [LalaM.RaceCode] = HyurM },
                    DummyBases          = new Dictionary<string, VanillaModelInfo> { [LalaM.RaceCode] = baseModel },
                    DummyBasePaths      = new Dictionary<string, string> { [LalaM.RaceCode] = TopModel },
                },
            },
            Groups = new List<PackGroup>
            {
                new()
                {
                    Id = ColourGroup, Name = "Colour",
                    Options = [new() { Id = ColourRed, Name = "Red", Key = "red" }, new() { Id = ColourBlue, Name = "Blue", Key = "blue" }],
                },
            },
        }).Task;
        Require(build.FatalError == null, $"the mod is built ({build.FatalError})");
        return Path.Combine(modRoot, name);

        static void Set(MaterialSetup material, TextureType type, string source)
        {
            var slot = Slot(material, type)!;
            slot.UseWhiteDummy = false;
            slot.SourcePath    = source;
            slot.Compression   = TextureCompression.Auto;
        }
    }

    // ── Reading and compiling ────────────────────────────────────────────────

    private static ModItems Read(string mod, IReadOnlyList<AddedItem>? added = null, FakeVanillaFiles? vanilla = null)
    {
        var meta = PenumbraModMeta.Load(mod);
        added ??= [];
        var graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, meta, added, [], null, 1), new ModFileFactsCache(), vanilla ?? Vanilla(), CancellationToken.None);
        return ModItemReader.Read(graph, meta, added, new Catalog());
    }

    private static LiveCompile Compile(PortItem item, ModItems read, IReadOnlyDictionary<Target, string>? held = null)
        => LiveCompiler.Compile(RequestFor(item), new LiveCompileInputs
        {
            OptionOf       = read.Ids.OptionOf,
            PresetPath     = MaterialPresetLibrary.FindPresetPath,
            Groups         = read.Groups,
            VariantOptions = read.VariantOptions,
            Held           = held ?? new Dictionary<Target, string>(),
        });

    /// <summary>The item's request as <c>PortSession.ItemRequest</c> makes it, with the game data a test has.</summary>
    private static ItemBuildRequest RequestFor(PortItem item)
    {
        var models = item.Models.Select(m => m.Clone()).ToList();
        var materials = item.Materials.Select(m => m.Clone()).ToList();
        string Place(string? own, string? parent = null) => own ?? parent ?? item.Meta.Option ?? PackPlace.Default;
        for (int i = 0; i < models.Count; i++)
            models[i].Option = Place(item.Models[i].Option);
        for (int m = 0; m < materials.Count; m++)
        {
            materials[m].Option = Place(item.Materials[m].Option);
            for (int t = 0; t < materials[m].Textures.Count; t++)
                materials[m].Textures[t].Option = Place(item.Materials[m].Textures[t].Option, item.Materials[m].Option);
        }
        return new ItemBuildRequest
        {
            Option              = Place(null),
            Subject             = item.Subject,
            Models              = models,
            Materials           = materials,
            ModelMaterialSlots  = Enumerable.Range(0, materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
            NativeRaces         = new HashSet<RaceGender> { HyurM, ElezenM, LalaM },
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = models.Select(m => m.RaceGender).Distinct().ToDictionary(r => r.RaceCode, _ => HyurM),
            DummyBasePaths      = models.Where(m => m.UseDummy).ToDictionary(m => m.RaceGender.RaceCode, _ => TopModel),
        };
    }

    private sealed class Catalog : IItemCatalog
    {
        public bool Ready => true;

        public GameDataService.GameItem? Gear(EquipSlot slot, ushort setId)
            => slot != EquipSlot.Body ? null : setId == TopItem.ModelId ? TopItem : setId == CoatItem.ModelId ? CoatItem : null;

        public WeaponModel? Weapon(ushort id, ushort body) => null;

        public CreatureModel? Creature(GameModelKind kind, ushort id, ushort body, EquipSlot? part) => null;

        public AnimationTarget? AnimationFor(string timelineKey) => DanceTarget.Timelines.Any(t => t.Key == timelineKey) ? DanceTarget : null;

        public PortSubject? Subject(uint key) => key == TopItem.RowId ? new GearSubject(TopItem) : key == CoatItem.RowId ? new GearSubject(CoatItem)
            : key == DanceTarget.Key ? new AnimationSubject(DanceTarget) : null;
    }
}
