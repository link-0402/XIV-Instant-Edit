using System.Text.Json.Nodes;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The recipe kinds the mod builder saves into an open mod through the writer: a model written the
/// way a build writes it, a dummy model shaped on the game's, a texture made from a slot, a .tex
/// written at another format, an entry taken out (and put back), a translucent material. Each runs
/// against a temp mod.
/// </summary>
internal static class LiveWriteScenarios
{
    private const string TopModel   = "chara/equipment/e6000/model/c0101e6000_top.mdl";
    private const string LalaModel  = "chara/equipment/e6000/model/c1101e6000_top.mdl";
    private const string TopNormal  = "chara/equipment/e6000/texture/v01_c0101e6000_top_n.tex";
    private const string TopMtrl    = "chara/equipment/e6000/material/v0001/mt_c0101e6000_top_a.mtrl";
    private const string NameA      = "/mt_c0101e6000_top_a.mtrl";
    private const string NameB      = "/mt_c0101e6000_top_b.mtrl";

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-live-write-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await GeneratedModelRenames(root);
            await GeneratedModelMatchesBuilder(root);
            await DummyModelFromGame(root);
            await SlotTextureMade(root);
            await TexRecompress(root);
            await RemovalRetracts(root);
            await RemovalAfterRepoint(root);
            await SharedFileWrittenAnew(root);
            await SharedFileChangedElsewhere(root);
            await TranslucentAuthored(root);
            await ManipulationAdd(root);
            await ManipulationChange(root);
            await ManipulationRemove(root);
            await ManipulationConflict(root);
            await OwnedGroupWrites(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A generated model recipe points the model's meshes at the item's materials, and the ledger records what it was asked for.</summary>
    private static async Task GeneratedModelRenames(string root)
    {
        var mod = NewMod(root, "Gen Model");
        var source = Path.Combine(root, "gen_two.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var report = await Update(mod, null, new ResourceReplacement
        {
            GamePath = TopModel, SourcePath = source, IsNew = true,
            Generated = new GeneratedFile { Kind = GeneratedKind.Model, Links = [0, 1], WrittenNames = [NameA, NameB], HairNames = [false, false] },
        });
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed),
            $"a generated model is written ({Describe(report)})");
        var written = File.ReadAllBytes(Disk(mod, TopModel));
        Require(ModelMaterialRewriter.ReadMeshMaterialsStrict(written).SequenceEqual(new[] { NameA, NameB }),
            "each mesh points at the item's material it links to");
        Require(StudioProjectStore.LoadLedger(mod)?.Files.SingleOrDefault(f => f.GamePath == TopModel)?.Intent?.StartsWith("mdl:", StringComparison.Ordinal) == true,
            "the ledger records what the model was made as");
    }

    /// <summary>The writer's model bytes are the bytes a build writes for the same model and materials.</summary>
    private static async Task GeneratedModelMatchesBuilder(string root)
    {
        var midM = new RaceGender(PlayerRace.Midlander, PlayerGender.Male);
        var source = Path.Combine(root, "match_two.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });
        var materials = new List<MaterialSetup> { new() { Name = "mt_c0101e6000_top_a" }, new() { Name = "mt_c0101e6000_top_b" } };
        var modRoot = Path.Combine(root, "MatchBuild");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Match",
            DisplayName     = "Match",
            PluginDirectory = root,
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject            = subject,
                    Models             = new List<RaceModelEntry> { new() { Race = midM.Race, Gender = midM.Gender, SourcePath = source } },
                    Materials          = materials,
                    ModelMaterialSlots = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 } },
                    NativeRaces        = new HashSet<RaceGender> { midM },
                },
            },
        }).Task;
        Require(build.FatalError == null, $"the build beside it runs ({build.FatalError})");
        var built = File.ReadAllBytes(Disk(Path.Combine(modRoot, "Match"), subject.ModelGamePath(midM)));
        var written = ModelMaterialLinks.WrittenNames(subject, materials, midM);
        var made = ModelFiles.Make(File.ReadAllBytes(source), null, written, ModelFiles.HairNames(materials, written.Count));
        Require(!made.Failed && made.Bytes.AsSpan().SequenceEqual(built), "ModelFiles.Make gives the bytes the build writes for that model");
    }

    /// <summary>A dummy model is shaped on the game's model; with no game model to read, nothing is written and meta.json stays as it was.</summary>
    private static async Task DummyModelFromGame(string root)
    {
        var names = new List<string> { "mt_c0101e6000_top_a.mtrl" };
        var game = InstantEdit.TestSupport.TestModels.TwoMeshModel();
        var mod = NewMod(root, "Dummy Model");
        var dummy = new ResourceReplacement
        {
            GamePath = LalaModel, IsNew = true,
            Generated = new GeneratedFile { Kind = GeneratedKind.DummyModel, BaseModelPath = TopModel, WrittenNames = names },
        };
        var report = await Update(mod, new FakeVanillaFiles().Add(TopModel, game), dummy);
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"a dummy model is written ({Describe(report)})");
        Require(File.ReadAllBytes(Disk(mod, LalaModel)).AsSpan().SequenceEqual(DummyModelBuilder.Build(VanillaModelReader.Read(game), names)),
            "it is the game's model rebuilt as a dummy with the item's materials");

        var missing = NewMod(root, "Dummy Missing");
        var metaBefore = File.ReadAllText(Path.Combine(missing, "meta.json"));
        var failed = await Update(missing, new FakeVanillaFiles(), dummy);
        Require(failed.Entries.Any(e => e.Outcome == WriteOutcome.Failed && e.GamePath == LalaModel) && !File.Exists(Disk(missing, LalaModel)),
            "without the game model the dummy fails and nothing is written");
        Require(File.ReadAllText(Path.Combine(missing, "meta.json")) == metaBefore, "and meta.json is unchanged");
    }

    /// <summary>A texture recipe made from a slot with a placeholder writes the placeholder.</summary>
    private static async Task SlotTextureMade(string root)
    {
        var mod = NewMod(root, "Slot Texture");
        var report = await Update(mod, null, new ResourceReplacement
        {
            GamePath = TopNormal, IsNew = true,
            Generated = new GeneratedFile { Kind = GeneratedKind.Texture, Slot = new TextureSlot { Type = TextureType.Normal, UseWhiteDummy = true }, Shader = ShaderType.Character },
        });
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"a slot texture is written ({Describe(report)})");
        Require(TexHeader.TryRead(Disk(mod, TopNormal), out var head) && head.Width == 16 && head.Height == 16, "the slot's 16x16 placeholder is at its path");
    }

    /// <summary>A .tex asked for at another format is converted to it; with Auto it is copied as it is.</summary>
    private static async Task TexRecompress(string root)
    {
        var source = Path.Combine(root, "src_bc3.tex");
        File.WriteAllBytes(source, TextureEditScenarios.Tex(0x3431, 64, 64, 1, 128));

        var mod = NewMod(root, "Retex");
        var report = await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = source, Compression = TextureCompression.Bc7, IsNew = true });
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"a BC3 .tex asked for as BC7 is written ({Describe(report)})");
        Require(TexHeader.TryRead(Disk(mod, TopNormal), out var head) && head.Format == 0x6432 && head.Width == 64,
            $"the written texture is BC7 at the source's size ({head.FormatName})");

        var auto = NewMod(root, "Retex Auto");
        await Update(auto, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = source, Compression = TextureCompression.Auto, IsNew = true });
        Require(File.ReadAllBytes(Disk(auto, TopNormal)).AsSpan().SequenceEqual(File.ReadAllBytes(source)), "with Auto the .tex is copied as it is");
    }

    /// <summary>A removal takes the entry out and leaves the file; when it goes, the entry points at the mod's file again.</summary>
    private static async Task RemovalRetracts(string root)
    {
        var mod = ModWithOwnTexture(root, "Removal");
        var own = OwnRel;
        var report = await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, Removes = true });
        Require(report.FatalError == null, $"a removal runs ({report.FatalError})");
        Require(!PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, TopNormal, out _), "meta.json has no entry there any more");
        Require(File.Exists(Path.Combine(mod, own)), "the mod's own file is still on disk");
        var line = StudioProjectStore.LoadLedger(mod)?.Files.SingleOrDefault(f => f.GamePath == TopNormal);
        Require(line is { Removed: true } && line.OriginalRelPath != null && PathNormalizer.SameRel(line.OriginalRelPath, own),
            "the ledger line is a removal that remembers the mod's file");

        await Update(mod, null);
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, TopNormal, out var back) && PathNormalizer.SameRel(back, own),
            "the removal cleared, the entry points at the mod's file again");
    }

    /// <summary>A removal after the entry was repointed remembers the mod's own file, and the copy written for the repoint is deleted.</summary>
    private static async Task RemovalAfterRepoint(string root)
    {
        var mod = ModWithOwnTexture(root, "Removal Repoint");
        var source = Path.Combine(root, "repoint.tex");
        File.WriteAllBytes(source, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 9));
        await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = source, Compression = TextureCompression.Auto });
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, TopNormal, out var repointed) && repointed.StartsWith("instant_edit", StringComparison.OrdinalIgnoreCase),
            $"the repointed file goes under instant_edit, beside the mod's own ({repointed})");
        var copy = PathNormalizer.ToDiskPath(mod, repointed);

        await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, Removes = true });
        var line = StudioProjectStore.LoadLedger(mod)?.Files.SingleOrDefault(f => f.GamePath == TopNormal);
        Require(line is { Removed: true } && line.OriginalRelPath != null && PathNormalizer.SameRel(line.OriginalRelPath, OwnRel),
            $"the removal remembers the mod's own file, not the copy ({line?.OriginalRelPath})");
        Require(!File.Exists(copy) && File.Exists(Path.Combine(mod, OwnRel)), "the copy is deleted as stale; the mod's file stays");

        await Update(mod, null);
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, TopNormal, out var back) && PathNormalizer.SameRel(back, OwnRel),
            "the removal cleared, the entry points at the mod's file");
    }

    private const string OtherNormal = "chara/equipment/e6000/texture/v01_c0101e6000_glv_n.tex";

    /// <summary>
    /// Writes a texture for <see cref="TopNormal"/>, then points another entry at the same file, the
    /// way a duplicate clean-up elsewhere does. Returns the shared file.
    /// </summary>
    private static async Task<string> SharedFile(string mod, string source)
    {
        await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = source, Compression = TextureCompression.Auto, IsNew = true });
        var meta = PenumbraModMeta.Load(mod);
        meta.TryGetFile(OptionRef.Default, TopNormal, out var shared);
        meta.SetFile(OptionRef.Default, OtherNormal, shared);
        meta.Save(mod, backupFirst: false);
        return shared;
    }

    /// <summary>A file written here that another entry also points at is left to that entry: the update goes to a file of its own.</summary>
    private static async Task SharedFileWrittenAnew(string root)
    {
        var mod = NewMod(root, "Shared File");
        var first = Path.Combine(root, "shared_first.tex");
        var second = Path.Combine(root, "shared_second.tex");
        var third = Path.Combine(root, "shared_third.tex");
        File.WriteAllBytes(first, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 9));
        File.WriteAllBytes(second, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 21));
        File.WriteAllBytes(third, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 33));
        var shared = await SharedFile(mod, first);

        var report = await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = second, Compression = TextureCompression.Auto, IsNew = true });
        var meta = PenumbraModMeta.Load(mod);
        meta.TryGetFile(OptionRef.Default, TopNormal, out var own);
        meta.TryGetFile(OptionRef.Default, OtherNormal, out var other);
        Require(report.FatalError == null && own.Length > 0 && !PathNormalizer.SameRel(own, shared),
            $"the update goes to a new file ({Describe(report)}{own})");
        Require(PathNormalizer.SameRel(other, shared) && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, shared)).AsSpan().SequenceEqual(File.ReadAllBytes(first)),
            "the other entry keeps the shared file, unchanged");
        Require(own.Length > 0 && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, own)).AsSpan().SequenceEqual(File.ReadAllBytes(second)), "the new file has the update");
        var ledger = StudioProjectStore.LoadLedger(mod)?.Files ?? [];
        Require(ledger.Count == 1 && PathNormalizer.SameRel(ledger[0].RelPath, own),
            "the ledger lists only the new file, so the shared one is the mod's own now");

        await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = third, Compression = TextureCompression.Auto, IsNew = true });
        Require(PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, TopNormal, out var again) && PathNormalizer.SameRel(again, own)
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, own)).AsSpan().SequenceEqual(File.ReadAllBytes(third)),
            "a file nothing else points at is still updated where it is");
    }

    /// <summary>A shared file changed elsewhere since it was written here is a conflict, as an unshared one is: nothing is written until a side is picked.</summary>
    private static async Task SharedFileChangedElsewhere(string root)
    {
        var mod = NewMod(root, "Shared Changed");
        var first = Path.Combine(root, "shared_changed_first.tex");
        var second = Path.Combine(root, "shared_changed_second.tex");
        File.WriteAllBytes(first, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 9));
        File.WriteAllBytes(second, TextureEditScenarios.Tex(0x6432, 8, 8, 1, 21));
        var shared = await SharedFile(mod, first);
        var byHand = TextureEditScenarios.Tex(0x6432, 8, 8, 1, 45);
        File.WriteAllBytes(PathNormalizer.ToDiskPath(mod, shared), byHand);

        var report = await Update(mod, null, new ResourceReplacement { GamePath = TopNormal, SourcePath = second, Compression = TextureCompression.Auto, IsNew = true });
        var meta = PenumbraModMeta.Load(mod);
        Require(report.Conflicts.Count == 1 && meta.TryGetFile(OptionRef.Default, TopNormal, out var own) && PathNormalizer.SameRel(own, shared)
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, shared)).AsSpan().SequenceEqual(byHand),
            $"the update is a conflict and the changed file stays as it is ({report.Conflicts.Count} conflict(s))");

        var useMine = new Dictionary<string, ConflictChoice> { [WriteConflict.KeyFor(OptionRef.Default, TopNormal)] = ConflictChoice.UseMine };
        var mine = await new WriteJob(Request(mod, null, useMine,
            new ResourceReplacement { GamePath = TopNormal, SourcePath = second, Compression = TextureCompression.Auto, IsNew = true })).Task;
        meta = PenumbraModMeta.Load(mod);
        Require(mine.Conflicts.Count == 0 && meta.TryGetFile(OptionRef.Default, TopNormal, out var moved) && !PathNormalizer.SameRel(moved, shared)
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, shared)).AsSpan().SequenceEqual(byHand),
            "\"Use mine\" writes the update to a new file and leaves the shared one as it was changed");
    }

    /// <summary>An authored preset material asked to be translucent and show its backfaces is written with those flags.</summary>
    private static async Task TranslucentAuthored(string root)
    {
        var mod = NewMod(root, "Translucent");
        var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a");
        material.Translucent = true;
        material.ShowBackfaces = true;
        foreach (var tex in material.Textures)
            tex.UseWhiteDummy = true;
        var request = Request(mod, null, new ResourceReplacement { GamePath = TopMtrl, Authored = material, IsNew = true });
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed), $"a translucent material is written ({Describe(report)})");
        var flags = MtrlReader.Read(File.ReadAllBytes(Disk(mod, TopMtrl))).MaterialFlags1;
        Require((flags & InstantEdit.Services.Materials.Presets.PresetChecks.Translucent) != 0, "it has the Translucent flag");
        Require((flags & InstantEdit.Services.Materials.Presets.PresetChecks.HideBackfaces) == 0, "and not the Hide backfaces flag");
    }

    // ── Metadata and groups ──────────────────────────────────────────────────

    private static readonly Guid PartsGroup = Guid.Parse("5d81c2f7-93ae-4b06-8c41-2e7a90b6f301");
    private static readonly Guid PartsSleeves = Guid.Parse("5d81c2f7-93ae-4b06-8c41-2e7a90b6f302");
    private static readonly Guid PartsCollar = Guid.Parse("5d81c2f7-93ae-4b06-8c41-2e7a90b6f303");

    private static string EqpJson(ulong entry)
        => ModMetaWriter.ManipulationJsons([], [], [new ModEqpOverride { Slot = EquipSlot.Body, SetId = 6000, Entry = entry }], [])[0];

    private static ManipulationEdit EqpEdit(ulong entry) => new()
    {
        Identity = PenumbraModMeta.IdentityOf(Newtonsoft.Json.Linq.JObject.Parse(EqpJson(entry))),
        Json     = EqpJson(entry),
        Label    = "Top",
    };

    private static string? EqpOf(string mod, string identity)
        => PenumbraModMeta.Load(mod).FindManipulation(OptionRef.Default, identity)?.ToString(Newtonsoft.Json.Formatting.None);

    private static bool SameJson(string? a, string? b)
        => a != null && b != null && Newtonsoft.Json.Linq.JToken.DeepEquals(Newtonsoft.Json.Linq.JToken.Parse(a), Newtonsoft.Json.Linq.JToken.Parse(b));

    /// <summary>A new metadata entry is written and the ledger says the mod had none; nothing is backed up.</summary>
    private static async Task ManipulationAdd(string root)
    {
        var mod = NewMod(root, "Eqp Add");
        var (store, cache) = Backups(root, "Eqp Add");
        var edit = EqpEdit(0x3F);
        var report = await new WriteJob(MetaRequest(mod, [edit], [], store, cache)).Task;
        Require(report.FatalError == null && report.Conflicts.Count == 0, $"an Eqp entry is written ({Describe(report)})");
        Require(SameJson(EqpOf(mod, edit.Identity), edit.Json), "meta.json has it");
        var line = StudioProjectStore.LoadLedger(mod)?.Manipulations.SingleOrDefault();
        Require(line is { Original: null } && SameJson(line.Written, edit.Json), "the ledger line has what was written, and no original");
        Require(store.For(mod).Count == 0, "nothing was backed up");
    }

    /// <summary>An entry the mod has is written over: the ledger keeps the old one, and meta.json is backed up first.</summary>
    private static async Task ManipulationChange(string root)
    {
        var old = EqpJson(0x01);
        var mod = NewMod(root, "Eqp Change", manipulations: [System.Text.Json.Nodes.JsonNode.Parse(old)]);
        var (store, cache) = Backups(root, "Eqp Change");
        var edit = EqpEdit(0x3F);
        var report = await new WriteJob(MetaRequest(mod, [edit], [], store, cache)).Task;
        Require(report.FatalError == null && report.Conflicts.Count == 0, $"the entry is written over ({Describe(report)})");
        Require(SameJson(EqpOf(mod, edit.Identity), edit.Json), "meta.json has the new entry");
        Require(SameJson(StudioProjectStore.LoadLedger(mod)?.Manipulations.SingleOrDefault()?.Original, old), "the ledger keeps the mod's entry as the original");
        Require(store.For(mod).Count == 1 && Directory.EnumerateFiles(Path.Combine(cache, ModBackupStore.FolderName)).Any(), "one backup of meta.json is in the cache");
    }

    /// <summary>A removal takes the mod's entry out; once the edit goes, it is back.</summary>
    private static async Task ManipulationRemove(string root)
    {
        var old = EqpJson(0x01);
        var mod = NewMod(root, "Eqp Remove", manipulations: [System.Text.Json.Nodes.JsonNode.Parse(old)]);
        var (store, cache) = Backups(root, "Eqp Remove");
        var edit = EqpEdit(0x01);
        edit.Removes = true;
        edit.Json = string.Empty;
        var report = await new WriteJob(MetaRequest(mod, [edit], [], store, cache)).Task;
        Require(report.FatalError == null && EqpOf(mod, edit.Identity) == null, $"a removal takes the entry out ({Describe(report)})");
        Require(StudioProjectStore.LoadLedger(mod)?.Manipulations.SingleOrDefault() is { Written: null } line && SameJson(line.Original, old),
            "the ledger line is a removal that keeps the original");

        var undo = await new WriteJob(MetaRequest(mod, [], [], store, cache)).Task;
        Require(undo.FatalError == null && SameJson(EqpOf(mod, edit.Identity), old), $"with the edit gone, the mod's entry is back ({Describe(undo)})");
        Require(StudioProjectStore.LoadLedger(mod)?.Manipulations.Count is null or 0, "and the ledger forgets it");
    }

    /// <summary>An entry changed by hand after it was written here is a conflict: meta.json keeps the hand edit until "Use mine".</summary>
    private static async Task ManipulationConflict(string root)
    {
        var mod = NewMod(root, "Eqp Conflict");
        var first = EqpEdit(0x3F);
        await new WriteJob(MetaRequest(mod, [first], [])).Task;

        var meta = PenumbraModMeta.Load(mod);
        var byHand = Newtonsoft.Json.Linq.JObject.Parse(EqpJson(0x07));
        meta.UpsertManipulation(OptionRef.Default, byHand);
        meta.Save(mod, backupFirst: false);

        var next = EqpEdit(0x0F);
        var report = await new WriteJob(MetaRequest(mod, [next], [])).Task;
        var key = WriteConflict.KeyFor(OptionRef.Default, "meta:" + next.Identity);
        Require(report.Conflicts.Count == 1 && report.Conflicts[0].Key == key && report.Conflicts[0].Label == "EQP · Top",
            $"the job reports a conflict on the entry ({string.Join(", ", report.Conflicts.Select(c => $"{c.Key} {c.Label}"))})");
        Require(SameJson(EqpOf(mod, next.Identity), byHand.ToString()), "meta.json keeps the hand edit");

        var mine = await new WriteJob(MetaRequest(mod, [next], [], resolutions: new Dictionary<string, ConflictChoice> { [key] = ConflictChoice.UseMine })).Task;
        Require(mine.Conflicts.Count == 0 && SameJson(EqpOf(mod, next.Identity), next.Json), "\"Use mine\" writes the edit");
    }

    /// <summary>A group made here is written with its id, taken out when it goes, and a conflict once changed by hand.</summary>
    private static async Task OwnedGroupWrites(string root)
    {
        var mod = NewMod(root, "Owned Group");
        string Json(params (Guid Id, string Name, ushort Mask)[] options)
        {
            var group = new ModGroupOut
            {
                Id   = PartsGroup,
                Name = "Top parts",
                Imc  = new ModImcGroupOut
                {
                    Slot  = EquipSlot.Body,
                    SetId = 6000,
                    Entry = new ModImcOverride { SetId = 6000, Variant = 1, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0, SoundId = 0 },
                },
            };
            foreach (var (id, name, mask) in options)
                group.Options.Add(new ModOptionOut { Id = id, Name = name, AttributeMask = mask });
            return ModMetaWriter.GroupJson(group);
        }
        var owned = new OwnedGroup { Id = PartsGroup.ToString(), Json = Json((PartsSleeves, "Sleeves", 1)), Label = "Top" };

        var report = await new WriteJob(MetaRequest(mod, [], [owned])).Task;
        Require(report.FatalError == null && PenumbraModMeta.Load(mod).CopyGroup(owned.Id) is { } written && (string?)written["Type"] == "Imc",
            $"the owned group is in meta.json with its id ({Describe(report)})");

        await new WriteJob(MetaRequest(mod, [], [])).Task;
        Require(PenumbraModMeta.Load(mod).CopyGroup(owned.Id) == null, "taken out of the owned groups, it is gone");

        await new WriteJob(MetaRequest(mod, [], [owned])).Task;
        var meta = PenumbraModMeta.Load(mod);
        meta.RenameGroup(owned.Id, "Renamed by hand");
        meta.Save(mod, backupFirst: false);
        var edited = new OwnedGroup { Id = owned.Id, Json = Json((PartsSleeves, "Sleeves", 1), (PartsCollar, "Collar", 2)), Label = "Top" };
        var conflict = await new WriteJob(MetaRequest(mod, [], [edited])).Task;
        Require(conflict.Conflicts.SingleOrDefault()?.Key == WriteConflict.KeyFor(OptionRef.Default, "meta:group:" + owned.Id)
                && conflict.Conflicts[0].Label == "Part toggles · Top",
            $"changed by hand and then edited, it is a conflict ({string.Join(", ", conflict.Conflicts.Select(c => c.Key))})");
        Require((string?)PenumbraModMeta.Load(mod).CopyGroup(owned.Id)?["Name"] == "Renamed by hand", "and the hand edit stays");
    }

    private static (ModBackupStore Store, string Cache) Backups(string root, string name)
    {
        var config = Path.Combine(root, "Config " + name);
        var cache = Path.Combine(root, "Cache " + name);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        return (new ModBackupStore(config), cache);
    }

    /// <summary>A request with metadata edits and groups for a mod made elsewhere (meta.json is backed up before its first rewrite).</summary>
    private static WriteRequest MetaRequest(string mod, List<ManipulationEdit> edits, List<OwnedGroup> groups,
        ModBackupStore? store = null, string? cache = null, Dictionary<string, ConflictChoice>? resolutions = null) => new()
    {
        ModPath         = mod,
        ModFolderName   = Path.GetFileName(mod),
        Meta            = PenumbraModMeta.Load(mod),
        PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
        Sidecar         = new StudioProject(),
        CreatedHere     = false,
        Manipulations   = edits.Select(e => e.Clone()).ToList(),
        OwnedGroups     = groups.Select(g => g.Clone()).ToList(),
        Backups         = store,
        CacheRoot       = cache != null ? () => cache : null,
        Resolutions     = resolutions ?? new Dictionary<string, ConflictChoice>(),
        PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
    };

    // ─────────────────────────────────────────────────────────────────────────

    private static readonly string OwnRel = PathNormalizer.GamePath(TopNormal).Replace('/', '\\');

    /// <summary>A mod whose default files serve its own normal at the natural path.</summary>
    private static string ModWithOwnTexture(string root, string name)
    {
        var mod = NewMod(root, name, new JsonObject { [TopNormal] = OwnRel });
        var own = Path.Combine(mod, OwnRel);
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllBytes(own, TextureEditScenarios.Tex(0x3431, 8, 8, 1, 3));
        return mod;
    }

    private static string NewMod(string root, string name, JsonObject? files = null, JsonNode?[]? manipulations = null)
    {
        var mod = Path.Combine(root, "Mods", name);
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = Guid.NewGuid(),
            ["Name"]        = name,
            ["DefaultData"] = new JsonObject { ["Files"] = files ?? new JsonObject(), ["Manipulations"] = new JsonArray(manipulations ?? []) },
            ["Groups"]      = new JsonArray(),
        }.ToJsonString());
        return mod;
    }

    private static string Disk(string mod, string gamePath) => Path.Combine(mod, PathNormalizer.GamePath(gamePath).Replace('/', Path.DirectorySeparatorChar));

    private static WriteRequest Request(string mod, IVanillaFiles? vanilla, params ResourceReplacement[] replacements)
        => Request(mod, vanilla, new Dictionary<string, ConflictChoice>(), replacements);

    private static WriteRequest Request(string mod, IVanillaFiles? vanilla, IReadOnlyDictionary<string, ConflictChoice> resolutions, params ResourceReplacement[] replacements)
    {
        var request = new WriteRequest
        {
            Resolutions     = resolutions,
            ModPath         = mod,
            ModFolderName   = Path.GetFileName(mod),
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            Vanilla         = vanilla,
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
        };
        request.Replacements.AddRange(replacements.Select(r => r.Clone()));
        return request;
    }

    private static Task<WriteReport> Update(string mod, IVanillaFiles? vanilla, params ResourceReplacement[] replacements)
        => new WriteJob(Request(mod, vanilla, replacements)).Task;

    private static string Describe(WriteReport report)
        => $"{report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == WriteOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))}";
}
