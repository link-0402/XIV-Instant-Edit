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
            await UpdatesWaitForFilesOnTheirWayIn(root);
            await LiveEditWrites(root);
            await CustomTableKept(root);
            await MaterialReplacedByAFile(root);
            await MaterialFileInABuild(root);
            await RoundTripMeta(root);
            await LiveEqpEdit(root);
            await FixedPartWrites(root);
            await HeldItemSavedOnceFixed(root);
            await EmptyMaterialStays(root);
            await KeptEditFollowsItsOption(root);
            await EditModeVariants(root, oneFirst: false);
            await EditModeVariants(root, oneFirst: true);
            await RemoveKeepsSharedFiles(root);
            await LiveAddEmote(root);
            await EmoteFilesPerOption(root);
            await SetUpStepsUndoAndRedo(root);
            await DyeableBuildAndSave(root);
            await OptionMaterialSurvivesEdits(root);
            await GroupTypeSurvivesSaves(root);
            await OptionChangesRoundTrip(root);
            await MetaChangeRoundTrip(root);
            await ChangesFollowTheModsOptions(root);
            await OptionMaterialsReadAndFollow(root);
            await OptionMaterialSwapSavesNothing(root);
            await CopyMovedToAnotherOptionSaves(root);
            await MovedCopyKeepsItsOwnFile(root);
            await WaitingItemFollowsTheOptions(root);
            await PickedPlacesFollowTheOptions(root);
            await OptionWithoutEqpKeepsNone(root);
            await NewOptionTakesItsChange(root);
            await WindowKeepsThePresetsReading(root);
            await FilesViewCopyStaysACopy(root);
            await RenamedMaterialKeepsSaving(root);
            await RenamedCopyKeepsItsOptionsFile(root);
            await FilesMarksAnItemsFiles(root);
            await EffectBuilt(root);
            await EffectSavedLive(root);
            await EffectWithPartToggles(root);
            await EffectWithoutModel(root);
            await PartsLeftOutAndAdded(root);
            await PartsRenamed(root);
            await PartsDefaults(root);
            await PartsOwnGroupUntouched(root);
            await PartsRefusedTickKept(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A file, a paste or a move on its way into the mod says why its entries can't change, and no update of the mod starts until it is in.</summary>
    private static async Task UpdatesWaitForFilesOnTheirWayIn(string root)
    {
        var mod = await Build(root, "Waiting Updates");
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var session = new ModSession(editor);
        var sync = new ModSync(editor, session);
        var queued = (Queue<WriteRequest>)typeof(ModSync).GetField("_queued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sync)!;
        queued.Enqueue(Request(mod, []));
        foreach (var (name, reason) in new[] { ("_replacing", ModEditor.ReplacingReason), ("_pasting", ModEditor.PastingReason), ("_moving", ModEditor.MovingReason) })
        {
            var field = typeof(ModEditor).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            var type = field.FieldType.GetGenericArguments()[0];
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(type))!;
            field.SetValue(editor, source.GetType().GetProperty("Task")!.GetValue(source));
            sync.Update();
            Require(session.EntriesBlock == reason && sync.Running == null && queued.Count == 1, $"no update starts during {name}, and Remove says why ({session.EntriesBlock})");
            field.SetValue(editor, null);
        }
        sync.Update();
        Require(session.EntriesBlock == null && sync.Running is not null && queued.Count == 0, "once nothing is on its way in, the update starts");
        await sync.Running!.Task;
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

    /// <summary>
    /// A material of the mod replaced by a .mtrl file in the mod window: the save writes the file as it is at the material's path,
    /// the mod keeps its textures, and the item then reads the new material as the mod's own. A file that is no material changes nothing.
    /// </summary>
    private static async Task MaterialReplacedByAFile(string root)
    {
        const string name = "Replaced Material";
        var mod = await Build(root, name);
        var (project, _, pack, Save) = SavingWindow(mod, name);
        MaterialSetup A() => MaterialNamed(pack.Items.Single(i => i.Subject is GearSubject), "_a")!;
        var path = A().FromMod;
        byte[] Written()
        {
            Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, path, out var rel), $"{name}: the material is in the mod");
            return File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel));
        }
        var before = PenumbraModMeta.Load(mod).AllFiles().Select(f => WriteConflict.KeyFor(f.Option, f.GamePath)).ToHashSet(StringComparer.Ordinal);
        var original = Written();

        var junk = Path.Combine(root, name + " junk.mtrl");
        File.WriteAllBytes(junk, new byte[40]);
        Require(!pack.SetMaterialFile(A(), junk) && !pack.SetMaterialFile(A(), junk + ".gone.mtrl") && A().SourcePath.Length == 0,
            $"{name}: a file that is no material, or is not there, is refused");

        var file = Path.Combine(root, name + " new.mtrl");
        var bytes = WithTable(original, 9).Bytes;
        File.WriteAllBytes(file, bytes);
        int slots = A().Textures.Count;
        Require(pack.SetMaterialFile(A(), file) && A().SourcePath == file && A().Textures.Count == slots, $"{name}: the material takes the file and keeps its slots");
        await Save("the material replaced");
        Require(Written().AsSpan().SequenceEqual(bytes) && !bytes.AsSpan().SequenceEqual(original), $"{name}: the mod has the file as it is");
        Require(PenumbraModMeta.Load(mod).AllFiles().Select(f => WriteConflict.KeyFor(f.Option, f.GamePath)).ToHashSet(StringComparer.Ordinal).SetEquals(before),
            $"{name}: the mod's other files stay");
        Require(A().SourcePath.Length == 0 && A().FromMod == path && project.Sidecar.Replacements.Count == 0, $"{name}: the material is the mod's own then");

        File.Delete(file);
        A().Translucent = true;
        await Save("the new material edited");
        Require(MtrlReader.Read(Written()).DataSet.AsSpan().SequenceEqual(MtrlReader.Read(bytes).DataSet), $"{name}: a later edit starts from it, without the file");

        // Files dropped on "Material" or beside the nodes: each becomes a material of its own, and the save writes it as it is.
        var item = pack.Items.Single(i => i.Subject is GearSubject);
        var names = item.Materials.Select(m => m.Name).ToList();
        Require(pack.AddMaterialFiles(item, [junk], HyurM) == 0 && item.Materials.Count == names.Count, $"{name}: a file that is no material adds none");
        File.WriteAllBytes(file, bytes);
        Require(pack.AddMaterialFiles(item, [junk, file], HyurM) == 1 && item.Materials.Count == names.Count + 1 && item.Materials[^1].SourcePath == file
                && !names.Contains(item.Materials[^1].Name, StringComparer.OrdinalIgnoreCase) && pack.Selection == new Target(TargetKind.Material, item.Key, names.Count),
            $"{name}: a material file becomes a new material, under a free name, and is picked");
        await Save("a material added");
        Require(PenumbraModMeta.Load(mod).AllFiles().Any(f => f.GamePath.EndsWith(".mtrl", StringComparison.Ordinal) && !before.Contains(WriteConflict.KeyFor(f.Option, f.GamePath))
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, f.RelPath)).AsSpan().SequenceEqual(bytes)),
            $"{name}: the added material is written as the file is");
    }

    /// <summary>
    /// Materials made in the build window from a .mtrl file: one with a texture of its own keeps the file's settings and other
    /// textures and points at its own; one without any is the file as it is; one whose file is gone fails. The file plan says the same.
    /// </summary>
    private static async Task MaterialFileInABuild(string root)
    {
        const string name = "Material File";
        var source = await Build(root, name + " Source");
        var from = MaterialNamed(Read(source).Items.Single(i => i.Subject is GearSubject), "_a")!.FromMod;
        Require(PenumbraModMeta.Load(source).TryGetFile(OptionRef.Default, from, out var rel), $"{name}: the source has a material");
        var (bytes, table) = WithTable(File.ReadAllBytes(PathNormalizer.ToDiskPath(source, rel)), 5);
        var file = Path.Combine(root, name + ".mtrl");
        File.WriteAllBytes(file, bytes);
        var info = MaterialFile.Read(file, out _)!;
        string PathOf(MtrlInfo material, TextureType type)
            => material.TextureOffsets[Enumerable.Range(0, material.TextureOffsets.Length).Single(i => MaterialPatcher.TypeOf(material, i) == type)].Path;

        var normal = Path.Combine(root, name + " normal.tex");
        File.WriteAllBytes(normal, TextureEditScenarios.Tex(Bc7, 64, 64, 1, 100));
        MaterialSetup Made(string suffix)
        {
            var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear"), $"mt_c0101e6000_top_{suffix}");
            MaterialSetup.NewGearDefaults(material);
            return material;
        }
        var wired = Made("a");
        Slot(wired, TextureType.Normal)!.SourcePath = normal;
        MaterialFile.Take(wired, file, info);
        var plain = Made("b");
        MaterialFile.Take(plain, file, info);
        plain.Textures.RemoveAll(t => t.Type == TextureType.Diffuse);   // a slot taken out leaves the file's texture and its mode
        var gone = Made("c");
        MaterialFile.Take(gone, file, info);
        gone.SourcePath = file + ".gone.mtrl";
        Require(Slot(wired, TextureType.Normal) is { IsShared: false } && Slot(wired, TextureType.Diffuse)?.SharedGamePath == PathOf(info, TextureType.Diffuse) && !wired.Translucent,
            $"{name}: the material keeps its own normal and takes the file's diffuse and flags");

        var modRoot = Path.Combine(root, "Mods");
        var item = new ItemBuildRequest
        {
            Subject             = new GearSubject(TopItem),
            Models              = [],
            Materials           = [wired, plain, gone],
            ModelMaterialSlots  = [new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 }, new() { MaterialIndex = 2 }],
            NativeRaces         = new HashSet<RaceGender> { HyurM },
            MaterialRaces       = [HyurM],
            MaterialRaceByModel = new Dictionary<string, RaceGender>(),
        };
        var plan = BuildFilePlan.Plan([item], [], MaterialPresetLibrary.FindPresetPath).Where(f => f.Part.Kind == TargetKind.Material).ToList();
        Require(plan.Count == 3 && plan[0] is { Skip: null } planned && planned.Source == Path.GetFileName(file) && plan[1].Skip == null && plan[2].Skip != null,
            $"{name}: the file plan names the file and skips the one that is gone ({string.Join(", ", plan.Select(f => $"{f.Source}: {f.Skip}"))})");

        var report = await new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = name, DisplayName = name, PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta = new ModMetaInfo(), Items = [item], Groups = [],
        }).Task;
        Require(report.FatalError == null && report.Failed == 1, $"{name}: only the material whose file is gone fails ({report.FatalError}, {report.Failed})");
        var meta = PenumbraModMeta.Load(Path.Combine(modRoot, name));
        byte[]? Built(string suffix)
            => meta.AllFiles().Where(f => f.GamePath.EndsWith($"_top_{suffix}.mtrl", StringComparison.Ordinal))
                .Select(f => File.ReadAllBytes(PathNormalizer.ToDiskPath(Path.Combine(modRoot, name), f.RelPath))).SingleOrDefault();
        var made = MtrlReader.Read(Built("a")!);
        Require(made.DataSet.AsSpan().SequenceEqual(table) && made.MaterialFlags1 == info.MaterialFlags1, $"{name}: the built material has the file's colour table and flags");
        Require(PathOf(made, TextureType.Diffuse) == PathOf(info, TextureType.Diffuse) && meta.AllFiles().Any(f => PathNormalizer.SameGamePath(f.GamePath, PathOf(made, TextureType.Normal))),
            $"{name}: it points at the file's diffuse and at the normal the build wrote");
        Require(Built("b")!.AsSpan().SequenceEqual(bytes) && Built("c") == null, $"{name}: one without textures of its own is the file as it is");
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

        var (built, _) = await BuildMod("Dyeable", dyeable: true);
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
        Require(top.Meta.CoveredEqp.Count == 2 && top.Meta.CoveredEqp.GetValueOrDefault(EquipSlot.Legs) == 0x30000 && top.Meta.CoveredEqp.GetValueOrDefault(EquipSlot.Feet) == 5,
            $"and those of the legs and feet it covers ({string.Join(", ", top.Meta.CoveredEqp)})");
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
                    CoveredEqp          = [new() { Slot = EquipSlot.Legs, SetId = 6000, Entry = 0x30000 }, new() { Slot = EquipSlot.Feet, SetId = 6000, Entry = 5 }],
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
            CoveredEqp          = item.Meta.CoveredEqp.Select(c => new ModEqpOverride { Slot = c.Key, SetId = 6000, Entry = c.Value }).ToList(),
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
    /// Through the mod window's store: a material without a texture is written nowhere, yet stays on its item over later reads,
    /// until it has a texture and is saved, or is removed.
    /// </summary>
    private static async Task EmptyMaterialStays(string root)
    {
        const string name = "mt_c0101e6000_top_z";
        var mod = await Build(root, "Empty Material");
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), new ModSync(editor, session));
        session.Attach(project);
        int revision = 0;
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [] };
        List<PortItem> ReadAgain(IReadOnlyList<PortItem> shown)
        {
            session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, ++revision), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
            Require(store.Refresh(), "empty material: the store reads the mod");
            return store.Merge(shown);
        }
        static PortItem Top(List<PortItem> items) => items.Single(i => i.Subject is GearSubject);

        var items = ReadAgain([]);
        int read = Top(items).Materials.Count;
        Top(items).Materials.Add(new MaterialSetup { Name = name, Textures = [new TextureSlot { Type = TextureType.Normal, Postfix = "n" }] });
        store.Save(items, store.ModName, store.ModDescription);
        Require(!project.Sidecar.Replacements.Any(r => r.GamePath.Contains(name)), $"empty material: nothing is written for it ({string.Join(", ", project.Sidecar.Replacements.Select(r => $"{r.GamePath} [{r.Option}] src={r.SourcePath} authored={r.Authored?.Name}"))})");
        items = ReadAgain(ReadAgain(items));
        Require(Top(items).Materials.Count == read + 1 && Top(items).Materials[^1].Name == name, "empty material: it stays on the item over later reads");

        Top(items).Materials.RemoveAt(read);
        store.Save(items, store.ModName, store.ModDescription);
        items = ReadAgain(items);
        Require(Top(items).Materials.Count == read, "empty material: removed, it doesn't come back");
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
        SetBacking(editor, nameof(ModEditor.Host), ModWindowRemovalScenarios.HostWithBackups(root).Host);
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), new ModSync(editor, session));
        session.Attach(project);
        int generation = 0;
        var store = new ModStore(editor, new Catalog()) { Requests = RequestFor, Issues = () => [], ModelAttributes = _ => [] };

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
        var images = new[] { "01 Gold", "02 Rose", "03 Pearl", "04 Jade", "05 Onyx" }.Select((folder, i) =>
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

        // One image replaced by another file: its option stays, and has the new file.
        var names = groups[0].Options.Select(o => o.Name).ToList();
        byte[] Written(int option) => PenumbraModMeta.Load(mod) is var now && now.TryGetFile(now.FindGroupView(groups[0].Id)!.Options[option].Ref, normalPath, out var rel)
            ? File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)) : [];
        var before = Enumerable.Range(0, count).Select(Written).ToList();
        var replaced = read.VariantPaths[1];
        var at = packGroups[0].Options.IndexOf(PortSession.OptionFor(packGroups[0], pack.VariantKeysOf(read)[replaced])!);
        Require(pack.ReplaceVariant(read, replaced, images[4]), $"{name}: an image of the written group is replaced");
        await Settle();
        groups = PenumbraModMeta.Load(mod).Groups.Where(g => g.Name.EndsWith("Normal", StringComparison.Ordinal)).ToList();
        Require(groups.Count == 1 && groups[0].Options.Select(o => o.Name).SequenceEqual(names),
            $"{name}: the group keeps its options ({string.Join("; ", groups.Select(g => string.Join(", ", g.Options.Select(o => o.Name))))})");
        Require(Enumerable.Range(0, count).All(i => Written(i).Length > 0 && Written(i).SequenceEqual(before[i]) == (i != at)),
            $"{name}: only the replaced image's option has another file");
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
        string Materials() => string.Join(", ", Top().Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}"));
        var redPlace = store.Read.Ids.Place(red);
        var setUp = MaterialNamed(Top(), "_a");
        Require(setUp is { Option: null } && Top().Materials.Count(m => m.Name == setUp.Name) == 2
                && Top().Materials.Count(m => m.Name == setUp.Name && m.Option == redPlace) == 1,
            $"{name}: material a reads back as the default files' set-up and Red's own copy ({Materials()})");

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
        Require(MaterialNamed(Top(), "_a") is { Option: null } && Top().Materials.Count(m => m.Name == setUp.Name && m.Option == redPlace) == 1,
            $"{name}: material a stays the default files' own, and Red keeps its copy ({Materials()})");
    }

    /// <summary>
    /// A read top's material a copied into Red ("Change in this option") and saved, then that copy moved to Blue and saved:
    /// each save is written, and Blue ends up with material a, Red without it.
    /// </summary>
    private static async Task CopyMovedToAnotherOptionSaves(string root)
    {
        const string name = "Copy Moved";
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var materialPath = meta.AllFiles().First(f => f.Option.IsDefault && f.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal)).GamePath;
        OptionRef Colour(string option) => meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == option).Ref;

        var (project, store, pack, Save) = SavingWindow(mod, name);
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        string Materials() => string.Join(", ", Top().Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));

        var a = Top().Materials.FindIndex(m => m.Name.EndsWith("_a", StringComparison.Ordinal) && m.Option == null);
        Require(pack.ChangeIn(new Target(TargetKind.Material, Top().Key, a), store.Read.Ids.Place(Colour("Red"))), $"{name}: Red gets its own copy of material a ({Materials()})");
        await Save("the copy made in Red");
        string Entries() => string.Join("; ", project.Sidecar.Replacements.Where(r => r.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal))
            .Select(r => $"{r.Option}|{r.Removes}|{r.CloneModMaterial}"));
        Require(PenumbraModMeta.Load(mod).TryGetFile(Colour("Red"), materialPath, out _), $"{name}: Red has material a ({Materials()}; written: {Entries()})");

        var copy = Top().Materials.Single(m => m.IsOptionCopy);
        pack.SetPlace(copy, store.Read.Ids.Place(Colour("Blue")));
        Require(copy.Option == store.Read.Ids.Place(Colour("Blue")), $"{name}: the copy moves to Blue ({Materials()})");
        await Save("the copy moved to Blue");
        var after = PenumbraModMeta.Load(mod);
        Require(after.TryGetFile(Colour("Blue"), materialPath, out _) && !after.TryGetFile(Colour("Red"), materialPath, out _),
            $"{name}: Blue has material a and Red no longer ({Materials()})");
    }

    /// <summary>
    /// Material a in the default files and a recolour of its own in Red, read back as Red's copy. Moved to Blue and saved,
    /// Blue's material a is Red's recolour, not the default files' material.
    /// </summary>
    private static async Task MovedCopyKeepsItsOwnFile(string root)
    {
        const string name = "Moved Copy File";
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var (materialPath, defaultRel) = meta.AllFiles().Where(f => f.Option.IsDefault && f.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal))
            .Select(f => (f.GamePath, meta.TryGetFile(OptionRef.Default, f.GamePath, out var rel) ? rel : string.Empty)).First();
        OptionRef Colour(string option) => meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == option).Ref;
        var recolour = MtrlReader.Read(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, defaultRel)));
        Require(recolour.ShaderDataParsed && recolour.DataSet.Length > 0, $"{name}: the built material a has a colour table ({recolour.DataSet.Length} bytes)");
        recolour.DataSet[0] ^= 0x5A;
        var redRel = Path.Combine("red", Path.GetFileName(materialPath));
        Directory.CreateDirectory(Path.Combine(mod, "red"));
        File.WriteAllBytes(Path.Combine(mod, redRel), MaterialPatcher.Write(recolour));
        meta.SetFile(Colour("Red"), materialPath, redRel);
        meta.Save(mod, backupFirst: false);

        var (_, store, pack, Save) = SavingWindow(mod, name);
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        string Materials() => string.Join(", ", Top().Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}<{m.CopiedFrom}"));
        var copy = Top().Materials.SingleOrDefault(m => m.IsOptionCopy);
        Require(copy != null && copy.CopiedFrom == store.Read.Ids.Place(Colour("Red")), $"{name}: Red's material a reads back as its copy, read from Red ({Materials()})");
        if (copy == null)
            return;
        pack.SetPlace(copy, store.Read.Ids.Place(Colour("Blue")));
        await Save("the copy moved to Blue");
        var after = PenumbraModMeta.Load(mod);
        Require(after.TryGetFile(Colour("Blue"), materialPath, out var blueRel)
                && MtrlReader.Read(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, blueRel))).DataSet.SequenceEqual(recolour.DataSet),
            $"{name}: Blue's material a is Red's recolour, not the default files' material ({Materials()})");
    }

    /// <summary>
    /// The top with an EQP row in the default files, and a skeleton row of its own in Red with no EQP row there: Red reads with
    /// no EQP of its own. The top's EQP edited and saved, read back while the save is still waited on (the window keeps its
    /// top), and edited and saved again: Red never gets an EQP row (a copy of the top's taken at the first read would be
    /// written there, the read back being different), and an unedited read writes nothing.
    /// </summary>
    private static async Task OptionWithoutEqpKeepsNone(string root)
    {
        const string name = "Option Without EQP";
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var red = meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == "Red").Ref;
        meta.UpsertManipulation(OptionRef.Default, Newtonsoft.Json.Linq.JObject.Parse(
            """{"Type":"Eqp","Manipulation":{"Entry":4369,"SetId":6000,"Slot":"Body"}}"""));
        meta.UpsertManipulation(red, Newtonsoft.Json.Linq.JObject.Parse(
            """{"Type":"Est","Manipulation":{"Entry":7,"Gender":"Male","Race":"Midlander","SetId":6000,"Slot":"Body"}}"""));
        meta.Save(mod, backupFirst: false);

        Action? beforeMerge = null;
        var (project, store, pack, Save) = SavingWindow(mod, name, EqpRequestFor, () => beforeMerge?.Invoke());
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        string RedEqp() => string.Join(", ", PenumbraModMeta.Load(mod).Manipulations(red).Where(m => (string?)m["Type"] == "Eqp").Select(m => m.ToString(Newtonsoft.Json.Formatting.None)));
        var place = store.Read.Ids.Place(red);
        Require(Top().Meta.EqpEntry == 4369 && Top().Meta.In(place) is { OwnEqp: false, EqpEntry: null },
            $"{name}: the top reads its EQP, Red's rows none of their own ({Top().Meta.EqpEntry}; {Top().Meta.In(place)?.EqpEntry})");

        pack.MarkDirty();
        pack.Flush();
        Require(project.Sidecar.Manipulations.Count == 0, $"{name}: saved as read, nothing is written ({project.Sidecar.Manipulations.Count})");

        Top().Meta.SetEqp(0x0123_4567_89AB_CDEFUL);
        var top = Top();
        beforeMerge = () => store.Hold.Saved(top.Key, "a save not read back yet");
        await Save("the top's EQP edited");
        beforeMerge = null;
        Top().Meta.SetEqp(0x0FED_CBA9_8765_4321UL);
        await Save("the top's EQP edited again");
        Require(RedEqp().Length == 0, $"{name}: Red gets no EQP row from the top's edits ({RedEqp()})");
    }

    /// <summary>
    /// <see cref="RequestFor"/> with the gear's EQP entry and what each place with metadata of its own writes, as
    /// <c>PortSession.ItemRequest</c> adds them (over a game entry of 0).
    /// </summary>
    private static ItemBuildRequest EqpRequestFor(PortItem item)
    {
        const ulong Vanilla = 0;
        var basic = RequestFor(item);
        return new ItemBuildRequest
        {
            Option              = basic.Option,
            Subject             = basic.Subject,
            Models              = basic.Models,
            Materials           = basic.Materials,
            ModelMaterialSlots  = basic.ModelMaterialSlots,
            NativeRaces         = basic.NativeRaces,
            MaterialRaces       = basic.MaterialRaces,
            MaterialRaceByModel = basic.MaterialRaceByModel,
            DummyBasePaths      = basic.DummyBasePaths,
            EqpOverride         = item.Subject is GearSubject && item.Meta.EqpToBuild(Vanilla, item.ReplacesFiles) is { } eqp
                ? new ModEqpOverride { Slot = EquipSlot.Body, SetId = 6000, Entry = eqp } : null,
            MetaInPlaces        = PortSession.MetaInPlaces(item, item.Meta.InPlaces, [], (_, _) => null, item.Subject is GearSubject ? Vanilla : null),
        };
    }

    /// <summary>
    /// An open mod's window that saves as the plugin does: each save is written, read back and merged. The window shows the
    /// mod as read to start with. <paramref name="beforeMerge"/> runs between the read and the merge (to hold an item there).
    /// </summary>
    private static (ModProject Project, ModStore Store, PortSession Pack, Func<string, Task> Save) SavingWindow(string mod, string name,
        Func<PortItem, ItemBuildRequest>? requests = null, Action? beforeMerge = null, FakeVanillaFiles? vanilla = null, bool withEdits = false)
    {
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
        var store = new ModStore(editor, new Catalog()) { Requests = requests ?? RequestFor, Issues = () => [] };
        var pack = new PortSession(null!, store);
        Require(store.Refresh(), $"{name}: the store reads the mod");
        pack.Items.AddRange(store.Merge([]));
        store.Items = () => pack.Items;
        List<ResourceReplacement> Edits() => withEdits ? project.Sidecar.Replacements : [];

        async Task Save(string step)
        {
            pack.MarkDirty();
            pack.Flush();
            session.Flush();
            var request = Request(mod, project.Sidecar.Replacements.Select(r => r.Clone()).ToList(), vanilla);
            // Requests with metadata write its entries too, as the plugin's saves do.
            if (requests != null)
                request.Manipulations.AddRange(project.Sidecar.Manipulations.Select(m => m.Clone()));
            var report = await new WriteJob(request).Task;
            Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"{name}: {step}, the save is written ({Describe(report)})");
            project.AdoptLedger(report.NewLedger!);
            session.AdoptWritten(request.Replacements);
            typeof(ModSync).GetField("_writtenRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sync, session.SetUpRevision);
            project.RefreshFromDisk(force: true);
            session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], Edits(), null, ++generation), new ModFileFactsCache(), vanilla ?? Vanilla(), CancellationToken.None);
            store.Refresh();
            beforeMerge?.Invoke();
            var merged = store.Merge(pack.Items);
            pack.Items.Clear();
            pack.Items.AddRange(merged);
        }

        return (project, store, pack, Save);
    }

    // ── Options changing parts ───────────────────────────────────────────────

    private static readonly Guid ModelGroup = Guid.Parse("d4a91c37-5e2b-4f80-b6c3-29e7f1a05b11");
    private static readonly Guid ModelOne   = Guid.Parse("d4a91c37-5e2b-4f80-b6c3-29e7f1a05b12");
    private static readonly Guid ModelTwo   = Guid.Parse("d4a91c37-5e2b-4f80-b6c3-29e7f1a05b13");

    /// <summary>
    /// Two edits of an item in an open mod's window: undone newest first, each write puts the mod back, and redone they are written again.
    /// An edit after an undo leaves nothing to redo, and a step the item is already back from is dropped.
    /// </summary>
    private static async Task SetUpStepsUndoAndRedo(string root)
    {
        const string name = "Set-up Steps";
        var mod = await Build(root, name);
        var (_, store, pack, Save) = SavingWindow(mod, name, EqpRequestFor, withEdits: true);
        MaterialSetup A() => MaterialNamed(pack.Items.Single(i => i.Subject is GearSubject), "_a")!;
        TextureSlot Normal() => Slot(A(), TextureType.Normal)!;
        string Files()
        {
            var meta = PenumbraModMeta.Load(mod);
            return string.Join("\n", meta.AllFiles().Select(f => $"{f.Option.Serialize()}|{f.GamePath}={(meta.TryGetFile(f.Option, f.GamePath, out var rel) ? rel : "")}").Order(StringComparer.Ordinal));
        }
        var built = Files();
        var compression = Normal().Compression;
        Require(store.Steps.Newest is null, $"{name}: a mod just opened has no step to undo");

        Normal().Compression = TextureCompression.Bc5;
        await Save("a compression");
        var first = Files();
        A().Translucent = true;
        await Save("a material setting");
        Require(first != built && store.Steps.Newest is SetUpStep { Changes.Count: 1 } && store.Steps.Next is null, $"{name}: each save is a step");

        Require(pack.StepSetUps((SetUpStep)store.Steps.Newest!, undo: true) == StepOutcome.Done && !A().Translucent && Normal().Compression == TextureCompression.Bc5, $"{name}: the newest edit goes first");
        await Save("undone once");
        Require(Files() == first && store.Steps.Next is SetUpStep, $"{name}: the mod is as the first edit left it");
        Require(pack.StepSetUps((SetUpStep)store.Steps.Newest!, undo: true) == StepOutcome.Done && Normal().Compression == compression, $"{name}: then the one before it");
        await Save("undone twice");
        Require(Files() == built && store.Steps.Newest is null, $"{name}: undone, the mod points at the files it was built with, and undoing made no step");

        pack.StepSetUps((SetUpStep)store.Steps.Next!, undo: false);
        await Save("redone once");
        pack.StepSetUps((SetUpStep)store.Steps.Next!, undo: false);
        await Save("redone twice");
        Require(A().Translucent && Normal().Compression == TextureCompression.Bc5 && store.Steps.Next is null && Files() != built, $"{name}: both are redone in order");

        pack.StepSetUps((SetUpStep)store.Steps.Newest!, undo: true);
        await Save("undone again");
        A().ShowBackfaces = !A().ShowBackfaces;
        await Save("another edit");
        Require(store.Steps.Next is null, $"{name}: a new edit leaves nothing to redo");

        A().ShowBackfaces = !A().ShowBackfaces;   // as a history row undone since would leave it
        var stale = (SetUpStep)store.Steps.Newest!;
        Require(pack.StepSetUps(stale, undo: true) == StepOutcome.Nothing && store.Steps.Newest != stale && store.Steps.Next is null, $"{name}: a step already taken back is dropped");

        A().ShowBackfaces = !A().ShowBackfaces;   // as another tool would leave it, read in since
        Require(store.Steps.Newest is SetUpStep since && pack.StepSetUps(since, undo: true) == StepOutcome.Changed && Normal().Compression == TextureCompression.Bc5
                && store.Steps.Newest is null, $"{name}: an item changed since is left alone, and its steps go");
        await Save("changed elsewhere");

        // Every kind of edit reads back as it was saved, or its undo would be refused.
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        foreach (var (what, edit) in new (string, Action)[]
                 {
                     ("a material name", () => A().Name = A().Name[..^1] + "z"),
                     ("a texture ending", () => Top().Materials[0].Textures[0].Postfix += "x"),
                     ("a model left out", () => Top().Models[0].UseDummy = !Top().Models[0].UseDummy),
                     ("an EQP entry", () => (Top().Meta.EqpEntry, Top().Meta.EqpIsDefault) = (3, false)),
                 })
        {
            var before = Files();
            edit();
            await Save(what);
            Require(store.Steps.Newest is SetUpStep made && pack.StepSetUps(made, undo: true) == StepOutcome.Done, $"{name}: {what} can be undone");
            await Save($"{what} undone");
            Require(Files() == before, $"{name}: {what} undone, the mod points at the files it did");
        }
    }

    /// <summary>
    /// Option 2 of a built mod changes the top's model and normal and the hair's skeleton entry. Read back, all three are option 2's;
    /// compiled as read, they are what the build wrote. Each used from underneath again, option 2's entries go (their files stay on
    /// disk) while the default files keep theirs.
    /// </summary>
    private static async Task OptionChangesRoundTrip(string root)
    {
        const string name = "Option Changes";
        var mod = await BuildOptionChanges(root, name);
        var built = PenumbraModMeta.Load(mod);
        var two = PackPlace.Of(ModelGroup, ModelTwo);
        var twoRef = built.FindGroupView(ModelGroup.ToString())!.Options.Single(o => o.Name == "2").Ref;
        var modelPath = new GearSubject(TopItem).ModelGamePath(HyurM);
        Require(built.TryGetFile(twoRef, modelPath, out var twoModelRel), $"{name}: the build put option 2's model in it");

        var read = Read(mod);
        var top = read.Items.Single(i => i.Subject is GearSubject);
        var hair = read.Items.Single(i => i.Subject is FeatureSubject);
        var material = MaterialNamed(top, "_a")!;
        var normal = Slot(material, TextureType.Normal)!;
        Require(top.Models.Count(m => m.Option == two) == 1 && top.Models.Count(m => m.Option == null) == 1,
            $"{name}: the model reads back as the default files' and option 2's own ({string.Join(", ", top.Models.Select(m => m.Option ?? "null"))})");
        Require(normal.Changes is [{ } change] && change.Place == two && built.TryGetFile(twoRef, normal.GamePath, out var twoNormalRel)
                && SamePath(change.SourcePath, PathNormalizer.ToDiskPath(mod, twoNormalRel)),
            $"{name}: the normal reads back with option 2's file as its change there ({normal.Changes.Count})");
        Require(hair.Meta.EstByRace.GetValueOrDefault(HyurM.RaceCode) == 12 && hair.Meta.In(two)?.EstByRace.GetValueOrDefault(HyurM.RaceCode) == 34,
            $"{name}: the skeleton entry reads back per place ({hair.Meta.EstByRace.GetValueOrDefault(HyurM.RaceCode)}, {hair.Meta.In(two)?.EstByRace.GetValueOrDefault(HyurM.RaceCode)})");

        var topBaseline = CompileOptions(top, read);
        var hairBaseline = CompileOptions(hair, read);
        // Both items' entries against the mod's: the top writes its Eqdp entry, the hair its skeleton entries.
        List<string> MetaOff(PenumbraModMeta meta)
        {
            var both = new LiveCompile();
            both.Manipulations.AddRange(CompileOptions(top, read).Manipulations);
            both.Manipulations.AddRange(CompileOptions(hair, read).Manipulations);
            return MetaDiffers(both, meta);
        }
        var written = built.AllFiles().Select(f => WriteConflict.KeyFor(f.Option, f.GamePath)).ToHashSet(StringComparer.Ordinal);
        var made = topBaseline.Files.Keys.Concat(hairBaseline.Files.Keys).ToHashSet(StringComparer.Ordinal);
        Require(made.SetEquals(written) && MetaOff(built).Count == 0,
            $"{name}: the read items compile to what the build wrote (missing: {string.Join(", ", written.Except(made))}; extra: {string.Join(", ", made.Except(written))}; meta: {string.Join(", ", MetaOff(built))})");
        Require(LiveReconciler.Plan(topBaseline, CompileOptions(top, read), NoneBefore, NoneApplied, NoneShared).IsEmpty
                && LiveReconciler.Plan(hairBaseline, CompileOptions(hair, read), NoneBefore, NoneApplied, NoneShared).IsEmpty,
            $"{name}: saved as read, nothing is written");

        // Use the one underneath for each, as the session does.
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.Groups.AddRange(read.Groups.Select(g => g.Clone()));
        session.Items.Add(top);
        session.Items.Add(hair);
        int m = top.Materials.IndexOf(material), t = material.Textures.IndexOf(normal);
        bool underneath = session.UseUnderneath(new Target(TargetKind.Model, top.Key, top.Models.FindIndex(x => x.Option == null)), two)
                          & session.UseUnderneath(new Target(TargetKind.Texture, top.Key, m, t), two)
                          & session.UseUnderneath(new Target(TargetKind.Meta, hair.Key), two);
        Require(underneath && top.Models.Count == 1 && normal.Changes.Count == 0 && hair.Meta.In(two) == null,
            $"{name}: each of the three is used from underneath in option 2 ({top.Models.Count}, {normal.Changes.Count}, {hair.Meta.InPlaces.Count})");

        var topPlan = LiveReconciler.Plan(topBaseline, CompileOptions(top, read), NoneBefore, NoneApplied, NoneShared);
        var hairPlan = LiveReconciler.Plan(hairBaseline, CompileOptions(hair, read), NoneBefore, NoneApplied, NoneShared,
            new LiveMetaState { Holds = HoldsOf(read, hair) });
        Require(topPlan.Set.Count == 2 && topPlan.Set.All(r => r.Removes && r.Option == twoRef.Serialize()) && hairPlan.Set.Count == 0
                && hairPlan.Write is [{ Removes: true } est] && est.Option == twoRef,
            $"{name}: the save takes out option 2's model, normal and skeleton entry, and nothing else ({string.Join(", ", topPlan.Set.Select(r => $"{r.Option}|{r.GamePath}|{r.Removes}"))}; {hairPlan.Write.Count} entries)");

        var request = Request(mod, Live(topPlan, built));
        request.Manipulations.AddRange(hairPlan.Write.Select(w => new ManipulationEdit
        {
            Option = w.Option.Serialize(), Identity = w.Identity, Json = w.Json.ToString(Newtonsoft.Json.Formatting.None), Removes = w.Removes, Label = w.Label,
        }));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"{name}: the save is written ({Describe(report)})");

        var after = PenumbraModMeta.Load(mod);
        Require(!after.TryGetFile(twoRef, modelPath, out _) && !after.TryGetFile(twoRef, normal.GamePath, out _)
                && after.TryGetFile(OptionRef.Default, modelPath, out _) && after.TryGetFile(OptionRef.Default, normal.GamePath, out _),
            $"{name}: option 2's model and normal are gone from it, the default files keep theirs");
        Require(File.Exists(PathNormalizer.ToDiskPath(mod, twoModelRel)), $"{name}: option 2's model file is left on disk");
        var estAfter = Manipulations(after).Where(kv => kv.Value["Type"]?.ToString() == "Est").Select(kv => kv.Key).ToList();
        Require(estAfter.Count == 1 && MetaOff(after).Count == 0,
            $"{name}: the default files keep their skeleton entry, option 2's is gone ({string.Join(", ", estAfter)}; differ: {string.Join(", ", MetaOff(after))})");

        var again = Read(mod);
        var topAgain = again.Items.Single(i => i.Subject is GearSubject);
        Require(topAgain.Models.All(x => x.Option == null) && Slot(MaterialNamed(topAgain, "_a")!, TextureType.Normal)!.Changes.Count == 0
                && again.Items.Single(i => i.Subject is FeatureSubject).Meta.InPlaces.Count == 0,
            $"{name}: read again, option 2 changes nothing");
    }

    /// <summary>The hair's skeleton entry edited in option 2 is written there alone; the default files' entry stays.</summary>
    private static async Task MetaChangeRoundTrip(string root)
    {
        const string name = "Option Meta Edit";
        var mod = await BuildOptionChanges(root, name);
        var two = PackPlace.Of(ModelGroup, ModelTwo);
        var read = Read(mod);
        var hair = read.Items.Single(i => i.Subject is FeatureSubject);
        var baseline = CompileOptions(hair, read);
        if (hair.Meta.In(two) is { } rows)
            rows.EstByRace[HyurM.RaceCode] = 56;
        var plan = LiveReconciler.Plan(baseline, CompileOptions(hair, read), NoneBefore, NoneApplied, NoneShared, new LiveMetaState { Holds = HoldsOf(read, hair) });
        Require(plan.Write is [{ Removes: false } edit] && !edit.Option.IsDefault && plan.Set.Count == 0,
            $"{name}: the edit writes option 2's entry only ({plan.Write.Count})");

        var request = Request(mod, []);
        request.Manipulations.AddRange(plan.Write.Select(w => new ManipulationEdit
        {
            Option = w.Option.Serialize(), Identity = w.Identity, Json = w.Json.ToString(Newtonsoft.Json.Formatting.None), Label = w.Label,
        }));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Conflicts.Count == 0, $"{name}: the entry is written ({Describe(report)})");
        var again = Read(mod).Items.Single(i => i.Subject is FeatureSubject);
        Require(again.Meta.EstByRace.GetValueOrDefault(HyurM.RaceCode) == 12 && again.Meta.In(two)?.EstByRace.GetValueOrDefault(HyurM.RaceCode) == 56,
            $"{name}: read again, option 2 has the new entry and the default files the old ({again.Meta.EstByRace.GetValueOrDefault(HyurM.RaceCode)}, {again.Meta.In(two)?.EstByRace.GetValueOrDefault(HyurM.RaceCode)})");
    }

    /// <summary>
    /// A material edited in the Files view and then in the Items view stays a copy of the mod's own, colour table and all, and its new
    /// image isn't read as the preset. A texture set up by an older version stays as it is meanwhile.
    /// </summary>
    private static async Task FilesViewCopyStaysACopy(string root)
    {
        const string name = "Files View Copy";
        var mod = await Build(root, name);
        var (project, session, store, pack) = OpenInWindow(mod, byPosition: false);
        var editor = (ModEditor)typeof(ModSession).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(ModEditor)).GetValue(session)!;
        SetBacking(editor.Host, nameof(StudioHost.PluginDirectory), Path.Combine(AppContext.BaseDirectory, "Studio"));
        MaterialSetup Material(string suffix) => MaterialNamed(pack.Items.Single(i => i.Subject is GearSubject), suffix)!;
        var path = Material("_a").FromMod;
        var olderPath = PathNormalizer.GamePath(Slot(Material("_b"), TextureType.Normal)!.GamePath);

        var image = Path.Combine(root, "copy_n.png");
        using (var pixels = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(16, 16, new(128, 128, 255, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(pixels, image);
        var older = new ResourceReplacement
        {
            GamePath = olderPath, Option = OptionRef.Default.Serialize(), SourcePath = image, Compression = TextureCompression.Auto,
            Generated = new GeneratedFile
            {
                Kind = GeneratedKind.Texture, Shader = ShaderType.Character,
                Slot = new TextureSlot { Type = TextureType.Normal, Postfix = MaterialNaming.DefaultPostfix(TextureType.Normal), SourcePath = image, Compression = TextureCompression.Auto },
            },
        };
        project.Sidecar.Replacements.Add(older);
        var asItWas = Newtonsoft.Json.JsonConvert.SerializeObject(older);

        project.Sidecar.Replacements.Add(new ResourceReplacement
        {
            GamePath = path, Option = OptionRef.Default.Serialize(), CloneModMaterial = true,
            Authored = new MaterialSetup
            {
                Name = Path.GetFileNameWithoutExtension(path), ShaderType = Material("_a").ShaderType,
                Textures = { new TextureSlot { Type = TextureType.Normal, Postfix = MaterialNaming.DefaultPostfix(TextureType.Normal), SharedGamePath = Slot(Material("_a"), TextureType.Normal)!.GamePath } },
            },
        });
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], project.Sidecar.Replacements, null, 2), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        Require(store.Refresh(), $"{name}: the store reads the edit");
        var merged = store.Merge([]);
        pack.Items.Clear();
        pack.Items.AddRange(merged);

        var material = Material("_a");
        material.Translucent = true;
        var normal = Slot(material, TextureType.Normal)!;
        (normal.SourcePath, normal.UseWhiteDummy, normal.SharedGamePath, normal.Compression) = (image, false, string.Empty, TextureCompression.Auto);
        pack.MarkDirty();
        pack.Flush();
        session.Flush();
        Require(session.FindReplacement(path, OptionRef.Default) is { Authored.Translucent: true, CloneModMaterial: true, TemplatePath: "" },
            $"{name}: edited in the Items view as well, it is still made from the mod's own");
        var recipes = project.Sidecar.Replacements.Where(r => r.Generated?.Slot?.SourcePath == image && !PathNormalizer.SameGamePath(r.GamePath, olderPath)).ToList();
        Require(recipes.Count == 1 && recipes[0].Reading == null, $"{name}: and its new image isn't read as the preset ({recipes.Count}, {recipes.FirstOrDefault()?.Reading})");
        Require(session.FindReplacement(olderPath, OptionRef.Default) is { } kept && Newtonsoft.Json.JsonConvert.SerializeObject(kept) == asItWas,
            $"{name}: a texture set up by an older version stays as it was when another part is edited");
    }

    /// <summary>A material with a colour table of its own: <paramref name="bytes"/> with every byte of the table told by <paramref name="seed"/>.</summary>
    private static (byte[] Bytes, byte[] Table) WithTable(byte[] bytes, int seed)
    {
        var info = MtrlReader.Read(bytes);
        var table = info.DataSet.Select((_, i) => (byte)(i * 7 + seed)).ToArray();
        info.DataSet = table;
        return (MaterialPatcher.Write(info), table);
    }

    /// <summary>
    /// A material of the mod renamed in the mod window, then edited, renamed again and edited again: every save is written, from the
    /// mod's own original, though its old name is out of the mod and the game has a material there.
    /// </summary>
    private static async Task RenamedMaterialKeepsSaving(string root)
    {
        const string name = "Renamed Material";
        var mod = await Build(root, name);
        var path = MaterialNamed(Read(mod).Items.Single(i => i.Subject is GearSubject), "_a")!.FromMod;
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, path, out var rel), $"{name}: the material is in the mod");
        var disk = PathNormalizer.ToDiskPath(mod, rel);
        var games = File.ReadAllBytes(disk);
        var (own, table) = WithTable(games, 3);
        File.WriteAllBytes(disk, own);

        var (_, _, pack, save) = SavingWindow(mod, name, vanilla: Vanilla().Add(path, games), withEdits: true);
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        async Task Step(string step, string from, string now, Action<MaterialSetup> edit)
        {
            var material = Top().Materials.FirstOrDefault(m => m.Name.EndsWith(from, StringComparison.Ordinal));
            Require(material != null, $"{name}: {step}, the window has the material ({from})");
            edit(material!);
            await save(step);
            var written = PenumbraModMeta.Load(mod);
            Require(written.TryGetFile(OptionRef.Default, path.Replace("_a.mtrl", now + ".mtrl", StringComparison.Ordinal), out var nowRel)
                    && MtrlReader.Read(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, nowRel))) is var info && info.DataSet.AsSpan().SequenceEqual(table)
                    && (info.MaterialFlags1 & InstantEdit.Services.Materials.Presets.PresetChecks.Translucent) != 0 == material!.Translucent,
                $"{name}: {step}, it has the mod's own colour table and the edits so far");
            Require(!written.AllFiles().Any(f => PathNormalizer.SameGamePath(f.GamePath, path)), $"{name}: {step}, the old name stays out of the mod");
        }
        await Step("renamed", "_a", "_z", m => m.Name = "mt_c0101e6000_top_z");
        await Step("Translucent switched", "_z", "_z", m => m.Translucent = !m.Translucent);
        await Step("renamed again", "_z", "_q", m => m.Name = "mt_c0101e6000_top_q");
        await Step("saved with another part edited", "_q", "_q", _ => MaterialNamed(Top(), "_b")!.ShowBackfaces = true);
        await Step("Translucent switched back", "_q", "_q", m => m.Translucent = !m.Translucent);
        Require(File.ReadAllBytes(disk).AsSpan().SequenceEqual(own), $"{name}: the mod's original file is as it was");
    }

    /// <summary>An option's own copy renamed: later saves start from that option's original, not from the default files' material of the old name.</summary>
    private static async Task RenamedCopyKeepsItsOptionsFile(string root)
    {
        const string name = "Renamed Option Copy";
        var mod = await Build(root, name);
        var path = MaterialNamed(Read(mod).Items.Single(i => i.Subject is GearSubject), "_a")!.FromMod;
        var meta = PenumbraModMeta.Load(mod);
        var red = meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == "Red").Ref;
        meta.TryGetFile(OptionRef.Default, path, out var rel);
        var (own, table) = WithTable(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)), 11);
        Directory.CreateDirectory(Path.Combine(mod, "own"));
        File.WriteAllBytes(Path.Combine(mod, "own", "red.mtrl"), own);
        var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
        var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        var option = json["Groups"]!.AsArray().SelectMany(g => g!["Options"]!.AsArray()).Single(o => (string?)o!["Name"] == "Red")!.AsObject();
        (option["Files"] ??= new JsonObject())[path] = "own/red.mtrl";
        File.WriteAllText(metaPath, json.ToJsonString());

        var renamed = path.Replace("_a.mtrl", "_z.mtrl", StringComparison.Ordinal);
        var shader = MtrlReader.Read(own);
        for (int save = 1; save <= 3; save++)
        {
            var material = new MaterialSetup { Name = "mt_c0101e6000_top_z", ShaderType = ShaderInfo.FromShaderPack(shader.ShaderPackageName)!.Value, Translucent = save == 3 };
            for (int i = 0; i < shader.TextureOffsets.Length; i++)
                if (MaterialPatcher.TypeOf(shader, i) is { } type)
                    material.Textures.Add(new TextureSlot { Type = type, Postfix = MaterialNaming.DefaultPostfix(type), SharedGamePath = PathNormalizer.GamePath(shader.TextureOffsets[i].Path) });
            var report = await new WriteJob(Request(mod,
            [
                new() { GamePath = renamed, Option = red.Serialize(), IsNew = true, CloneModMaterial = true, TemplatePath = path, Authored = material },
                new() { GamePath = path, Option = red.Serialize(), Removes = true },
            ])).Task;
            Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"{name}: save {save} is written ({Describe(report)})");
            Require(PenumbraModMeta.Load(mod).TryGetFile(red, renamed, out var redRel)
                    && MtrlReader.Read(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, redRel))).DataSet.AsSpan().SequenceEqual(table),
                $"{name}: save {save}, Red's material has Red's own colour table");
        }
    }

    /// <summary>In the mod window, a material made from a preset: the save says how the preset reads the material's new image, blended when it is Translucent.</summary>
    private static async Task WindowKeepsThePresetsReading(string root)
    {
        const string name = "Preset Reading";
        var (project, session, _, pack) = OpenInWindow(await Build(root, name), byPosition: false);
        var editor = (ModEditor)typeof(ModSession).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(ModEditor)).GetValue(session)!;
        SetBacking(editor.Host, nameof(StudioHost.PluginDirectory), Path.Combine(AppContext.BaseDirectory, "Studio"));
        var image = Path.Combine(root, "preset_n.png");
        using (var pixels = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(16, 16, new(128, 128, 255, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(pixels, image);

        var material = MaterialNamed(pack.Items.Single(i => i.Subject is GearSubject), "_a")!;
        var normal = Slot(material, TextureType.Normal)!;
        (normal.SourcePath, normal.UseWhiteDummy, normal.UseVariants, normal.SharedGamePath, normal.Compression) = (image, false, false, string.Empty, TextureCompression.Auto);
        TextureReading? Saved()
        {
            pack.MarkDirty();
            pack.Flush();
            session.Flush();
            return project.Sidecar.Replacements.SingleOrDefault(r => r.Generated?.Slot?.SourcePath == image)?.Reading;
        }
        Require(Saved() == null && project.Sidecar.Replacements.Any(r => r.Generated?.Slot?.SourcePath == image), $"{name}: the mod's own material isn't read as the preset");
        material.ShaderType = material.ModShader == ShaderType.CharacterLegacy ? ShaderType.Character : ShaderType.CharacterLegacy;
        var preset = MtrlReader.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Studio", MaterialPresetLibrary.FindPresetPath(material)!)));
        var cutOut = Saved();
        Require(cutOut == AutoCompression.ReadingOf(TextureType.Normal, material.ShaderType, preset, false) && cutOut.AlphaThreshold != null,
            $"{name}: with another shader it is made from the preset, and read as that does ({cutOut})");
        material.Translucent = true;
        Require(Saved() == cutOut! with { Translucent = true }, $"{name}: and blended once it is Translucent ({Saved()})");
    }

    /// <summary>
    /// The mod window's session and store over the built mod, its options addressed by position when <paramref name="byPosition"/>
    /// (a mod made before groups and options had ids): the store reads it, and the pack shows what it read.
    /// </summary>
    private static (ModProject Project, ModSession Session, ModStore Store, PortSession Pack) OpenInWindow(string mod, bool byPosition)
    {
        if (byPosition)
        {
            var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
            var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
            foreach (var group in json["Groups"]!.AsArray())
            {
                group!.AsObject().Remove("Id");
                foreach (var option in group["Options"]!.AsArray())
                    option!.AsObject().Remove("Id");
            }
            File.WriteAllText(metaPath, json.ToJsonString());
            File.Delete(Path.Combine(mod, StudioProject.FileName));
        }
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        SetBacking(editor, nameof(ModEditor.Host), ModWindowRemovalScenarios.HostWithBackups(Path.GetDirectoryName(mod)!).Host);
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        SetBacking(editor, nameof(ModEditor.Sync), new ModSync(editor, session));
        session.Attach(project);
        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, 1), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        var store = new ModStore(editor, new Catalog()) { Issues = () => [], ModelAttributes = _ => [] };
        var pack = new PortSession(null!, store);
        store.Requests = item => pack.ItemRequest(item, GameData());
        store.Items = () => pack.Items;
        store.Reindexed = pack.ItemReindexed;
        store.Readdressed = pack.FollowPlaces;
        Require(store.Refresh(), "the store reads the mod");
        pack.Items.AddRange(store.Merge([]));
        return (project, session, store, pack);
    }

    /// <summary>The game data <c>PortSession.ItemRequest</c> reads, as <see cref="RequestFor"/> has it: Hyur men's materials, the game's top for a dummy.</summary>
    private static ItemRequestData GameData() => new(
        _ => 0, (_, _) => null, _ => null, _ => null,
        (_, _) => [HyurM], (_, _) => HyurM, (_, _, _) => null, _ => new HashSet<RaceGender> { HyurM, ElezenM, LalaM },
        (_, _, _) => 0, (_, _) => null, (_, _) => true, (_, _) => null, path => path == TopModel,
        path => path == TopModel ? VanillaModelReader.Read(InstantEdit.TestSupport.TestModels.TwoMeshModel()) : null, _ => null, _ => []);

    /// <summary>
    /// In the mod window, on a mod whose options are addressed by position: an item's texture change and own metadata rows follow
    /// their option when the colours trade places, the rows of an option that is removed go while the change of the one moving
    /// up follows it, and the change goes with its group.
    /// </summary>
    private static async Task ChangesFollowTheModsOptions(string root)
    {
        const string name = "Changes Follow";
        var (project, session, store, pack) = OpenInWindow(await Build(root, name), byPosition: true);
        OptionRef Where(string option) => project.Meta.Groups.Single(g => g.Name == "Colour").Options.Single(o => o.Name == option).Ref;
        var top = pack.Items.Single(i => i.Subject is GearSubject);
        var normal = Slot(MaterialNamed(top, "_a")!, TextureType.Normal)!;
        normal.Changes.Add(new TextureChange { Place = store.Read.Ids.Place(Where("Red")), SourcePath = @"C:\made\up\normal_red.tex" });
        top.Meta.InPlaces.Add(new PlaceMeta { Place = store.Read.Ids.Place(Where("Blue")), EqpEntry = 0x1234, OwnEqp = true });
        string Said() => $"{string.Join(", ", normal.Changes.Select(c => c.Place))}; {string.Join(", ", top.Meta.InPlaces.Select(p => p.Place))}";

        var colour = Where("Red").Group;
        Require(session.MoveOption(Where("Red"), 1) && Where("Red") == new OptionRef(colour, "#1"), $"{name}: Red moves below Blue ({Where("Red")})");
        Require(normal.Changes is [{ } red] && red.Place == store.Read.Ids.Place(Where("Red"))
                && top.Meta.InPlaces is [{ } blue] && blue.Place == store.Read.Ids.Place(Where("Blue")),
            $"{name}: the change follows Red and the rows Blue as they trade places ({Said()})");

        session.RemoveOption(Where("Blue"), deleteFiles: false);
        Require(Where("Red") == new OptionRef(colour, "#0") && normal.Changes is [{ } moved] && moved.Place == store.Read.Ids.Place(Where("Red"))
                && top.Meta.InPlaces.Count == 0,
            $"{name}: Blue's rows go with it, and Red's change follows Red up ({Said()})");

        session.RemoveGroup(colour, deleteFiles: false);
        Require(normal.Changes.Count == 0, $"{name}: the change goes with its group ({Said()})");
    }

    /// <summary>
    /// A mod with material a in each colour and none in the default files, addressed by position: one colour's reads back as
    /// the original and the other's as its copy, not both as copies. The original's colour removed with its files kept, the
    /// other moves up into its address: the top, shown as read, isn't held for that, and a save afterwards writes nothing of it.
    /// </summary>
    private static async Task OptionMaterialsReadAndFollow(string root)
    {
        const string name = "Option Materials";
        var mod = await OptionMaterialsMod(root, name);

        var (project, session, store, pack) = OpenInWindow(mod, byPosition: true);
        OptionRef Where(string option) => project.Meta.Groups.Single(g => g.Name == "Colour").Options.Single(o => o.Name == option).Ref;
        var top = pack.Items.Single(i => i.Subject is GearSubject);
        var aName = MaterialNamed(top, "_a")!.Name;
        string Materials() => string.Join(", ", top.Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        var a = top.Materials.Where(m => m.Name == aName).ToList();
        Require(a.Count == 2 && a.Count(m => m.IsOptionCopy) == 1 && a.Count(m => pack.IsCopy(top, m)) == 1,
            $"{name}: material a reads back as one colour's original and the other's copy ({Materials()})");

        var original = a.Single(m => !m.IsOptionCopy).Option;
        var gone = new[] { "Red", "Blue" }.Single(c => store.Read.Ids.Place(Where(c)) == original);
        var stays = gone == "Red" ? "Blue" : "Red";
        session.RemoveOption(Where(gone), deleteFiles: false);
        Require(!store.Holds(top), $"{name}: with {gone} removed, the top shown as read isn't held as the window had it ({Materials()})");
        string Written() => string.Join("; ", project.Sidecar.Replacements.Select(r => $"{r.Option}|{r.GamePath}|{r.SourcePath}").Order(StringComparer.Ordinal));
        var before = Written();
        pack.MarkDirty();
        pack.Flush();
        session.Flush();
        Require(Written() == before, $"{name}: a save afterwards writes nothing of the top into {stays}, now at {gone}'s address ({Written()})");
    }

    /// <summary>
    /// The same mod, the top shown as read but waiting for a write to be read back: Red, the first colour, removed, the top
    /// is held and its material a in Blue follows Blue up to Red's address, so the read the hold keeps it over doesn't leave
    /// it naming an option that is gone.
    /// </summary>
    private static async Task WaitingItemFollowsTheOptions(string root)
    {
        const string name = "Waiting Item";
        var mod = await OptionMaterialsMod(root, name);
        var (project, session, store, pack) = OpenInWindow(mod, byPosition: true);
        OptionRef Where(string option) => project.Meta.Groups.Single(g => g.Name == "Colour").Options.Single(o => o.Name == option).Ref;
        var top = pack.Items.Single(i => i.Subject is GearSubject);
        string Materials() => string.Join(", ", top.Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        var blue = top.Materials.Single(m => m.Option == store.Read.Ids.Place(Where("Blue")));
        store.Hold.Saved(top.Key, "a save not read back yet");

        session.RemoveOption(Where("Red"), deleteFiles: false);
        Require(store.Holds(top) && top.Materials.Contains(blue) && blue.Option == store.Read.Ids.Place(Where("Blue")),
            $"{name}: with Red removed, the waiting top is held and Blue's material a follows Blue ({Materials()}; Blue at {store.Read.Ids.Place(Where("Blue"))})");
    }

    /// <summary>
    /// The same mod, addressed by position. Material a picked in Blue's view: Red, the first colour, removed, it is still picked
    /// in Blue's view at Blue's new address, and the next read (the top shown as read, which follows then) doesn't leave
    /// another part picked at its old position. Blue's option picked and removed leaves the group picked.
    /// </summary>
    private static async Task PickedPlacesFollowTheOptions(string root)
    {
        const string name = "Picked Places";
        var mod = await OptionMaterialsMod(root, name);
        var (project, session, store, pack) = OpenInWindow(mod, byPosition: true);
        OptionRef Where(string option) => project.Meta.Groups.Single(g => g.Name == "Colour").Options.Single(o => o.Name == option).Ref;
        string Place(string option) => store.Read.Ids.Place(Where(option));
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        string Materials() => string.Join(", ", Top().Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        var blue = Place("Blue");
        var inBlue = Top().Materials.FindIndex(m => m.Option == blue);
        var target = new Target(TargetKind.Material, Top().Key, inBlue);
        pack.SelectIn(target, blue, blue);

        session.RemoveOption(Where("Red"), deleteFiles: false);
        Require(Place("Blue") != blue && pack.SelectedIn == Place("Blue") && pack.PickedFrom == Place("Blue"),
            $"{name}: with Red removed, material a is still picked in Blue's view, at Blue's new address ({pack.SelectedIn}, from {pack.PickedFrom}; Blue at {Place("Blue")})");

        session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(mod, project.Meta, [], [], null, 2), new ModFileFactsCache(), Vanilla(), CancellationToken.None);
        pack.EnsureLoaded();
        Require(pack.Selection is { Kind: TargetKind.Item } || pack.Selection is { Kind: TargetKind.Material, Index: var at } && at < Top().Materials.Count
                && Top().Materials[at].Option == Place("Blue") && Top().Materials[at].Name == Top().Materials.Find(m => m.Option == Place("Blue"))?.Name,
            $"{name}: after the next read, what is picked is Blue's material a or the top ({pack.Selection}; {Materials()})");

        pack.Selection = Target.ForPackOption(Place("Blue"));
        PackPlace.TryParse(Place("Blue"), out var colour, out _);
        session.RemoveOption(Where("Blue"), deleteFiles: false);
        Require(pack.Selection == Target.ForPackGroup(colour), $"{name}: with Blue removed while picked, its group is picked ({pack.Selection})");
    }

    /// <summary>A mod with the top's model and material a in each colour, files of their own, and none in the default files.</summary>
    private static async Task<string> OptionMaterialsMod(string root, string name)
    {
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var (materialPath, defaultRel) = meta.AllFiles().Where(f => f.Option.IsDefault && f.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal))
            .Select(f => (f.GamePath, meta.TryGetFile(OptionRef.Default, f.GamePath, out var rel) ? rel : string.Empty)).First();
        // The model and material a in each colour, files of their own, as a mod made with one .mtrl per option has them.
        Require(meta.TryGetFile(OptionRef.Default, TopModel, out var modelRel), $"{name}: the built mod has the top's model");
        foreach (var (path, from) in new[] { (materialPath, defaultRel), (TopModel, modelRel) })
        {
            foreach (var colour in new[] { "Red", "Blue" })
            {
                var into = meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == colour).Ref;
                var rel = Path.Combine(colour.ToLowerInvariant(), Path.GetFileName(path));
                Directory.CreateDirectory(Path.Combine(mod, colour.ToLowerInvariant()));
                File.Copy(PathNormalizer.ToDiskPath(mod, from), Path.Combine(mod, rel));
                meta.SetFile(into, path, rel);
            }
            meta.RemoveFile(OptionRef.Default, path);
        }
        meta.Save(mod, backupFirst: false);
        return mod;
    }

    /// <summary>
    /// A material swap: the top's model and material a in the default files, and Blue with only its own file at material a's
    /// path. It reads back as Blue's own copy, and a save of the unedited mod writes and removes nothing.
    /// </summary>
    private static async Task OptionMaterialSwapSavesNothing(string root)
    {
        const string name = "Option Material Swap";
        var mod = await Build(root, name);
        var meta = PenumbraModMeta.Load(mod);
        var (materialPath, defaultRel) = meta.AllFiles().Where(f => f.Option.IsDefault && f.GamePath.EndsWith("_top_a.mtrl", StringComparison.Ordinal))
            .Select(f => (f.GamePath, meta.TryGetFile(OptionRef.Default, f.GamePath, out var rel) ? rel : string.Empty)).First();
        var blue = meta.FindGroupView(ColourGroup.ToString())!.Options.Single(o => o.Name == "Blue").Ref;
        Directory.CreateDirectory(Path.Combine(mod, "swap"));
        File.Copy(PathNormalizer.ToDiskPath(mod, defaultRel), Path.Combine(mod, "swap", Path.GetFileName(materialPath)));
        meta.SetFile(blue, materialPath, Path.Combine("swap", Path.GetFileName(materialPath)));
        meta.Save(mod, backupFirst: false);

        string Files() => string.Join("; ", Directory.GetFiles(mod, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".", StringComparison.Ordinal))
            .Select(f => $"{Path.GetRelativePath(mod, f)}={Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(f)))[..8]}")
            .Order(StringComparer.Ordinal));
        var (project, session, store, pack) = OpenInWindow(mod, byPosition: false);
        var top = pack.Items.Single(i => i.Subject is GearSubject);
        var aName = MaterialNamed(top, "_a")!.Name;
        var bluePlace = store.Read.Ids.Place(blue);
        string Materials() => string.Join(", ", top.Materials.Select(m => $"{m.Name}@{m.Option ?? "null"}{(m.IsOptionCopy ? " copy" : "")}"));
        Require(top.Materials.Count(m => m.Name == aName) == 2 && top.Materials.Exists(m => m.Name == aName && m.Option == null && !m.IsOptionCopy)
                && top.Materials.Exists(m => m.Name == aName && m.Option == bluePlace && m.IsOptionCopy),
            $"{name}: Blue's own file reads as Blue's copy of material a ({Materials()})");

        string Written() => string.Join("; ", project.Sidecar.Replacements.Select(r => $"{r.Option}|{r.GamePath}|{r.SourcePath}").Order(StringComparer.Ordinal));
        var (files, written) = (Files(), Written());
        pack.MarkDirty();
        pack.Flush();
        session.Flush();
        Require(Written() == written, $"{name}: an unedited save writes no replacement ({Written()})");
        Require(Files() == files, $"{name}: and writes or removes no file of the mod ({Files()} was {files})");
    }

    /// <summary>
    /// In the mod window: an option made there and a texture change put in it, saved through the store with the request
    /// <c>PortSession.ItemRequest</c> makes. The change takes the option's id in the mod, and the mod gets the file there.
    /// </summary>
    private static async Task NewOptionTakesItsChange(string root)
    {
        const string name = "New Option Change";
        var mod = await Build(root, name);
        var (project, _, store, pack) = OpenInWindow(mod, byPosition: false);
        var colour = store.Groups.Single(g => g.Name == "Colour");
        var green = new PackOption { Id = Guid.Parse("3b8e1f60-9a2d-4c75-b1e4-6d0f8a2c7e19"), Name = "Green", Key = "green" };
        colour.Options.Add(green);
        var top = pack.Items.Single(i => i.Subject is GearSubject);
        var normal = Slot(MaterialNamed(top, "_a")!, TextureType.Normal)!;
        var file = Path.Combine(root, name + " Sources", "normal_green.tex");
        File.WriteAllBytes(file, TextureEditScenarios.Tex(Bc7, 64, 64, 1, 210));
        var before = PackPlace.Of(colour.Id, green.Id);
        normal.Changes.Add(new TextureChange { Place = before, SourcePath = file });

        store.Save(pack.Items, store.ModName, store.ModDescription);
        Require(before != PackPlace.Of(colour.Id, green.Id), $"{name}: the mod gives the new option an id of its own ({before})");
        var made = project.Meta.Groups.Single(g => g.Name == "Colour").Options.SingleOrDefault(o => o.Name == "Green")?.Ref;
        Require(made is { } option && normal.Changes is [{ } change] && change.Place == store.Read.Ids.Place(option) && change.Place == PackPlace.Of(colour.Id, green.Id),
            $"{name}: the change takes the id the mod gave the new option ({made}; {string.Join(", ", normal.Changes.Select(c => c.Place))})");
        Require(made is { } at && project.Sidecar.Replacements.Any(r => OptionRef.Parse(r.Option) == at && PathNormalizer.SameGamePath(r.GamePath, normal.GamePath)
                                                                    && SamePath(r.SourcePath, file)),
            $"{name}: the save sets the change's file in the new option ({string.Join(", ", project.Sidecar.Replacements.Select(r => $"{r.Option}|{r.GamePath}"))})");
    }

    /// <summary>
    /// The top for Hyur men with material a (a BC7 normal, placeholders for the rest) and the hairstyle with its skeleton
    /// entry 12; option 2 of group Model has its own top model, its own normal and the hair's own skeleton entry 34.
    /// </summary>
    private static async Task<string> BuildOptionChanges(string root, string name)
    {
        var sources = Path.Combine(root, name + " Sources");
        Directory.CreateDirectory(sources);
        string Source(string file, byte[] bytes)
        {
            var path = Path.Combine(sources, file);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var two = PackPlace.Of(ModelGroup, ModelTwo);
        var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a");
        foreach (var tex in material.Textures)
            tex.UseWhiteDummy = true;
        var normal = Slot(material, TextureType.Normal)!;
        normal.UseWhiteDummy = false;
        normal.SourcePath    = Source("normal.tex", TextureEditScenarios.Tex(Bc7, 64, 64, 1, 100));
        normal.Compression   = TextureCompression.Auto;
        normal.Changes.Add(new TextureChange { Place = two, SourcePath = Source("normal_long.tex", TextureEditScenarios.Tex(Bc7, 64, 64, 1, 200)) });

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
                        new() { Race = HyurM.Race, Gender = HyurM.Gender, Option = PackPlace.Default,
                                SourcePath = Source("top.mdl", ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"])) },
                        new() { Race = HyurM.Race, Gender = HyurM.Gender, Option = two,
                                SourcePath = Source("top_long.mdl", ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"], bones: ["j_kosi", "j_sebo_a", "j_sebo_b"])) },
                    },
                    Materials           = new List<MaterialSetup> { material },
                    ModelMaterialSlots  = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 } },
                    NativeRaces         = new HashSet<RaceGender> { HyurM },
                    MaterialRaces       = [HyurM],
                    MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
                },
                new()
                {
                    Subject            = Hair,
                    Models             = new List<RaceModelEntry> { new() { Race = HyurM.Race, Gender = HyurM.Gender, Option = PackPlace.Default,
                                                                            SourcePath = Source("hair.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel()) } },
                    Materials          = new List<MaterialSetup>(),
                    ModelMaterialSlots = new List<ModelMaterialSlot>(),
                    NativeRaces        = new HashSet<RaceGender> { HyurM },
                    EstOverrides       = [new ModEstOverride { RaceGender = HyurM, SetId = 205, SkeletonId = 12 }],
                    MetaInPlaces       = [new PlaceMetaBuild(two, null, [new ModEstOverride { RaceGender = HyurM, SetId = 205, SkeletonId = 34 }])],
                },
            },
            Groups = new List<PackGroup>
            {
                new() { Id = ModelGroup, Name = "Model", Options = [new() { Id = ModelOne, Name = "1" }, new() { Id = ModelTwo, Name = "2" }] },
            },
        }).Task;
        Require(build.FatalError == null && build.Failed == 0,
            $"the mod {name} is built ({build.FatalError}{string.Join("; ", build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return Path.Combine(modRoot, name);
    }

    /// <summary>A read item compiled as <c>PortSession.ItemRequest</c> asks for it, with a hair's skeleton entries in each place.</summary>
    private static LiveCompile CompileOptions(PortItem item, ModItems read)
    {
        var basic = RequestFor(item);
        static RaceGender Race(string code) => RaceInfo.FromCode(ushort.Parse(code, System.Globalization.CultureInfo.InvariantCulture))!.Value;
        List<ModEstOverride> Est(IReadOnlyDictionary<string, ushort> rows) => item.Subject is FeatureSubject feature
            ? rows.Select(e => new ModEstOverride { RaceGender = Race(e.Key), SetId = feature.Id, SkeletonId = e.Value }).ToList()
            : [];
        var request = new ItemBuildRequest
        {
            Option              = basic.Option,
            Subject             = basic.Subject,
            Models              = basic.Models,
            Materials           = basic.Materials,
            ModelMaterialSlots  = basic.ModelMaterialSlots,
            NativeRaces         = basic.NativeRaces,
            MaterialRaces       = basic.MaterialRaces,
            MaterialRaceByModel = basic.MaterialRaceByModel,
            DummyBasePaths      = basic.DummyBasePaths,
            EstOverrides        = Est(item.Meta.EstByRace),
            MetaInPlaces        = item.Meta.InPlaces.Select(p => new PlaceMetaBuild(p.Place, null, Est(p.EstByRace))).ToList(),
        };
        return LiveCompiler.Compile(request, new LiveCompileInputs
        {
            OptionOf       = read.Ids.OptionOf,
            PresetPath     = MaterialPresetLibrary.FindPresetPath,
            Groups         = read.Groups,
            VariantOptions = read.VariantOptions,
        });
    }

    /// <summary>
    /// A group switched to multi-select in the mod window stays so, its default pick as that option's bit, through
    /// set-up edits saved into its options: the first made while the window's groups were still read as single-select.
    /// </summary>
    private static async Task GroupTypeSurvivesSaves(string root)
    {
        const string name = "Group Type";
        var mod = await Build(root, name);
        var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
        var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        json["Groups"]!.AsArray().Single(g => (string?)g!["Name"] == "Colour")!["DefaultSettings"] = 1;   // Blue picked
        File.WriteAllText(metaPath, json.ToJsonString());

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

        var groupId = ColourGroup.ToString();
        string Type() => (string?)PenumbraModMeta.Load(mod).CopyGroup(groupId)?["Type"] ?? "(none)";
        long? Default() => (long?)PenumbraModMeta.Load(mod).CopyGroup(groupId)?["DefaultSettings"];
        bool InColours() => project.Sidecar.Replacements.Any(r => string.Equals(OptionRef.Parse(r.Option).Group, groupId, StringComparison.OrdinalIgnoreCase));
        PortItem Top() => pack.Items.Single(i => i.Subject is GearSubject);
        async Task Save()
        {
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
        }

        session.SetGroupType(groupId, ModGroupType.Multi);
        Require(Type() == "Multi" && Default() == 2 && pack.Groups.Single(g => g.Id == ColourGroup) is { Multi: false },
            $"{name}: the group is multi-select on disk with Blue's bit, the window's groups still read before ({Type()}, {Default()})");

        // The colours' images, one in each option, set to another compression.
        Slot(MaterialNamed(Top(), "_b")!, TextureType.Diffuse)!.Compression = TextureCompression.Bc7;
        await Save();
        Require(InColours(), $"{name}: the edit is saved into the colours");
        Require(Type() == "Multi" && Default() == 2 && pack.Groups.Single(g => g.Id == ColourGroup) is { Multi: true },
            $"{name}: after the save the group is still multi-select with Blue's bit, and the window reads it so ({Type()}, {Default()})");

        Slot(MaterialNamed(Top(), "_b")!, TextureType.Diffuse)!.Compression = TextureCompression.Bc3;
        await Save();
        Require(Type() == "Multi" && Default() == 2, $"{name}: and after another save ({Type()}, {Default()})");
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

        var backup = store.For(mod).FirstOrDefault();
        Require(backup != null, "the removal has a backup");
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

    /// <summary>An emote built with a file per option reads back in the mod's window with each option's own file, and compiles to what was written.</summary>
    private static async Task EmoteFilesPerOption(string root)
    {
        var sources = Path.Combine(root, "Emote Option Sources");
        var modRoot = Path.Combine(root, "Emote Option Mods");
        Directory.CreateDirectory(sources);
        Directory.CreateDirectory(modRoot);
        string Source(string name, byte seed)
        {
            var path = Path.Combine(sources, name);
            File.WriteAllBytes(path, Enumerable.Range(0, 64).Select(i => (byte)(i * seed)).ToArray());
            return path;
        }
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        session.LoadedForRegression();
        var item = new PortItem(new AnimationSubject(DanceTarget)) { Animation = AnimationSetup.For(DanceTarget) };
        session.Items.Add(item);
        var row = item.Animation!.Timelines.Single();
        var group = session.SpreadAnimations(item, row, [Source("Fast.pap", 3), Source("Slow.pap", 5)]);

        ItemBuildRequest RequestOf(PortItem of) => new()
        {
            Option = of.Meta.Option ?? PackPlace.Default, Subject = of.Subject, Models = [], Materials = [], ModelMaterialSlots = [], NativeRaces = new HashSet<RaceGender>(),
            AnimationFiles = InstantEdit.Studio.Services.Animation.AnimationPathPlanner.Plan(of.Animation!, [HyurM.RaceCode], path => path),
        };
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = "Emotes", DisplayName = "Emotes", PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory = Path.Combine(root, "Cache"), Meta = new ModMetaInfo(), Items = [RequestOf(item)], Groups = session.Groups.Select(g => g.Clone()).ToList(),
        }).Task;
        Require(report.FatalError == null && report.Failed == 0, $"emote options: built ({report.FatalError}, {report.Failed})");

        var mod = Path.Combine(modRoot, "Emotes");
        var meta = PenumbraModMeta.Load(mod);
        const string papPath = "chara/human/c0101/animation/a0001/bt_common/emote/fake_dance.pap";
        var options = meta.Groups.Single().Options;
        Require(options.Select(o => o.Name).SequenceEqual(["Fast", "Slow"]) && !meta.FilesOf(OptionRef.Default).Any()
                && options.All(o => meta.TryGetFile(o.Ref, papPath, out var rel) && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, rel)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(sources, o.Name + ".pap")))),
            "emote options: each option has its own file at the emote's path");

        var back = Read(mod).Items.Single(i => i.Subject is AnimationSubject);
        var changes = back.Animation!.Timelines.Single().Changes;
        Require(back.Meta.Option is null or "" && back.Animation.Timelines.Single().PapSource.Length == 0 && back.Animation.Races.SequenceEqual([HyurM.RaceCode])
                && changes.Select(c => c.Place).Order(StringComparer.Ordinal).SequenceEqual(group.Options.Select(o => PackPlace.Of(group.Id, o.Id)).Order(StringComparer.Ordinal)) && changes.All(c => c.Races == null),
            $"emote options: the mod reads back with a file for each option ({back.Meta.Option}; {string.Join(", ", changes.Select(c => $"{c.Place}={Path.GetFileName(c.PapSource)}"))})");
        var inputs = new LiveCompileInputs { OptionOf = place => OptionRef.Parse(place), PresetPath = MaterialPresetLibrary.FindPresetPath };
        var compile = LiveCompiler.Compile(RequestOf(back), inputs);
        Require(compile.Files.Keys.Order(StringComparer.Ordinal).SequenceEqual(options.Select(o => WriteConflict.KeyFor(o.Ref, papPath)).Order(StringComparer.Ordinal)),
            $"emote options: and compiles to both files ({string.Join(", ", compile.Files.Keys)})");
        changes.Single(c => c.Place == PackPlace.Of(group.Id, group.Options[0].Id)).PapSource = Source("Faster.pap", 7);
        var plan = LiveReconciler.Plan(compile, LiveCompiler.Compile(RequestOf(back), inputs), NoneBefore, NoneApplied, NoneShared);
        Require(plan.Set.Count == 1 && plan.Clear.Count == 0 && plan.Set[0].Option == options[0].Ref.Serialize(), $"emote options: changing one option's file saves that one ({plan.Set.Count})");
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

    private static WriteRequest Request(string mod, List<ResourceReplacement> replacements, FakeVanillaFiles? vanilla = null)
    {
        var request = new WriteRequest
        {
            ModPath         = mod,
            ModFolderName   = Path.GetFileName(mod),
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            Vanilla         = vanilla ?? Vanilla(),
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
                && ItemEffectModWrite.Problem(meta, OptionRef.Default, TopEffect) is not null
                && SetupEffectPlan.ModProblem(meta, OptionRef.Default, TopEffect, made, () => false) is not null
                && SetupEffectPlan.ModProblem(meta, OptionRef.Default, TopEffect, Guid.Empty, () => { asked++; return true; }) is not null && asked == 0,
            $"{which}: where it can't, the open mod refuses the effect, as for a group not made here");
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

    // ── Parts groups in a mod window ─────────────────────────────────────────

    private static readonly string PartsId = PartToggleGroups.IdFor(EquipSlot.Body, 6000).ToString();

    /// <summary>
    /// A top whose parts are tagged and a mod without a Parts group reads as one left out; one of untagged parts as none.
    /// Ticked, the save writes the group. Unticked, it leaves the mod and what is made here at once, the top leaves it out,
    /// and a later save of the top neither makes it again nor finds it changed elsewhere. Ticked again, before or after
    /// a write, it is written again. A model with tags swapped in where there were none makes the group.
    /// </summary>
    private static async Task PartsLeftOutAndAdded(string root)
    {
        const string which = "parts left out";
        var mod = await BuildEffectMod(root, "Parts Elsewhere", false, null, tagged: true, agree: true);
        var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
        var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        json["Groups"] = new JsonArray();   // as a mod made elsewhere, with the parts tagged and no group for them
        File.WriteAllText(metaPath, json.ToJsonString());

        var w = new LiveWindow(mod, EffectVanilla(agree: true));
        Require(w.Top.Meta.Parts is { LeftOut: true, Name: "", Parts.Count: 0 } && w.Store.Read.Items.Single().Meta.Parts is { LeftOut: true },
            $"{which}: tagged parts and no group read as the group left out");

        w.Top.Meta.Parts = null;
        await w.Save($"{which}, added");
        Require(PartsOptions(mod).SequenceEqual(["A", "B"]) && Owned(w) && w.Top.Meta.Parts == null,
            $"{which}: ticked, the save writes the group, made here, and it reads back as made by default ({string.Join(", ", PartsOptions(mod))})");

        // Unticked: out of the mod, the sidecar and its ledger at once; ticked again before anything is written.
        w.Session.RemoveGroup(PartsId, deleteFiles: false);
        Require(PenumbraModMeta.Load(mod).CopyGroup(PartsId) == null && !Owned(w) && !Ledgered(w) && w.Top.Meta.Parts is { LeftOut: true },
            $"{which}: unticked, the group leaves the mod and what is made here, and the top leaves it out");
        w.Reread();
        Require(w.Top.Meta.Parts is { LeftOut: true }, $"{which}: read back, the top still leaves it out");
        w.Top.Meta.Parts = null;
        await w.Save($"{which}, added again at once");
        Require(PartsOptions(mod).SequenceEqual(["A", "B"]) && Owned(w), $"{which}: ticked again at once, it is written again");

        // Unticked, then another edit of the top saved.
        w.Session.RemoveGroup(PartsId, deleteFiles: false);
        w.Reread();
        w.Top.Models[0].SourcePath = TaggedModel(root, "Parts Elsewhere", "ab", "atr_tv_a", "atr_tv_b");
        await w.Save($"{which}, another edit");
        Require(PenumbraModMeta.Load(mod).CopyGroup(PartsId) == null && !Owned(w) && w.Top.Meta.Parts is { LeftOut: true },
            $"{which}: another edit of the top saved leaves the group out, with nothing changed elsewhere");

        w.Top.Meta.Parts = null;
        await w.Save($"{which}, added after a write");
        Require(PartsOptions(mod).SequenceEqual(["A", "B"]) && Owned(w), $"{which}: ticked after a write, it is written again");

        // Untagged parts: no group and nothing left out, until a model with tags comes in.
        var plain = await BuildEffectMod(root, "Parts Untagged", false, null, agree: true);
        var p = new LiveWindow(plain, EffectVanilla(agree: true));
        Require(p.Top.Meta.Parts == null && PenumbraModMeta.Load(plain).Groups.Count == 0, $"{which}: untagged parts read as no set-up");
        p.Top.Models[0].SourcePath = TaggedModel(root, "Parts Untagged", "ab", "atr_tv_a", "atr_tv_b");
        await p.Save($"{which}, tags swapped in");
        Require(PartsOptions(plain).SequenceEqual(["A", "B"]) && p.Top.Meta.Parts == null,
            $"{which}: a model with tags swapped in makes the group ({string.Join(", ", PartsOptions(plain))})");
    }

    /// <summary>
    /// A build's Parts group renamed in the window's set-up: the save writes the names, the mod reads back as the window
    /// has it, and a window opened later has nothing to save. Renamed again, then back, the mod has the build's group again.
    /// </summary>
    private static async Task PartsRenamed(string root)
    {
        const string which = "parts renamed";
        var mod = await BuildEffectMod(root, "Parts Renamed", false, null, tagged: true, agree: true);
        var vanilla = EffectVanilla(agree: true);
        var w = new LiveWindow(mod, vanilla);
        Require(w.Top.Meta.Parts == null && PartsOptions(mod).SequenceEqual(["A", "B"]), $"{which}: a build's group reads as made by default");

        w.Top.Meta.Parts = PartsSetup("Top Bits", ("a", "Sleeves", false));
        await w.Save(which);
        Require(PartsName(mod) == "Top Bits" && PartsOptions(mod).SequenceEqual(["Sleeves", "B"]),
            $"{which}: the save writes the names ({PartsName(mod)}: {string.Join(", ", PartsOptions(mod))})");
        var read = w.Store.Read.Items.Single(i => i.Subject is GearSubject);
        Require(read.Meta.Parts is { Name: "Top Bits" } && Print(w.Top) == Print(read), $"{which}: read back, the mod's top is the window's");

        var later = new LiveWindow(mod, vanilla);
        int revision = later.Session.SetUpRevision;
        later.Pack.MarkDirty();
        later.Pack.Flush();
        Require(later.Top.Meta.Parts is { Name: "Top Bits" } && later.Session.SetUpRevision == revision,
            $"{which}: a window opened later reads the names and has nothing to save");

        w.Top.Meta.Parts = PartsSetup("Top Pieces", ("a", "Sleeves", false));
        await w.Save($"{which} again");
        Require(PartsName(mod) == "Top Pieces" && PartsOptions(mod).SequenceEqual(["Sleeves", "B"]), $"{which}: renamed again ({PartsName(mod)})");

        w.Top.Meta.Parts = null;
        await w.Save($"{which} back");
        Require(PartsName(mod) == "Top Parts" && PartsOptions(mod).SequenceEqual(["A", "B"]) && !Owned(w) && w.Top.Meta.Parts == null,
            $"{which}: back to its names, the mod has the build's group and nothing is made here ({PartsName(mod)}: {string.Join(", ", PartsOptions(mod))})");
    }

    /// <summary>
    /// Which parts start on, for a group in the mod: set in meta.json at once and in the set-up, kept when the group is
    /// written again for a renamed part, and following each part when a tag comes in between two others.
    /// </summary>
    private static async Task PartsDefaults(string root)
    {
        const string which = "parts defaults";
        var mod = await BuildEffectMod(root, "Parts Defaults", false, null, tagged: true, agree: true);
        var w = new LiveWindow(mod, EffectVanilla(agree: true));
        long? Defaults() => (long?)PenumbraModMeta.Load(mod).CopyGroup(PartsId)?["DefaultSettings"];

        w.Top.Models[0].SourcePath = TaggedModel(root, "Parts Defaults", "ac", "atr_tv_a", "atr_tv_c");
        await w.Save($"{which}, tags a and c");
        Require(PartsOptions(mod).SequenceEqual(["A", "C"]) && Defaults() == 0b11, $"{which}: tags a and c, both on ({Defaults()})");

        Require(w.Session.SetOptionDefault(PartsId, 1, false) && Defaults() == 0b01, $"{which}: c off is set in the mod at once ({Defaults()})");
        Require(!w.Session.SetOptionDefault(PartsId, 1, false) && !w.Session.SetOptionDefault(PartsId, 5, true),
            $"{which}: setting it again, or an option the group lacks, changes nothing");
        w.Top.Meta.Parts = PartsSetup("", ("c", "", true));
        await w.Save($"{which}, c off");
        Require(Defaults() == 0b01 && w.Top.Meta.Parts is { } off && off.Parts.Keys.SequenceEqual(["c"]) && off.Parts["c"].Off,
            $"{which}: saved and read back, c is off ({Defaults()})");

        w.Top.Meta.Parts = PartsSetup("", ("a", "Sleeves", false), ("c", "", true));
        await w.Save($"{which}, a renamed");
        Require(PartsOptions(mod).SequenceEqual(["Sleeves", "C"]) && Defaults() == 0b01, $"{which}: the group written again keeps c off ({Defaults()})");

        w.Top.Models[0].SourcePath = TaggedModel(root, "Parts Defaults", "abc", "atr_tv_a", "atr_tv_b", "atr_tv_c");
        await w.Save($"{which}, tag b added");
        Require(PartsOptions(mod).SequenceEqual(["Sleeves", "B", "C"]) && Defaults() == 0b011
                && w.Top.Meta.Parts is { } after && after.Parts.Keys.SequenceEqual(["a", "c"]) && after.Parts["c"].Off,
            $"{which}: with b between, a and b are on and c stays off ({Defaults()}; {string.Join(", ", PartsOptions(mod))})");
    }

    /// <summary>The mod's own toggle group for the top is never written by a save of it, whatever its set-up says.</summary>
    private static async Task PartsOwnGroupUntouched(string root)
    {
        const string which = "parts own group";
        const string own = "2f9c6e81-5a3d-4b07-8e14-d6a0b7c3f925";
        var mod = await BuildEffectMod(root, "Parts Own", false, null, tagged: true, agree: true);
        var metaPath = Path.Combine(mod, PenumbraModMeta.FileName);
        var json = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        var group = json["Groups"]!.AsArray().Single()!.AsObject();
        group["Id"] = own;
        group["Name"] = "Own Toggles";
        File.WriteAllText(metaPath, json.ToJsonString());
        var before = PenumbraModMeta.Load(mod).CopyGroup(own)!;

        var w = new LiveWindow(mod, EffectVanilla(agree: true));
        Require(w.Top.Meta.Parts == null && w.Store.Read.PartToggles.GetValueOrDefault(w.Top.Key) == own, $"{which}: the top reads with no set-up");
        w.Top.Meta.Parts = PartsSetup("Top Bits", ("a", "Sleeves", false));
        w.Top.Models[0].SourcePath = TaggedModel(root, "Parts Own", "abc", "atr_tv_a", "atr_tv_b", "atr_tv_c");
        await w.Save(which);
        var after = PenumbraModMeta.Load(mod);
        Require(after.Groups.Count == 1 && Newtonsoft.Json.Linq.JToken.DeepEquals(after.CopyGroup(own), before) && after.CopyGroup(PartsId) == null && !Owned(w),
            $"{which}: the save leaves the mod's own group as it was and makes none ({string.Join(", ", after.Groups.Select(g => g.Name))})");
    }

    /// <summary>
    /// A top in an option with materials of its own, in a mod with no Parts group: ticked, the group can't be made, and the window
    /// keeps the tick through a read until the top goes into the default files; then the save writes the group and the read settles.
    /// </summary>
    private static async Task PartsRefusedTickKept(string root)
    {
        const string which = "parts refused tick";
        var mod = await BuildEffectMod(root, "Parts Refused", true, null, tagged: true, agree: true, inOption: true);
        // The game's material, which the top's copy is made from once it leaves the option that holds the mod's.
        var vanilla = EffectVanilla(agree: true);
        foreach (var folder in new[] { "v0001", "v0002" })
            vanilla.Add($"chara/equipment/e6000/material/{folder}/mt_c0101e6000_top_a.mtrl", ModCheckFixtures.Mtrl(["chara/equipment/e6000/texture/v01_c0101e6000_top_n.tex"]));
        var w = new LiveWindow(mod, vanilla);
        Require(PenumbraModMeta.Load(mod).CopyGroup(PartsId) == null && w.Top.Meta.Parts is { LeftOut: true } && w.Pack.PlaceOf(w.Top) != PackPlace.Default,
            $"{which}: the build made no group for the top in an option, and it reads as left out ({w.Pack.PlaceOf(w.Top)})");

        w.Top.Meta.Parts = null;
        await w.Save($"{which}, ticked");
        w.Reread();
        var view = w.Pack.PartsGroups().SingleOrDefault();
        Require(w.Top.Meta.Parts == null && view is { LeftOut: false, Problem: PartsProblem.InOption } && PenumbraModMeta.Load(mod).CopyGroup(PartsId) == null
                && w.Store.NotSaved.Count == 0,
            $"{which}: ticked and saved, a read keeps the tick, the group can't be made, and no save failed ({view?.Problem}, {w.Top.Meta.Parts?.LeftOut})");

        w.Pack.SetPlace(w.Top, PackPlace.Default);
        await w.Save($"{which}, moved to the default files");
        var read = w.Store.Read.Items.Single(i => i.Subject is GearSubject);
        Require(PartsOptions(mod).SequenceEqual(["A", "B"]) && w.Top.Meta.Parts == null && read.Meta.Parts == null && Print(w.Top) == Print(read),
            $"{which}: in the default files, the save writes the group and the read settles ({string.Join(", ", PartsOptions(mod))}; {read.Meta.Parts?.LeftOut})");
    }

    /// <summary>A model of the top whose parts carry <paramref name="tags"/>, outside the mod.</summary>
    private static string TaggedModel(string root, string mod, string name, params string[] tags)
    {
        var folder = Path.Combine(root, mod + " Models");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".mdl");
        File.WriteAllBytes(path, ModCheckFixtures.Mdl(["/mt_c0101e6000_top_a.mtrl"],
            [new ModCheckFixtures.Mesh(0, tags.Select(t => new ModCheckFixtures.Submesh(t)).ToArray())]));
        return path;
    }

    /// <summary>The top's Parts set-up, normalised as the window keeps it.</summary>
    private static PartToggleSetup? PartsSetup(string name, params (string Letter, string Name, bool Off)[] parts)
        => PartToggleSetup.Normalised(new PartToggleSetup { Name = name, Parts = parts.ToDictionary(p => p.Letter, p => new PartSetup { Name = p.Name, Off = p.Off }) },
            PartToggleGroups.DefaultName("Top"));

    private static string? PartsName(string mod) => (string?)PenumbraModMeta.Load(mod).CopyGroup(PartsId)?["Name"];

    private static List<string> PartsOptions(string mod)
        => (PenumbraModMeta.Load(mod).CopyGroup(PartsId)?["Options"] as Newtonsoft.Json.Linq.JArray)?.Select(o => (string?)o["Name"] ?? string.Empty).ToList() ?? [];

    private static bool Owned(LiveWindow w) => w.Project.Sidecar.OwnedGroups.Any(g => string.Equals(g.Id, PartsId, StringComparison.OrdinalIgnoreCase));

    private static bool Ledgered(LiveWindow w) => w.Project.Sidecar.Ledger.Groups.Any(g => string.Equals(g.Id, PartsId, StringComparison.OrdinalIgnoreCase));

    private static string Print(PortItem item) => ItemFingerprint.Of(item, item.IdentitySlots(), _ => null);

    /// <summary>
    /// The top's request as <c>PortSession.ItemRequest</c> makes it for its Parts group: its place and its parts', models with their
    /// tags, variants, and the set-up and name the window's <paramref name="pack"/> gives it (the item's own without one).
    /// </summary>
    private static ItemBuildRequest PartsRequestFor(PortSession? pack, PortItem item)
    {
        var request = EffectRequest(item, PlaceRows(null, agree: true), agree: true);
        var place = pack?.PlaceOf(item) ?? item.Meta.Option ?? PackPlace.Default;
        for (int i = 0; i < request.Models.Count; i++)
            request.Models[i].Option = pack?.PlaceOf(item, item.Models[i]) ?? item.Models[i].Option ?? place;
        for (int m = 0; m < request.Materials.Count; m++)
        {
            var material = request.Materials[m];
            material.Option = pack?.PlaceOf(item, item.Materials[m]) ?? item.Materials[m].Option ?? place;
            for (int t = 0; t < material.Textures.Count; t++)
                material.Textures[t].Option = pack?.PlaceOf(item, item.Materials[m], item.Materials[m].Textures[t])
                    ?? item.Materials[m].Textures[t].Option ?? material.Option;
        }
        return new ItemBuildRequest
        {
            Option              = place,
            Subject             = request.Subject,
            Models              = request.Models,
            Materials           = request.Materials,
            ModelMaterialSlots  = request.ModelMaterialSlots,
            NativeRaces         = request.NativeRaces,
            MaterialRaces       = request.MaterialRaces,
            MaterialRaceByModel = request.MaterialRaceByModel,
            VanillaEqdp         = request.VanillaEqdp,
            ImcOverrides        = request.ImcOverrides,
            PartAttributes      = request.PartAttributes,
            Parts               = (pack?.PartsSetup(item) ?? item.Meta.Parts)?.Clone(),
            PartsItemName       = pack?.PartsNamedAfter(item) ?? string.Empty,
        };
    }

    /// <summary>
    /// An open mod's window as far as its items go, as <c>LivePage</c> wires it: the session, the store reading the models' tags,
    /// and the items, saved through the store, written as the sync writes them, and read back.
    /// </summary>
    private sealed class LiveWindow
    {
        private readonly string _mod;
        private readonly FakeVanillaFiles _vanilla;
        private readonly ModSync _sync;
        private int _generation;

        public ModProject Project { get; }
        public ModSession Session { get; }
        public ModStore Store { get; }
        public PortSession Pack { get; }

        public LiveWindow(string mod, FakeVanillaFiles vanilla)
        {
            _mod = mod;
            _vanilla = vanilla;
            var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
            SetBacking(editor, nameof(ModEditor.Host), ModWindowRemovalScenarios.HostWithBackups(Path.GetDirectoryName(mod)!).Host);
            Project = ModProject.Load(mod);
            Session = new ModSession(editor);
            _sync = new ModSync(editor, Session);
            SetBacking(editor, nameof(ModEditor.Project), Project);
            SetBacking(editor, nameof(ModEditor.Session), Session);
            SetBacking(editor, nameof(ModEditor.Sync), _sync);
            Session.Attach(Project);
            var models = new ModelFileCache();
            Store = new ModStore(editor, new Catalog()) { Requests = item => PartsRequestFor(Pack, item), Issues = () => [], ModelAttributes = path => models.Read(path).Attributes };
            Pack = new PortSession(null!, Store) { PartsRequestForRegression = item => PartsRequestFor(Pack, item), PartsRules = Store.PartsRules() };
            Session.GroupsRemoved += ids => Pack.LeaveOutParts(ids);
            Reread();
        }

        public PortItem Top => Pack.Items.Single(i => i.Subject is GearSubject);

        /// <summary>The mod on disk read again, and the items merged as the window merges them.</summary>
        public void Reread()
        {
            Project.RefreshFromDisk(force: true);
            Session.Graph = ResourceGraphBuilder.Build(GraphInput.ForMod(_mod, Project.Meta, [], [], null, ++_generation), new ModFileFactsCache(), _vanilla, CancellationToken.None);
            Store.Refresh();
            var merged = Store.Merge(Pack.Items);
            Pack.Items.Clear();
            Pack.Items.AddRange(merged);
        }

        /// <summary>Saves the items, writes what that set up and reads the mod back, three times over, with nothing changed elsewhere.</summary>
        public async Task Save(string which)
        {
            Pack.MarkDirty();
            for (int i = 0; i < 3; i++)
            {
                Pack.Flush();
                Session.Flush();
                var request = SessionRequest(Project, _vanilla);
                var report = await new WriteJob(request).Task;
                Require(report.FatalError == null && report.Failed == 0 && report.Conflicts.Count == 0, $"{which}: it is written ({Describe(report)})");
                Project.AdoptLedger(report.NewLedger!);
                Session.AdoptWritten(request.Replacements);
                typeof(ModSync).GetField("_writtenRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_sync, Session.SetUpRevision);
                Reread();
            }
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
        // Rows written for materials keep the place's own fields (the game's, but in an open mod).
        if (materials.Count > 0 && rows(item, TopEffect) is { } placeRows)
            imc = SetupEffectPlan.KeepPlace(imc, placeRows);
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
    /// atr_tv_a and atr_tv_b; <paramref name="agree"/>: the game's variants read one folder and play one sound;
    /// <paramref name="inOption"/>: the top and its files go into option Red of a group Colour.
    /// </summary>
    private static async Task<string> BuildEffectMod(string root, string name, bool materials, ItemEffectSetup? effect, bool tagged = false, bool agree = false,
        bool withModel = true, bool inOption = false)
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
        var groups = new List<PackGroup>();
        if (inOption)
        {
            groups.Add(new PackGroup { Id = ColourGroup, Name = "Colour", Options = [new() { Id = ColourRed, Name = "Red", Key = "red" }] });
            item.Meta.Option = PackPlace.Of(ColourGroup, ColourRed);
        }

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = name,
            DisplayName     = name,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest> { inOption ? PartsRequestFor(null, item) : EffectRequest(item, PlaceRows(null, agree), EffectVanilla(agree).TryReadBytes, agree) },
            Groups          = groups,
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

        public bool Has(FeatureSubject feature) => true;

        public PortSubject? Subject(uint key) => key == TopItem.RowId ? new GearSubject(TopItem) : key == CoatItem.RowId ? new GearSubject(CoatItem)
            : key == DanceTarget.Key ? new AnimationSubject(DanceTarget) : null;
    }
}
