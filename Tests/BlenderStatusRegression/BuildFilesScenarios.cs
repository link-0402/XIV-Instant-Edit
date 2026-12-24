using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The build window's Files view: every file Build will write, predicted without writing any
/// (<see cref="BuildFilePlan"/>), is what a real build writes, at the same places and paths.
/// </summary>
internal static class BuildFilesScenarios
{
    private static readonly GameDataService.GameItem TopItem    = new() { RowId = 11, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem VestItem   = new() { RowId = 12, Name = "Vest", ModelId = 6000, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem GlovesItem = new() { RowId = 13, Name = "Gloves", ModelId = 6002, Slot = EquipSlot.Hands };
    private static readonly GameDataService.GameItem RobeItem   = new() { RowId = 14, Name = "Robe", ModelId = 6004, Slot = EquipSlot.Body };
    private static readonly GameDataService.GameItem BootsItem  = new() { RowId = 15, Name = "Boots", ModelId = 6005, Slot = EquipSlot.Feet };
    private static readonly GameDataService.GameItem CapeItem   = new() { RowId = 16, Name = "Cape", ModelId = 6003, Slot = EquipSlot.Body };
    private static readonly AnimationTarget DanceTarget = new(AnimationSubject.EmoteTag | 901, "Test Dance", 0, "/testdance",
        [new AnimationTimelineRef(1, "emote/test_dance", "Loop", true, null)]);
    private static readonly uint DanceKey = new AnimationSubject(DanceTarget).Key;
    private static readonly RaceGender HyurM   = new(PlayerRace.Midlander, PlayerGender.Male);
    private static readonly RaceGender HyurF   = new(PlayerRace.Midlander, PlayerGender.Female);
    private static readonly RaceGender ElezenM = new(PlayerRace.Elezen, PlayerGender.Male);

    private const ushort Bc7 = 0x6432, Bc3 = 0x3431;
    private const string ElezenTop  = "chara/equipment/e6000/model/c0501e6000_top.mdl";
    private const string EffectPath = "chara/equipment/e6000/vfx/eff/ve0001.avfx";
    private const string EffectTex  = "vfx/test/texture/glow_t.atex";

    private static readonly Guid ColourGroup = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d301");
    private static readonly Guid ColourRed   = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d302");
    private static readonly Guid ColourBlue  = Guid.Parse("3e7b91c4-58a2-4d0f-b6e1-9a20c4f7d303");
    private static readonly Guid GoneGroup   = Guid.Parse("71d0a5e8-2c4b-4f9a-8e37-b5c1d6f2a401");
    private static readonly Guid GoneOption  = Guid.Parse("71d0a5e8-2c4b-4f9a-8e37-b5c1d6f2a402");
    private static readonly Guid CutGroup    = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2601");
    private static readonly Guid CutLong     = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2602");
    private static readonly Guid CutShort    = Guid.Parse("c4a81f37-6e2d-4b90-a5c3-1d7e9f0b2603");

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-build-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Parity(root);
            await AddedEntries(root);
            await Combinations(root);
            await PartSwitches(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    // ── What goes in without an item ─────────────────────────────────────────

    /// <summary>A build of loose files, swaps and typed metadata only: they are in meta.json, the files at the planned paths, and an empty group stays.</summary>
    private static async Task AddedEntries(string root)
    {
        const string made = "chara/equipment/e6000/model/c0101e6000_top.mdl", gone = "chara/equipment/e6000/model/c0201e6000_top.mdl";
        const string from = "chara/equipment/e6000/texture/v01_c0101e6000_top_d.tex", to = "chara/equipment/e0100/texture/v01_c0101e0100_top_d.tex";
        var source = Path.Combine(root, "loose.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var eqp = MetaEntryForm.New(InstantEdit.Studio.Services.Check.MetaType.Eqp);
        MetaEntryForm.SetItem(eqp, 6000, 1);
        var defaults = new PackExtras
        {
            Files = [new() { GamePath = made, Source = source }, new() { GamePath = gone, Source = Path.Combine(root, "not there.mdl") }],
            Swaps = [new() { GamePath = from, Target = to }],
        };
        var groups = new List<PackGroup>
        {
            new()
            {
                Id = ColourGroup, Name = "Colour",
                Options =
                [
                    new()
                    {
                        Id = ColourRed, Name = "Red",
                        Extras = new() { Files = [new() { GamePath = made, Source = source }], Manipulations = [eqp.ToString(Newtonsoft.Json.Formatting.None)] },
                    },
                    new() { Id = ColourBlue, Name = "Blue" },
                ],
            },
            new() { Id = CutGroup, Name = "Cut", Options = [new() { Id = CutLong, Name = "Long" }] },
        };
        var modRoot = Path.Combine(root, "Added Mods");
        Directory.CreateDirectory(modRoot);
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = "Added", DisplayName = "Added", PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory = Path.Combine(root, "Cache"), Meta = new ModMetaInfo { Tags = ["Gear", "Test"] }, Items = [],
            Groups = groups.Select(g => g.Clone()).ToList(), Extras = defaults,
        }).Task;
        Require(report.FatalError == null && report.Failed == 1, $"added entries: built, with only the missing file failing ({report.FatalError}, {report.Failed})");

        var folder = Path.Combine(modRoot, "Added");
        var meta = PenumbraModMeta.Load(folder);
        var red = new OptionRef(ColourGroup.ToString(), ColourRed.ToString());
        Require(meta.SwapsOf(OptionRef.Default).Single() is { GamePath: from, Target: to }, "added entries: the swap is in the default files");
        Require(meta.FilesOf(OptionRef.Default).Single().GamePath == made && meta.FilesOf(red).Single().GamePath == made, "added entries: each place has its file");
        Require(meta.Manipulations(red).Single() is { } row && PenumbraModMeta.IdentityOf(row) == PenumbraModMeta.IdentityOf(eqp), "added entries: the metadata is in its option");
        Require(meta.Groups.Count == 2 && meta.Tags.SequenceEqual(["Gear", "Test"]), $"added entries: without items an empty group stays, and the tags are written ({meta.Groups.Count})");
        var planned = BuildFilePlan.Plan([], groups, _ => null, defaults);
        Require(planned.Count == 3 && planned.Where(f => f.GamePath == made).All(f => File.Exists(Path.Combine(folder, f.Rel))),
            $"added entries: the Files view lists them where the build puts them ({string.Join(", ", planned.Select(f => f.Rel))})");

        // Typed metadata wins over a row the set-up makes about the same thing.
        var carrier = new ModCarrier();
        carrier.Eqp.Add(new ModEqpOverride { SetId = 6000, Slot = EquipSlot.Body, Entry = 7 });
        carrier.Typed.Add(eqp.ToString(Newtonsoft.Json.Formatting.None));
        var both = Path.Combine(root, "Typed Wins");
        Directory.CreateDirectory(both);
        ModMetaWriter.Write(both, "Typed Wins", carrier, [], new ModMetaInfo());
        Require(PenumbraModMeta.Load(both).Manipulations(OptionRef.Default).Single() is { } kept && Newtonsoft.Json.Linq.JToken.DeepEquals(MetaEntryForm.ValueOf(kept), MetaEntryForm.ValueOf(eqp)),
            "added entries: a typed entry replaces the one the item makes");
    }

    /// <summary>A combining group reaches meta.json as Penumbra reads one: its options carry nothing, and a container for each combination carries the files.</summary>
    private static async Task Combinations(string root)
    {
        const string made = "chara/equipment/e6000/model/c0101e6000_top.mdl", from = "chara/equipment/e6000/texture/v01_c0101e6000_top_d.tex",
                     to = "chara/equipment/e0100/texture/v01_c0101e0100_top_d.tex";
        var source = Path.Combine(root, "loose.mdl");
        var group = new PackGroup
        {
            Id = ColourGroup, Name = "Layers", Combining = true, Priority = 2,
            Choices = [new() { Name = "Belt", Description = "A belt" }, new() { Name = "Coat", OnByDefault = true }],
            Options =
            [
                new(), new() { Id = ColourRed, Extras = new() { Files = [new() { GamePath = made, Source = source }] } },
                new(), new() { Id = ColourBlue, Extras = new() { Swaps = [new() { GamePath = from, Target = to }] } },
            ],
        };
        group.NameCombinations();
        var modRoot = Path.Combine(root, "Combining Mods");
        Directory.CreateDirectory(modRoot);
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = "Layers", DisplayName = "Layers", PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory = Path.Combine(root, "Cache"), Meta = new ModMetaInfo(), Items = [], Groups = [group.Clone()],
        }).Task;
        Require(report.FatalError == null && report.Failed == 0, $"combining group: built ({report.FatalError}, {report.Failed})");
        var folder = Path.Combine(modRoot, "Layers");
        var meta = PenumbraModMeta.Load(folder);
        var view = meta.Groups.Single();
        Require(view is { Type: ModGroupType.Combining, Options.Count: 2, FileSets.Count: 4 } && view.Options.Select(o => o.Name).SequenceEqual(["Belt", "Coat"]),
            $"combining group: its options and a file set for each combination are written ({view.Type}, {view.Options.Count}, {view.FileSets.Count})");
        Require(view.FileSets.Select(s => s.Name).SequenceEqual(group.Options.Select(o => o.Name)), $"combining group: in the order Penumbra reads ({string.Join(", ", view.FileSets.Select(s => s.Name))})");
        Require(meta.FilesOf(view.FileSets[1].Ref).Single() is { GamePath: made } file && File.Exists(Path.Combine(folder, file.RelPath)) && meta.SwapsOf(view.FileSets[3].Ref).Single().Target == to
                && !meta.FilesOf(view.FileSets[0].Ref).Any() && !meta.FilesOf(view.FileSets[2].Ref).Any(), "combining group: each combination carries its own files");
        var json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))["Groups"]![0]!;
        Require((long)json["DefaultSettings"]! == 2 && (int)json["Priority"]! == 2 && json["Options"]!.All(o => o["Files"] == null) && (string?)json["Options"]![0]!["Description"] == "A belt",
            "combining group: its default options are bits, and the options carry no files");
    }

    /// <summary>An IMC group made by hand reaches meta.json as Penumbra reads one: the item, its values, and the parts of each option.</summary>
    private static async Task PartSwitches(string root)
    {
        var imc = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(imc, 6000, 2);
        imc["Manipulation"]!["Entry"]!["MaterialId"] = 0L;
        PackGroup Group(string name, params PackChoice[] choices)
            => new() { Name = name, Priority = 3, Page = 1, Imc = new PackImc { Item = imc.ToString(Newtonsoft.Json.Formatting.None), AllVariants = false }, Choices = [.. choices] };
        var switches = Group("Switches", new() { Name = "Belt", Description = "A belt", Parts = 0b11 }, new() { Name = "Cape", Parts = 0b100, OnByDefault = true });
        var modRoot = Path.Combine(root, "Switch Mods");
        Directory.CreateDirectory(modRoot);
        var report = await new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = "Switches", DisplayName = "Switches", PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory = Path.Combine(root, "Cache"), Meta = new ModMetaInfo(), Items = [], Groups = [switches.Clone(), Group("Empty")],
        }).Task;
        Require(report.FatalError == null && report.Failed == 0, $"IMC group: built ({report.FatalError}, {report.Failed})");
        var meta = PenumbraModMeta.Load(Path.Combine(modRoot, "Switches"));
        var view = meta.Groups.Single();
        Require(view is { Type: ModGroupType.Imc, Options.Count: 2 } && Guid.Parse(view.Id) == switches.Id && view.Options.Select(o => o.Name).SequenceEqual(["Belt", "Cape"]),
            $"IMC group: it is written with its options, and one without any is left out ({view.Type}, {view.Options.Count})");
        Require(meta.PartsOf(view.Id, 0) == 0b11 && meta.PartsOf(view.Id, 1) == 0b100 && meta.ChoiceDescription(view.Id, 0) == "A belt" && meta.IsOptionDefault(view, 1) && !meta.IsOptionDefault(view, 0),
            "IMC group: each option has its parts, description and default");
        Require(meta.GroupPriority(view.Id) == 3 && meta.GroupPage(view.Id) == 1 && !meta.ImcFlag(view.Id, "AllVariants") && meta.ImcFlag(view.Id, "OnlyAttributes"), "IMC group: with its settings");
        Require(meta.ImcOf(view.Id) is { } read && PenumbraModMeta.IdentityOf(read) == PenumbraModMeta.IdentityOf(imc) && (int)read["Manipulation"]!["Entry"]!["MaterialId"]! == 1,
            "IMC group: it is about the item, with a material set, as Penumbra needs one");

        // With an item that writes materials, the group has to say the folder and effect its rows do, as it wins over them.
        ModImcOverride Row(byte variant) => new()
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 7, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        };
        var look = new BuildJob(new BuildRequest
        {
            ModRoot = modRoot, ModName = "Look", DisplayName = "Look", PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory = Path.Combine(root, "Cache"), Meta = new ModMetaInfo(), Groups = [switches.Clone()],
            Items =
            [
                new()
                {
                    Subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }), Models = [],
                    Materials = [MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), "mt_c0101e6000_top_a")],
                    ModelMaterialSlots = [], NativeRaces = [], ImcOverrides = [Row(1), Row(2)],
                },
            ],
        });
        Require((await look.Task).FatalError == null, "IMC group: built beside an item with materials");
        var beside = PenumbraModMeta.Load(Path.Combine(modRoot, "Look"));
        var made = beside.Groups.Single(g => g.Type == ModGroupType.Imc).Id;
        Require(beside.ImcOf(made)?["Manipulation"]?["Entry"] is { } entry && (int)entry["MaterialId"]! == 1 && (int)entry["VfxId"]! == 7 && !beside.ImcFlag(made, "OnlyAttributes"),
            "IMC group: it carries the item's material folder and effect");
    }

    // ── Parity with a real build ─────────────────────────────────────────────

    /// <summary>
    /// A pack built through a real build and planned: the planned files Build writes are meta.json's entries, place,
    /// game path and path in the mod each; the file whose source is missing is planned as skipped and is not in
    /// meta.json; identical placeholders are one file; a material path two items write is the first one's; a race
    /// with an empty row still gets its gender's material copies; an item whose option is gone goes into the default files.
    /// </summary>
    private static async Task Parity(string root)
    {
        var (items, groups, mod) = await BuildPack(root);
        var meta = PenumbraModMeta.Load(mod);
        var plan = BuildFilePlan.Plan(items, groups, MaterialPresetLibrary.FindPresetPath);

        static string Key(OptionRef option, string gamePath, string rel) => $"{WriteConflict.KeyFor(option, gamePath)}|{PathNormalizer.RelKey(rel)}";
        var written = meta.AllFiles().Select(f => Key(f.Option, f.GamePath, f.RelPath)).ToHashSet(StringComparer.Ordinal);
        var planned = plan.Where(f => f.Skip == null).Select(f => Key(OptionRef.Parse(f.Place), f.GamePath, f.Rel)).ToHashSet(StringComparer.Ordinal);
        Require(planned.SetEquals(written),
            $"parity: the planned files are what the build wrote (not planned: {string.Join(", ", written.Except(planned))}; not written: {string.Join(", ", planned.Except(written))})");

        var top = new GearSubject(TopItem);
        var gone = plan.Where(f => f.Skip != null).ToList();
        Require(gone.Any(f => f.Part.Kind == TargetKind.Texture && f.Source == "gone_n.tex")
                && gone.All(f => !meta.AllFiles().Any(w => w.Option == OptionRef.Parse(f.Place) && PathNormalizer.SameGamePath(w.GamePath, f.GamePath))),
            $"parity: the files whose source is missing are planned as skipped, and the build has no entry for them ({string.Join(", ", gone.Select(f => f.GamePath))})");

        // A material made dyeable: its normal takes the diffuse's alpha, so it is not one file with the plain placeholder
        // normal of the next material; and the one whose diffuse is gone fails what it makes.
        PlannedFile? Part(string name) => plan.SingleOrDefault(f => f.Item == RobeItem.RowId && f.PartName == name);
        var alphaNormal = Part("mt_c0101e6004_rob_a, Normal");
        var plainNormal = Part("mt_c0101e6004_rob_b, Normal");
        Require(alphaNormal is { SameFile: null, Skip: null } && plainNormal is { SameFile: null, Skip: null }
                && plainNormal.Rel != alphaNormal.Rel,
            $"parity: a dyeable material's normal takes its diffuse's alpha, and the same placeholder normal elsewhere is a file of its own ({alphaNormal?.Sub}, {plainNormal?.SameFile?.GamePath})");
        var goneDiffuse = plan.Where(f => f.Item == RobeItem.RowId && f.PartName.StartsWith("mt_c0101e6004_rob_c", StringComparison.Ordinal)).ToList();
        Require(goneDiffuse.Count == 4 && goneDiffuse.All(f => f.Skip != null),
            $"parity: a dyeable diffuse that is gone skips what is made from it (index, shaded mask, normal) and so the material ({string.Join(", ", goneDiffuse.Select(f => $"{f.PartName}: {f.Skip}"))})");

        // An effect's other file the build skips for one item is still written for the next.
        Require(plan.Where(f => PathNormalizer.SameGamePath(f.GamePath, EffectTex)).ToList() is [{ Skip: null } effectTexture] && effectTexture.Item == TopItem.RowId,
            "parity: an effect's file the cape is missing is the top's, written");

        // Model variants under their own names, and an animation in its option.
        var boots = plan.Where(f => f.Item == BootsItem.RowId && f.Part.Kind == TargetKind.Model).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        Require(boots.Select(f => f.Rel).SequenceEqual(["modelvariants/0101_long.mdl", "modelvariants/0101_short.mdl"])
                && boots.Select(f => f.Place).ToHashSet().SetEquals([PackPlace.Of(CutGroup, CutLong), PackPlace.Of(CutGroup, CutShort)]),
            $"parity: model variants go under their own names into their options ({string.Join(", ", boots.Select(f => f.Rel))})");
        var dance = plan.Where(f => f.Item == DanceKey).ToList();
        Require(dance.Count == 2 && dance.All(f => f.Place == Red) && dance.Count(f => f.Skip != null) == 1 && dance.Any(f => f is { Skip: null, Source: "dance.pap" }),
            $"parity: an animation's files go into its option, the one whose file is gone skipped ({string.Join(", ", dance.Select(f => $"{f.Rel}: {f.Skip}"))})");

        var shared = plan.Where(f => f.SameFile != null).ToList();
        Require(shared.Count >= 2 && shared.All(f => f.Rel == f.SameFile!.Rel)
                && shared.Any(f => f.Item == GlovesItem.RowId && f.SameFile!.Item == TopItem.RowId),
            $"parity: identical placeholders are one file, across items too ({string.Join(", ", shared.Select(f => $"{Path.GetFileName(f.GamePath)} → {f.Rel}"))})");

        var vestMaterial = PathNormalizer.GamePath(top.MaterialGamePath(top.MaterialNameFor("mt_c0101e6000_top_a", HyurM), HyurM));
        var atVest = plan.Where(f => PathNormalizer.SameGamePath(f.GamePath, vestMaterial)).ToList();
        Require(atVest.Count == 1 && atVest[0].Item == TopItem.RowId, "parity: the material path the top and the vest both write is the top's, written once");

        var female = PathNormalizer.GamePath(top.MaterialGamePath(top.MaterialNameFor("mt_c0101e6000_top_a", HyurF), HyurF));
        Require(plan.Any(f => PathNormalizer.SameGamePath(f.GamePath, female) && f.Skip == null),
            $"parity: the female race with an empty row still gets its material copies ({female})");
        Require(plan.Where(f => f.Item == GlovesItem.RowId).All(f => f.Place.Length == 0) && plan.Any(f => f.Item == GlovesItem.RowId),
            "parity: the gloves, whose option is gone, go into the default files");
        Require(plan.Any(f => f.Part.Kind == TargetKind.Model && f.Place == PackPlace.Of(ColourGroup, ColourBlue) && f.Source == BuildFilePlan.MadeByBuild)
                && plan.Count(f => f.Rel.StartsWith("variants/", StringComparison.Ordinal)) == 2
                && plan.Any(f => f.Part.Kind == TargetKind.Effect && PathNormalizer.SameGamePath(f.GamePath, EffectTex)),
            "parity: the dummy model goes into its option, the variant slot is two files, and the effect's texture is planned");

        State(items, groups);
    }

    private static readonly string Red  = PackPlace.Of(ColourGroup, ColourRed);

    /// <summary>The view's state: the set-up is read once per revision, a failure clears on the next one, and a source file that went shows.</summary>
    private static void State(List<ItemBuildRequest> items, List<PackGroup> groups)
    {
        int takes = 0, runs = 0;
        var state = new BuildFilesState(work => { runs++; return Task.FromResult(work()); });
        BuildFilesInput Take()
        {
            takes++;
            return new BuildFilesInput(items, groups);
        }
        Require(state.Plan == null && !state.Busy && runs == 0, "files state: nothing is worked out before it is asked for");
        state.Refresh(1, Take);
        var first = state.Plan;
        state.Refresh(1, Take);
        Require(takes == 1 && runs == 1 && first is { Count: > 0 } && ReferenceEquals(first, state.Plan) && !state.Busy,
            $"files state: the set-up is read once per revision ({takes} reads, {runs} runs)");

        var failing = new BuildFilesState(_ => Task.FromException<List<PlannedFile>>(new IOException("disk gone")));
        failing.Refresh(1, Take);
        Require(failing.Failure is IOException && failing.Plan == null && !failing.Busy,
            "files state: a planning that fails keeps why for the log");

        int throwingTakes = 0;
        var unreadable = new BuildFilesState(work => Task.FromResult(work()));
        BuildFilesInput Throw()
        {
            throwingTakes++;
            throw new InvalidOperationException("set-up changed while read");
        }
        bool threw = false;
        try { unreadable.Refresh(1, Throw); unreadable.Refresh(1, Throw); }
        catch (InvalidOperationException) { threw = true; }
        bool failedThen = !threw && unreadable.Failure is InvalidOperationException && throwingTakes == 1;
        if (!threw)
            unreadable.Refresh(2, Take);
        Require(failedThen && unreadable.Failure == null && unreadable.Plan is { Count: > 0 },
            $"files state: reading the set-up failing is not read again for the same revision, and clears on the next (threw {threw}, reads {throwingTakes})");

        // Planned again from what was read, every few seconds: a source file that went shows, the set-up is not read again.
        var now = TimeSpan.Zero;
        int clockTakes = 0, clockRuns = 0;
        var watched = new BuildFilesState(work => { clockRuns++; return Task.FromResult(work()); }, () => now);
        BuildFilesInput TakeCounted()
        {
            clockTakes++;
            return new BuildFilesInput(items, groups);
        }
        watched.Refresh(1, TakeCounted);
        var before = watched.Plan;
        now = TimeSpan.FromSeconds(1.9);
        watched.Refresh(1, TakeCounted);
        int runsEarly = clockRuns;
        now = TimeSpan.FromSeconds(2.1);
        watched.Refresh(1, TakeCounted);
        bool kept = runsEarly == 1 && clockRuns == 2 && ReferenceEquals(before, watched.Plan);
        File.Delete(items.Single(i => i.Subject.Key == DanceKey).AnimationFiles![0].Source);
        now = TimeSpan.FromSeconds(4.2);
        watched.Refresh(1, TakeCounted);
        Require(kept && clockTakes == 1 && clockRuns == 3 && !ReferenceEquals(before, watched.Plan)
                && watched.Plan!.Single(f => f.Item == DanceKey && f.Source == "dance.pap").Skip != null,
            $"files state: planned again every few seconds from what was read, the same files keeping their plan, a file gone showing ({clockTakes} reads, {clockRuns} runs, kept {kept})");
    }

    /// <summary>
    /// A pack of three items and a group of two colours, built offline: a top for Hyur men (a .mdl), Hyur women (an
    /// empty row) and Elezen men (made from the game's, in the Blue option), with material a (a BC7 normal, a BC3
    /// diffuse, placeholders) and material b (a diffuse of two variants, a normal whose file is gone, placeholders),
    /// and a library effect with its texture; a vest with only a material named as the top's; and gloves whose option
    /// was removed, with a white placeholder diffuse.
    /// </summary>
    private static async Task<(List<ItemBuildRequest> Items, List<PackGroup> Groups, string Mod)> BuildPack(string root)
    {
        var sources = Path.Combine(root, "Parity Sources");
        Directory.CreateDirectory(Path.Combine(sources, "colours"));
        string Source(string file, byte[] bytes)
        {
            var path = Path.Combine(sources, file);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var model  = Source("top.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var gloves = Source("gloves.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var normal  = Source("normal.tex", TextureEditScenarios.Tex(Bc7, 32, 32, 1, 100));
        var diffuse = Source("diffuse.tex", TextureEditScenarios.Tex(Bc3, 32, 32, 1, 110));
        var red  = Source(Path.Combine("colours", "red.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 120));
        var blue = Source(Path.Combine("colours", "blue.tex"), TextureEditScenarios.Tex(Bc3, 32, 32, 1, 130));
        var vestTex = Source("vest_d.tex", TextureEditScenarios.Tex(Bc3, 32, 32, 1, 140));
        var glow = Source("glow.avfx", [1, 2, 3, 4]);
        var glowTex = Source("glow_t.atex", TextureEditScenarios.Tex(Bc3, 16, 16, 1, 150));
        var longCut  = Source("long.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var shortCut = Source("short.mdl", InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var dancePap = Source("dance.pap", [1, 2, 3, 4, 5]);
        // A diffuse of two colours, half of it see-through: made dyeable, its alpha goes into the normal.
        var robeDiffuse = Path.Combine(sources, "robe_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(32, 32))
        {
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                    image[x, y] = x < 16 ? new(200, 30, 30, 120) : new(30, 30, 200, 255);
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, robeDiffuse);
        }

        var preset = MaterialPresets.All.First(p => p.Name == "Gear with Diffuse");
        MaterialSetup Material(string name, string place)
        {
            var material = MaterialSetup.FromPreset(preset, name);
            material.Option = place;
            foreach (var tex in material.Textures)
            {
                tex.UseWhiteDummy = true;
                tex.Option        = place;
            }
            return material;
        }
        void Set(MaterialSetup material, TextureType type, string source)
        {
            var slot = Slot(material, type);
            slot.UseWhiteDummy = false;
            slot.SourcePath    = source;
        }

        var a = Material("mt_c0101e6000_top_a", PackPlace.Default);
        Set(a, TextureType.Normal, normal);
        Set(a, TextureType.Diffuse, diffuse);
        var b = Material("mt_c0101e6000_top_b", PackPlace.Default);
        var variants = Slot(b, TextureType.Diffuse);
        variants.UseWhiteDummy = false;
        variants.UseVariants   = true;
        variants.VariantGroup  = ColourGroup;
        variants.VariantPaths  = [red, blue];
        Set(b, TextureType.Normal, Path.Combine(sources, "gone_n.tex"));

        var vestMaterial = Material("mt_c0101e6000_top_a", PackPlace.Default);
        foreach (var tex in vestMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            vestMaterial.Textures.Remove(tex);
        Set(vestMaterial, TextureType.Diffuse, vestTex);
        Slot(vestMaterial, TextureType.Diffuse).Postfix = "vest_d";

        var gonePlace = PackPlace.Of(GoneGroup, GoneOption);
        var glovesMaterial = Material("mt_c0101e6002_glv_a", gonePlace);
        foreach (var tex in glovesMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            glovesMaterial.Textures.Remove(tex);

        // The robe: a material made dyeable with a placeholder normal, one with the same placeholder normal, and one
        // made dyeable from a diffuse that is gone.
        MaterialSetup Dyeable(string name, string diffusePath)
        {
            var material = Material(name, PackPlace.Default);
            var diffuseSlot = Slot(material, TextureType.Diffuse);
            diffuseSlot.UseWhiteDummy = false;
            diffuseSlot.SourcePath    = diffusePath;
            DyeableSetup.Enable(material, diffuseSlot);
            return material;
        }
        var robeA = Dyeable("mt_c0101e6004_rob_a", robeDiffuse);
        var robeB = Material("mt_c0101e6004_rob_b", PackPlace.Default);
        var robeC = Dyeable("mt_c0101e6004_rob_c", Path.Combine(sources, "gone_d.png"));
        var bootsMaterial = Material("mt_c0101e6005_sho_a", PackPlace.Default);
        foreach (var tex in bootsMaterial.Textures.Where(t => t.Type != TextureType.Diffuse).ToList())
            bootsMaterial.Textures.Remove(tex);

        var blueOption = PackPlace.Of(ColourGroup, ColourBlue);
        var baseModel = VanillaModelReader.Read(InstantEdit.TestSupport.TestModels.TwoMeshModel());
        var effectFiles = new Dictionary<string, string> { [EffectTex] = glowTex };
        ItemBuildRequest Top(ItemEffectBuild? effect) => new()
        {
            Option              = PackPlace.Default,
            Subject             = new GearSubject(TopItem),
            Models              =
            [
                new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = model, Option = PackPlace.Default },
                new() { Race = HyurF.Race, Gender = HyurF.Gender, Option = PackPlace.Default },
                new() { Race = ElezenM.Race, Gender = ElezenM.Gender, UseDummy = true, Option = blueOption },
            ],
            Materials           = [a, b],
            ModelMaterialSlots  = [new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 }],
            NativeRaces         = [HyurM, HyurF, ElezenM],
            MaterialRaces       = [HyurM, HyurF],
            MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM, [HyurF.RaceCode] = HyurF, [ElezenM.RaceCode] = HyurM },
            DummyBases          = new Dictionary<string, VanillaModelInfo> { [ElezenM.RaceCode] = baseModel },
            DummyBasePaths      = new Dictionary<string, string> { [ElezenM.RaceCode] = ElezenTop },
            Effect              = effect,
        };
        var items = new List<ItemBuildRequest>
        {
            // First, so the file it is missing is the one the top's effect needs too.
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(CapeItem),
                Models              = [],
                Materials           = [],
                ModelMaterialSlots  = [],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
                Effect              = new ItemEffectBuild
                {
                    Number = 1, GamePath = "chara/equipment/e6003/vfx/eff/ve0001.avfx", SourcePath = glow, Label = "Glow",
                    Files  = new Dictionary<string, string> { [EffectTex] = Path.Combine(sources, "gone_t.atex") },
                },
            },
            Top(new ItemEffectBuild { Number = 1, GamePath = EffectPath, SourcePath = glow, Files = effectFiles, Label = "Glow" }),
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(VestItem),
                Models              = [],
                Materials           = [vestMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
            },
            new()
            {
                Option              = gonePlace,
                Subject             = new GearSubject(GlovesItem),
                Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, SourcePath = gloves, Option = gonePlace }],
                Materials           = [glovesMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            },
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(RobeItem),
                Models              = [],
                Materials           = [robeA, robeB, robeC],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }, new() { MaterialIndex = 1 }, new() { MaterialIndex = 2 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
            },
            new()
            {
                Option              = PackPlace.Default,
                Subject             = new GearSubject(BootsItem),
                Models              = [new() { Race = HyurM.Race, Gender = HyurM.Gender, UseVariants = true, VariantGroup = CutGroup, VariantPaths = [longCut, shortCut], Option = PackPlace.Default }],
                Materials           = [bootsMaterial],
                ModelMaterialSlots  = [new() { MaterialIndex = 0 }],
                NativeRaces         = [HyurM],
                MaterialRaces       = [HyurM],
                MaterialRaceByModel = new Dictionary<string, RaceGender> { [HyurM.RaceCode] = HyurM },
            },
            new()
            {
                Option              = PackPlace.Of(ColourGroup, ColourRed),
                Subject             = new AnimationSubject(DanceTarget),
                Models              = [],
                Materials           = [],
                ModelMaterialSlots  = [],
                NativeRaces         = [],
                MaterialRaces       = [],
                MaterialRaceByModel = new Dictionary<string, RaceGender>(),
                AnimationFiles      =
                [
                    new(dancePap, "chara/human/c0101/animation/a0001/bt_common/emote/test_dance.pap", ["0101"]),
                    new(Path.Combine(sources, "gone.pap"), "chara/human/c0201/animation/a0001/bt_common/emote/test_dance.pap", ["0201"]),
                ],
            },
        };
        var groups = new List<PackGroup>
        {
            new()
            {
                Id = ColourGroup, Name = "Colour",
                Options = [new() { Id = ColourRed, Name = "Red", Key = "red" }, new() { Id = ColourBlue, Name = "Blue", Key = "blue" }],
            },
            new()
            {
                Id = CutGroup, Name = "Cut",
                Options = [new() { Id = CutLong, Name = "Long", Key = "long" }, new() { Id = CutShort, Name = "Short", Key = "short" }],
            },
        };

        var modRoot = Path.Combine(root, "Mods");
        Directory.CreateDirectory(modRoot);
        var build = await new BuildJob(new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Build Files",
            DisplayName     = "Build Files",
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            CacheDirectory  = Path.Combine(root, "Cache"),
            Meta            = new ModMetaInfo(),
            Items           = items,
            Groups          = groups.Select(g => g.Clone()).ToList(),
        }).Task;
        Require(build.FatalError == null && build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).All(e => $"{e.Label} {e.Detail}".Contains("gone", StringComparison.Ordinal)),
            $"parity: the pack is built, only what is made from missing files failing ({build.FatalError}{string.Join("; ", build.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        return (items, groups, Path.Combine(modRoot, "Build Files"));
    }

    private static TextureSlot Slot(MaterialSetup material, TextureType type) => material.Textures.First(t => t.Type == type);
}
