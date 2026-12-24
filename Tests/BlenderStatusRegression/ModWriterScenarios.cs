using System.Reflection;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The Mod Browser's writer, builder and folder watcher, which log through Dalamud's log: a replacement
/// whose game path leads outside the mod folder, two options whose folders come out the same, a
/// meta.json merge that fails after the files were written, a build names the mod as typed, and a
/// stopped folder watcher is noticed and started again. Each runs against a temp mod.
/// </summary>
internal static class ModWriterScenarios
{
    private const string GroupId = "8d0c4b52-31a5-4a52-8f8e-2a7d1e0f0001";
    private const string UpperId = "8d0c4b52-31a5-4a52-8f8e-2a7d1e0f0002";
    private const string LowerId = "8d0c4b52-31a5-4a52-8f8e-2a7d1e0f0003";
    private const string Model   = "chara/equipment/e0001/model/c0101e0001_top.mdl";

    public static async Task RunAsync()
    {
        EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-mod-writer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await AnUnsafeReplacementPathFailsOnItsOwn(root);         // writers-5
            await OptionsWhoseFoldersCollideGetPlacesOfTheirOwn(root);  // writers-4
            await AFailedMergeStillRecordsTheWrittenFiles(root);        // writers-6
            await ABuildNamesTheModAsTyped(root);                       // writers-7
            await BuildAgainReplacesOnlyItsOwnBuild(root);
            await ASwitchedOffVanillaModelLosesItsEqdpBits(root);
            await ABuiltModelsPartTagsBecomeAToggleGroup(root);
            await ABuildFollowsThePartsSetup(root);
            await MeshesOfOneMaterialCanBePointedApart(root);
            await FittedMaterialsWireTheirDiffuse(root);
            await ItemsShareTheirSameTextures(root);
            await AStashHairGetsItsRigsSkeleton(root);
            await BuildTexFormatScenarios.RunAsync(root);
            await TextureConversionScenarios.RunAsync(root);
            AStoppedWatcherIsNoticed(root);                            // glue-6
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A replacement whose game path leads outside the mod folder fails on its own; the rest of the update is still written.</summary>
    private static async Task AnUnsafeReplacementPathFailsOnItsOwn(string root)
    {
        root = Path.Combine(root, "unsafe-path");
        var mod = Path.Combine(root, "Mods", "Writer Mod");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"] = Guid.NewGuid(),
            ["Name"] = "Writer Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject() },
        }.ToJsonString());
        var source = Path.Combine(root, "top.mdl");
        File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4 });

        const string good = "chara/equipment/e0001/model/c0101e0001_top.mdl";
        const string bad  = "chara/../../../escape.mdl";
        var request = new WriteRequest
        {
            ModPath         = mod,
            ModFolderName   = "Writer Mod",
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            PluginDirectory = root,
            Replacements    =
            {
                new ResourceReplacement { GamePath = bad,  SourcePath = source, IsNew = true },
                new ResourceReplacement { GamePath = good, SourcePath = source, IsNew = true },
            },
        };

        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null, "an unsafe replacement path does not stop the whole update");
        Require(report.Entries.Any(e => e.Outcome == WriteOutcome.Failed && e.GamePath == bad),
            "the replacement with the unsafe path is reported as failed");
        Require(File.Exists(Path.Combine(mod, "chara", "equipment", "e0001", "model", "c0101e0001_top.mdl")),
            "the other replacement is still written");
        Require(!File.Exists(Path.Combine(root, "escape.mdl")) && !File.Exists(Path.Combine(Path.GetDirectoryName(root)!, "escape.mdl")),
            "nothing is written outside the mod folder");
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        Require(meta["DefaultData"]?["Files"]?[good] != null && meta["DefaultData"]?["Files"]?[bad] == null,
            "meta.json points at the written file only");
    }

    private static async Task OptionsWhoseFoldersCollideGetPlacesOfTheirOwn(string root)
    {
        var mod = Path.Combine(root, "Mods", "Collide");
        Directory.CreateDirectory(mod);
        WriteMeta(mod, new JsonArray
        {
            new JsonObject
            {
                ["Id"] = GroupId, ["Name"] = "Look", ["Type"] = "Single", ["DefaultSettings"] = 0,
                ["Options"] = new JsonArray
                {
                    new JsonObject { ["Id"] = UpperId, ["Name"] = "Red", ["Files"] = new JsonObject() },
                    new JsonObject { ["Id"] = LowerId, ["Name"] = "red", ["Files"] = new JsonObject() },
                },
            },
        });
        var upper = Source(root, "upper.mdl", 1);
        var lower = Source(root, "lower.mdl", 2);
        var upperRef = new OptionRef(GroupId, UpperId).Serialize();
        var lowerRef = new OptionRef(GroupId, LowerId).Serialize();

        for (int run = 1; run <= 2; run++)
        {
            var report = await Update(mod, "Collide",
                new ResourceReplacement { GamePath = Model, Option = upperRef, SourcePath = upper, IsNew = true },
                new ResourceReplacement { GamePath = Model, Option = lowerRef, SourcePath = lower, IsNew = true });
            Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed),
                $"update {run}: two options whose folders differ only in case both write ({string.Join("; ", report.Entries.Select(e => $"{e.Outcome} {e.Detail}"))})");
        }

        var meta = PenumbraModMeta.Load(mod);
        bool both = meta.TryGetFile(OptionRef.Parse(upperRef), Model, out var upperRel) & meta.TryGetFile(OptionRef.Parse(lowerRef), Model, out var lowerRel);
        Require(both && !PathNormalizer.SameRel(upperRel, lowerRel), "each option points at a file of its own");
        Require(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, upperRel))[0] == 1 && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, lowerRel))[0] == 2,
            "and each file holds that option's model");
    }

    private static async Task AFailedMergeStillRecordsTheWrittenFiles(string root)
    {
        var mod = Path.Combine(root, "Mods", "Locked Meta");
        Directory.CreateDirectory(mod);
        WriteMeta(mod, new JsonArray());
        var good = File.ReadAllText(Path.Combine(mod, "meta.json"));
        var source = Source(root, "top.mdl", 7);
        var replacement = new ResourceReplacement { GamePath = Model, SourcePath = source, IsNew = true };

        // meta.json can't be read once the files are written (the request's copy was taken before).
        var request = Request(mod, "Locked Meta", replacement);
        File.WriteAllText(Path.Combine(mod, "meta.json"), "{ not json");
        var failed = await new WriteJob(request).Task;
        var natural = Path.Combine(mod, "chara", "equipment", "e0001", "model", "c0101e0001_top.mdl");
        Require(failed.FatalError != null && File.Exists(natural), "the merge fails after the file was written");
        var ledger = StudioProjectStore.LoadLedger(mod);
        var entry = ledger?.Files.SingleOrDefault(f => f.GamePath == Model);
        Require(entry is { EntryNotPointed: true } && PathNormalizer.SameRel(entry.RelPath, @"chara\equipment\e0001\model\c0101e0001_top.mdl"),
            "the ledger still records the written file, as not pointed at yet");

        File.WriteAllText(Path.Combine(mod, "meta.json"), good);
        var report = await Update(mod, "Locked Meta", replacement);
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed),
            "the next update goes through without taking the file for someone else's");
        var meta = PenumbraModMeta.Load(mod);
        Require(meta.TryGetFile(OptionRef.Default, Model, out var rel) && PathNormalizer.SameRel(rel, entry!.RelPath),
            "and points meta.json at the file written before, in its natural place");
        Require(StudioProjectStore.LoadLedger(mod)?.Files.Single(f => f.GamePath == Model).EntryNotPointed == false,
            "the ledger then has it as pointed");
        Require(!Directory.Exists(Path.Combine(mod, "instant_edit")), "no second copy was written beside it");
    }

    private static async Task ABuildNamesTheModAsTyped(string root)
    {
        var modRoot = Path.Combine(root, "BuildRoot");
        Directory.CreateDirectory(modRoot);
        const string typed = "Top: Red/Blue";
        var request = new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = InstantEdit.Studio.Models.PortSession.SanitizeFolderName(typed),
            DisplayName     = typed,
            PluginDirectory = root,
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>(),
        };
        var report = await new BuildJob(request).Task;
        var meta = Path.Combine(modRoot, "Top_ Red_Blue", "meta.json");
        Require(report.FatalError == null && File.Exists(meta), $"the build makes the mod's folder from the safe name ({report.FatalError})");
        Require((string?)JsonNode.Parse(File.ReadAllText(meta))?["Name"] == typed, "and names the mod as typed in meta.json");
    }

    /// <summary>
    /// "Build again" puts the new build in the place of the one before, with nothing left beside it. A mod changed since, one
    /// in use, and a cancelled build leave the mod as it is.
    /// </summary>
    private static async Task BuildAgainReplacesOnlyItsOwnBuild(string root)
    {
        var modRoot = Path.Combine(root, "BuildAgain");
        Directory.CreateDirectory(modRoot);
        var folder = Path.Combine(modRoot, "Ring Mod");
        var meta = Path.Combine(folder, "meta.json");
        BuildRequest Request(string description, BuiltModFolder? replaces) => new()
        {
            ModRoot         = modRoot,
            ModName         = "Ring Mod",
            DisplayName     = "Ring Mod",
            PluginDirectory = root,
            Meta            = new ModMetaInfo { Description = description },
            Items           = new List<ItemBuildRequest>(),
            Replaces        = replaces,
        };
        string? Description() => (string?)JsonNode.Parse(File.ReadAllText(meta))?["Description"];
        bool Alone() => Directory.GetDirectories(modRoot).Length == 1;

        await new BuildJob(Request("first", null)).Task;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        var old = Path.Combine(folder, "files", "old.tex");
        File.WriteAllBytes(old, [1, 2, 3]);
        var built = BuiltModFolder.Of(folder)!;
        Require(built.Unchanged, "build again: a mod reads as unchanged right after its build");
        Require((await new BuildJob(Request("again", null)).Task).FatalError != null && Description() == "first", "build again: a plain build still never writes into it");

        var report = await new BuildJob(Request("second", built)).Task;
        Require(report is { FatalError: null, Replaced: true } && report.ModPath == folder && Description() == "second" && !File.Exists(old) && Alone(),
            $"build again: the new build takes the place of the old one, with nothing left beside it ({report.FatalError})");
        Require(!built.Unchanged, "build again: what was known of the old one no longer fits");

        built = BuiltModFolder.Of(folder)!;
        var job = new BuildJob(Request("cancelled", built));
        job.Cancel();
        report = await job.Task;
        Require(report.Cancelled ? Description() == "second" && built.Unchanged && Alone() : Description() == "cancelled",
            "build again: a cancelled build leaves the mod as it was");

        built = BuiltModFolder.Of(folder)!;
        var before = Description();
        using (File.Open(meta, FileMode.Open, FileAccess.Read, FileShare.Read))
            report = await new BuildJob(Request("held", built)).Task;
        Require(report is { FatalError: not null, Replaced: false } && Description() == before && built.Unchanged && Alone(),
            $"build again: a mod in use stays as it is ({report.FatalError})");

        File.WriteAllBytes(Path.Combine(folder, "added.tex"), [4]);
        Require(!built.Unchanged, "build again: a file added since is a change, though meta.json is the same");
        report = await new BuildJob(Request("third", built)).Task;
        Require(report is { FatalError: not null, Replaced: false } && Description() == before && File.Exists(Path.Combine(folder, "added.tex")) && Alone(),
            $"build again: a mod changed since is never replaced ({report.FatalError})");
    }

    /// <summary>
    /// A gear race whose own vanilla model is switched off (Miqo'te female) gets an Eqdp entry with the
    /// slot's bits cleared, so it falls back to the port's model; the other slots' bits are not its to write.
    /// </summary>
    private static async Task ASwitchedOffVanillaModelLosesItsEqdpBits(string root)
    {
        var miqoF = new RaceGender(PlayerRace.Miqote, PlayerGender.Female);
        var midF  = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var mask  = EqdpInfo.Mask(EquipSlot.Body);
        var modRoot = Path.Combine(root, "VanillaOff");
        Directory.CreateDirectory(modRoot);
        var request = new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Vanilla Off",
            DisplayName     = "Vanilla Off",
            PluginDirectory = root,
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject            = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }),
                    Models             = new List<RaceModelEntry>(),
                    Materials          = new List<MaterialSetup>(),
                    ModelMaterialSlots = new List<ModelMaterialSlot>(),
                    NativeRaces        = new HashSet<RaceGender> { midF, miqoF },
                    VanillaModelsOff   = new[] { miqoF },
                    VanillaEqdp        = new Dictionary<string, ushort> { [miqoF.RaceCode] = (ushort)(mask | 0x3), [midF.RaceCode] = mask },
                },
            },
        };
        var report = await new BuildJob(request).Task;
        Require(report.FatalError == null, $"a build with a vanilla model switched off runs ({report.FatalError})");
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(modRoot, "Vanilla Off", "meta.json")))!;
        var eqdp = (meta["DefaultData"]?["Manipulations"] as JsonArray ?? new JsonArray())
            .Where(m => (string?)m?["Type"] == "Eqdp").Select(m => m!["Manipulation"]!).ToList();
        Require(eqdp.Count == 1 && (string?)eqdp[0]["Race"] == "Miqote" && (string?)eqdp[0]["Gender"] == "Female"
                && (int?)eqdp[0]["Entry"] == 0 && (int?)eqdp[0]["SetId"] == 6000 && (string?)eqdp[0]["Slot"] == "Body",
            $"one Eqdp entry clears Miqo'te female's body bits, and nothing else is written ({eqdp.Count} entries)");
    }

    /// <summary>A body model the build copies, its parts tagged atr_tv_a and atr_tv_b, gets an IMC group with both parts in it.</summary>
    private static async Task ABuiltModelsPartTagsBecomeAToggleGroup(string root)
    {
        var midF = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var modRoot = Path.Combine(root, "PartToggles");
        Directory.CreateDirectory(modRoot);
        var source = Path.Combine(root, "tagged_top.mdl");
        File.WriteAllBytes(source, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"], [
            new ModCheckFixtures.Mesh(0, new ModCheckFixtures.Submesh("atr_tv_a"), new ModCheckFixtures.Submesh("atr_tv_b", "atr_top")),
        ]));
        ModImcOverride Variant(byte variant) => new()
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        };
        var request = new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Part Toggles",
            DisplayName     = "Part Toggles",
            PluginDirectory = root,
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject            = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }),
                    Models             = new List<RaceModelEntry> { new() { Race = midF.Race, Gender = midF.Gender, SourcePath = source } },
                    Materials          = new List<MaterialSetup>(),
                    ModelMaterialSlots = new List<ModelMaterialSlot>(),
                    NativeRaces        = new HashSet<RaceGender> { midF },
                    ImcOverrides       = new List<ModImcOverride> { Variant(1), Variant(2) },
                },
            },
        };
        var report = await new BuildJob(request).Task;
        Require(report.FatalError == null, $"a build of a tagged model runs ({report.FatalError})");
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(modRoot, "Part Toggles", "meta.json")))!;
        var group = (meta["Groups"] as JsonArray)?.SingleOrDefault();
        Require((string?)group?["Type"] == "Imc" && (string?)group?["Name"] == "Top Parts" && (bool?)group?["OnlyAttributes"] == true,
            "the model's part tags make an IMC group, which changes only the mask when the item writes no materials");
        Require((group?["Options"] as JsonArray)?.Select(o => ((string?)o?["Name"], (int?)o?["AttributeMask"])).SequenceEqual(new (string?, int?)[] { ("A", 1), ("B", 2) }) == true
                && (int?)group?["DefaultSettings"] == 3,
            "with one option per tag, both on");
        Require(meta["DefaultData"]?["Manipulations"] == null, "and no variant overrides are written for an item without materials");
    }

    /// <summary>
    /// A tagged body model built with the user's Parts set-up: the group takes its names and the parts that start on;
    /// left out, the build writes no group and says nothing of it.
    /// </summary>
    private static async Task ABuildFollowsThePartsSetup(string root)
    {
        var midF = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var source = Path.Combine(root, "set_up_top.mdl");
        File.WriteAllBytes(source, ModCheckFixtures.Mdl(["/mt_c0201e6000_top_a.mtrl"], [
            new ModCheckFixtures.Mesh(0, new ModCheckFixtures.Submesh("atr_tv_a"), new ModCheckFixtures.Submesh("atr_tv_b", "atr_nv_c")),
        ]));
        ModImcOverride Variant(byte variant) => new()
        {
            Slot = EquipSlot.Body, SetId = 6000, Variant = variant, DecalId = 0, VfxId = 0, MaterialAnimationId = 0, AttributeMask = 0x3FF, SoundId = 0,
        };
        async Task<(BuildReport Report, JsonNode Meta)> Build(string name, PartToggleSetup parts)
        {
            var modRoot = Path.Combine(root, name);
            Directory.CreateDirectory(modRoot);
            var report = await new BuildJob(new BuildRequest
            {
                ModRoot         = modRoot,
                ModName         = name,
                DisplayName     = name,
                PluginDirectory = root,
                Meta            = new ModMetaInfo(),
                Items           = new List<ItemBuildRequest>
                {
                    new()
                    {
                        Subject            = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }),
                        Models             = new List<RaceModelEntry> { new() { Race = midF.Race, Gender = midF.Gender, SourcePath = source } },
                        Materials          = new List<MaterialSetup>(),
                        ModelMaterialSlots = new List<ModelMaterialSlot>(),
                        NativeRaces        = new HashSet<RaceGender> { midF },
                        ImcOverrides       = new List<ModImcOverride> { Variant(1), Variant(2) },
                        Parts              = parts,
                    },
                },
            }).Task;
            Require(report.FatalError == null, $"a build with a Parts set-up runs ({report.FatalError})");
            return (report, JsonNode.Parse(File.ReadAllText(Path.Combine(modRoot, name, "meta.json")))!);
        }

        var (_, meta) = await Build("Parts Set Up", new PartToggleSetup { Name = "Layers", Parts = { ["a"] = new PartSetup { Name = "Jacket", Off = true } } });
        var group = (meta["Groups"] as JsonArray)?.SingleOrDefault();
        Require((string?)group?["Type"] == "Imc" && (string?)group?["Name"] == "Layers" && (int?)group?["DefaultSettings"] == 2
                && (group?["Options"] as JsonArray)?.Select(o => ((string?)o?["Name"], (int?)o?["AttributeMask"])).SequenceEqual(new (string?, int?)[] { ("Jacket", 1), ("B", 2) }) == true,
            $"the group takes the set-up's names, and only the part left on starts on ({group?["Name"]}, {group?["DefaultSettings"]})");

        var (_, leftMeta) = await Build("Parts Left Out", new PartToggleSetup { LeftOut = true });
        Require(((leftMeta["Groups"] as JsonArray)?.Count ?? 0) == 0, "left out, the build writes no Parts group");
    }

    /// <summary>
    /// Materials fitted to a model, built for real: the one with the stash's diffuse is written in the
    /// diffuse texture mode, the one with only placeholders keeps the colour table, and each mesh points
    /// at the material fitted to its own.
    /// </summary>
    private static async Task FittedMaterialsWireTheirDiffuse(string root)
    {
        var midF = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var modRoot = Path.Combine(root, "Fitted");
        Directory.CreateDirectory(modRoot);
        var source = Path.Combine(root, "fitted_top.mdl");
        File.WriteAllBytes(source, ModCheckFixtures.Mdl(["/Top.mtrl", "/Gloves.mtrl"]));
        var diffuse = Path.Combine(root, "top_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8, new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 40, 40, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, diffuse);

        var subject = new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body });
        var none = new Dictionary<InstantEdit.Studio.Services.Stash.TexturePurpose, string>();
        var withDiffuse = new Dictionary<InstantEdit.Studio.Services.Stash.TexturePurpose, string> { [InstantEdit.Studio.Services.Stash.TexturePurpose.Diffuse] = diffuse };
        var fit = InstantEdit.Studio.Services.Stash.MaterialFit.Fit(ModelMaterialRewriter.ReadMeshMaterials(File.ReadAllBytes(source)),
            name => InstantEdit.Studio.Services.Stash.FoundTextures.Of(name == "/Top.mtrl" ? withDiffuse : none), subject, midF, otherPreset: null);
        Require(fit.Materials.Count == 2 && fit.WithDiffuse == 1, $"the model's two materials are fitted, one with a diffuse ({fit.Materials.Count}, {fit.WithDiffuse})");

        var request = new BuildRequest
        {
            ModRoot         = modRoot,
            ModName         = "Fitted",
            DisplayName     = "Fitted",
            PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
            Meta            = new ModMetaInfo(),
            Items           = new List<ItemBuildRequest>
            {
                new()
                {
                    Subject            = subject,
                    Models             = new List<RaceModelEntry> { new() { Race = midF.Race, Gender = midF.Gender, SourcePath = source } },
                    Materials          = fit.Materials.ToList(),
                    ModelMaterialSlots = Enumerable.Range(0, fit.Materials.Count).Select(i => new ModelMaterialSlot { MaterialIndex = i }).ToList(),
                    NativeRaces        = new HashSet<RaceGender> { midF },
                },
            },
        };
        var report = await new BuildJob(request).Task;
        Require(report.FatalError == null && report.Failed == 0,
            $"a build of fitted materials runs ({report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");

        var mod = Path.Combine(modRoot, "Fitted");
        uint? TextureMode(string material)
        {
            var file = Directory.EnumerateFiles(mod, material + ".mtrl", SearchOption.AllDirectories).SingleOrDefault();
            return file == null ? null : MtrlReader.Read(File.ReadAllBytes(file)).ShaderKeys.FirstOrDefault(k => k.Id == 0xB616DC5A)?.Value;
        }
        Require(TextureMode("mt_c0201e6000_top_a") == 0x600EF9DF, "the material with the stash's diffuse is written in the diffuse texture mode");
        var placeholders = TextureMode("mt_c0201e6000_top_b");
        Require(Directory.EnumerateFiles(mod, "mt_c0201e6000_top_b.mtrl", SearchOption.AllDirectories).Any() && placeholders != 0x600EF9DF,
            $"the one with only placeholders is written too, and keeps the colour table ({placeholders?.ToString("X8") ?? "the preset's default"})");
        var normals = new[] { "mt_c0201e6000_top_a", "mt_c0201e6000_top_b" }
            .Select(m => MtrlReader.Read(File.ReadAllBytes(Directory.EnumerateFiles(mod, m + ".mtrl", SearchOption.AllDirectories).Single()))
                                   .TextureOffsets.Select(t => t.Path).Single(p => p.EndsWith("_normal.tex", StringComparison.Ordinal)))
            .ToList();
        var fittedMeta = PenumbraModMeta.Load(mod);
        string? RelOf(string gamePath) => fittedMeta.TryGetFile(OptionRef.Default, gamePath, out var rel) ? rel.Replace('\\', '/') : null;
        Require(normals.Distinct().Count() == 2 && normals.Select(RelOf).Distinct().Count() == 1 && normals.All(n => RelOf(n) != null)
                && Directory.EnumerateFiles(mod, "*_normal.tex", SearchOption.AllDirectories).Count() == 1,
            $"each material keeps its own normal path, both pointed at the one flat normal written ({string.Join(", ", normals)})");
        var placeholderPaths = MtrlReader.Read(File.ReadAllBytes(Directory.EnumerateFiles(mod, "mt_c0201e6000_top_b.mtrl", SearchOption.AllDirectories).Single()))
                                         .TextureOffsets.Select(t => t.Path).Where(p => !p.EndsWith("_normal.tex", StringComparison.Ordinal)).ToList();
        Require(placeholderPaths.Count >= 2 && placeholderPaths.Distinct().Count() == placeholderPaths.Count && placeholderPaths.All(p => RelOf(p) != null),
            $"the mask and index keep a path each, so either can be replaced alone ({string.Join(", ", placeholderPaths)})");
        // Compressed, so a colour may come back a step or two off.
        bool Holds(string gamePath, params byte[] bgra)
            => InstantEdit.Services.Previews.TextureDecoder.Decode(File.ReadAllBytes(Path.Combine(mod, RelOf(gamePath)!))).Bgra
                .Take(4).Zip(bgra).All(pair => Math.Abs(pair.First - pair.Second) <= 3);
        Require(Holds(normals[1], 255, 128, 128, 255)
                && Holds(placeholderPaths.Single(p => p.EndsWith("_mask.tex", StringComparison.Ordinal)), 255, 153, 255, 255)
                && Holds(placeholderPaths.Single(p => p.EndsWith("_id.tex", StringComparison.Ordinal)), 255, 255, 255, 255)
                && Directory.EnumerateFiles(mod, "*.tex", SearchOption.AllDirectories).Count() == 4,
            "every empty slot gets its role's placeholder (a flat normal, a cloth mask and a white index), each written once and shared");

        var model = File.ReadAllBytes(Directory.EnumerateFiles(mod, "*.mdl", SearchOption.AllDirectories).Single());
        Require(ModelMaterialRewriter.ReadMeshMaterialsStrict(model).SequenceEqual(new[] { "/mt_c0201e6000_top_a.mtrl", "/mt_c0201e6000_top_b.mtrl" }),
            "each mesh points at the material fitted to its own");
    }

    /// <summary>
    /// A hair saved from Blender to the stash with its own rig, built for two races: once meta.json maps the models,
    /// each race's model gets its skeleton from the rig (made on another race, so told it is for this one), and its
    /// hair EST entry is the custom skeleton's in place of the item's. A rig the stash can't read fails its line;
    /// a hair from outside the stash has no rig to build.
    /// </summary>
    private static async Task AStashHairGetsItsRigsSkeleton(string root)
    {
        root = Path.Combine(root, "hair-rig");
        var stashFolder = Path.Combine(root, "Stash", "Hair Mod");
        Directory.CreateDirectory(Path.Combine(stashFolder, "Blender"));
        var source = Path.Combine(stashFolder, "Blender", "Hair.mdl");
        File.WriteAllBytes(source, ModCheckFixtures.Mdl(["/Hair.mtrl"]));
        const string Rig = """
            { "race": "c0801", "bones": [
                { "name": "j_ex_hair_01_a", "parent": "j_kao", "model": [0, 1.6, 0, 0, 0, 0, 1, 1, 1, 1] },
                { "name": "j_ex_hair_01_b", "parent": "j_ex_hair_01_a", "model": [0, 1.5, 0, 0, 0, 0, 1, 1, 1, 1] } ],
              "chains": [ { "kind": "back", "bones": ["j_ex_hair_01_a", "j_ex_hair_01_b"], "tip": [0, 1.44, 0] } ] }
            """;
        void Sidecar(string rig) => File.WriteAllText(Path.Combine(stashFolder, InstantEdit.Studio.Services.Stash.BlenderExports.FileName),
            $$"""{ "schema": "instant-edit.blender-exports", "version": 1, "models": [ { "file": "Blender/Hair.mdl", "sources": [], "hairSkeleton": {{rig}} } ] }""");

        var midF  = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var highF = new RaceGender(PlayerRace.Highlander, PlayerGender.Female);
        const ushort HairId = 5, VanillaSkeleton = 1;
        const int CustomSkeleton = 1234;
        var calls = new List<(string Race, string Folder, string Directory, string Model, bool MetaThere)>();
        var estStore = new InstantEdit.Services.EstEntryStore(Path.Combine(root, "config"));
        (int?, IReadOnlyList<string>) Build(InstantEdit.Services.Skeletons.HairSkeletonRequest rig, string modFolder, string modDirectory, string model)
        {
            calls.Add((rig.Race!, modFolder, modDirectory, model, File.Exists(Path.Combine(modFolder, "meta.json"))));
            var warnings = InstantEdit.Services.PenumbraMods.EstEntryService.UpdateEstEntriesForRegression(modFolder, modDirectory, model,
                [new InstantEdit.Services.EstEntryRequest { Slot = "Hair", Entry = CustomSkeleton, Race = rig.Race }], estStore);
            return (CustomSkeleton, warnings);
        }

        async Task<(BuildReport Report, string Mod)> BuildHair(string name, string model)
        {
            var subject = new FeatureSubject(SubjectKind.Hair, midF, HairId);
            var request = new BuildRequest
            {
                ModRoot         = root,
                ModName         = name,
                DisplayName     = name,
                PluginDirectory = Path.Combine(AppContext.BaseDirectory, "Studio"),
                Meta            = new ModMetaInfo(),
                HairSkeletons   = Build,
                Items           = new List<ItemBuildRequest>
                {
                    new()
                    {
                        Subject      = subject,
                        Models       = new List<RaceModelEntry>
                        {
                            new() { Race = midF.Race, Gender = midF.Gender, SourcePath = model },
                            new() { Race = highF.Race, Gender = highF.Gender, SourcePath = model },
                        },
                        Materials          = new List<MaterialSetup>(),
                        ModelMaterialSlots = new List<ModelMaterialSlot>(),
                        NativeRaces  = new HashSet<RaceGender> { midF, highF },
                        EstOverrides = new List<ModEstOverride>
                        {
                            new() { RaceGender = midF, SetId = HairId, SkeletonId = VanillaSkeleton },
                            new() { RaceGender = highF, SetId = HairId, SkeletonId = VanillaSkeleton },
                        },
                    },
                },
            };
            var report = await new BuildJob(request).Task;
            return (report, Path.Combine(root, name));
        }

        static List<(string Race, int Entry)> HairEst(string mod)
        {
            var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")));
            var containers = new[] { meta?["DefaultData"] }
                .Concat((meta?["Groups"] as JsonArray ?? new JsonArray()).SelectMany(g => g?["Options"] as JsonArray ?? new JsonArray()));
            return containers
                .SelectMany(c => c?["Manipulations"] as JsonArray ?? new JsonArray())
                .Where(m => (string?)m?["Type"] == "Est" && (string?)m?["Manipulation"]?["Slot"] == "Hair")
                .Select(m => (Race: (string)m!["Manipulation"]!["Race"]!, Entry: (int)m["Manipulation"]!["Entry"]!))
                .ToList();
        }

        Sidecar(Rig);
        var (built, mod) = await BuildHair("Rigged Hair", source);
        Require(built.FatalError == null && built.Failed == 0,
            $"a stash hair with its own rig builds ({built.FatalError}{string.Join("; ", built.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
        Require(calls.Select(c => c.Race).Order(StringComparer.Ordinal).SequenceEqual(new[] { $"c{midF.RaceCode}", $"c{highF.RaceCode}" })
                && calls.All(c => c.Folder == mod && c.Directory == "Rigged Hair" && c.MetaThere && File.Exists(Path.Combine(mod, c.Model)))
                && calls.Select(c => c.Model).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
            $"each race's model gets the rig, for its own race, once meta.json is written ({string.Join("; ", calls)})");
        var est = HairEst(mod);
        Require(est.Count == 2 && est.All(e => e.Entry == CustomSkeleton),
            $"each race's hair EST entry is the custom skeleton's, once ({string.Join(", ", est)})");

        calls.Clear();
        Sidecar("""{ "race": "c0801", "bones": [] }""");
        var (bad, _) = await BuildHair("Bad Rig Hair", source);
        Require(calls.Count == 0 && bad.Failed >= 2, "a rig the stash can't read builds no skeleton and fails for each race");

        var loose = Path.Combine(root, "Hair.mdl");
        File.Copy(source, loose);
        Sidecar(Rig);
        var (plain, plainMod) = await BuildHair("Loose Hair", loose);
        var plainEst = HairEst(plainMod);
        Require(plain.Failed == 0 && calls.Count == 0 && plainEst.Count == 2 && plainEst.All(e => e.Entry == VanillaSkeleton),
            $"a hair from outside the stash keeps the item's skeleton ({string.Join(", ", plainEst)})");
    }

    /// <summary>
    /// The same image on two items' materials is written once, and the second material's own path is pointed at it; two
    /// items in different options each keep their own, since either option can be off.
    /// </summary>
    private static async Task ItemsShareTheirSameTextures(string root)
    {
        var midF = new RaceGender(PlayerRace.Midlander, PlayerGender.Female);
        var diffuse = Path.Combine(root, "shared_d.png");
        using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(8, 8, new SixLabors.ImageSharp.PixelFormats.Rgba32(40, 200, 40, 255)))
            SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, diffuse);

        ItemBuildRequest Item(EquipSlot slot, string name, string? place)
        {
            var subject = new GearSubject(new GameDataService.GameItem { RowId = (uint)slot, Name = name, ModelId = 6000, Slot = slot });
            var source = Path.Combine(root, $"shared_{name}.mdl");
            File.WriteAllBytes(source, ModCheckFixtures.Mdl(["/A.mtrl"]));
            var material = MaterialSetup.FromPreset(MaterialPresets.All.First(p => p.Name == "Gear with Diffuse"), subject.DefaultMaterialName(1, midF));
            material.Option = place;
            foreach (var tex in material.Textures)
            {
                tex.Option = place;
                if (tex.Type == TextureType.Diffuse) tex.SourcePath = diffuse; else tex.UseWhiteDummy = true;
            }
            return new()
            {
                Subject            = subject,
                Option             = place ?? PackPlace.Default,
                Models             = new List<RaceModelEntry> { new() { Race = midF.Race, Gender = midF.Gender, SourcePath = source, Option = place } },
                Materials          = new List<MaterialSetup> { material },
                ModelMaterialSlots = new List<ModelMaterialSlot> { new() { MaterialIndex = 0 } },
                NativeRaces        = new HashSet<RaceGender> { midF },
            };
        }

        async Task<(BuildReport Report, string Mod)> Build(string name, List<PackGroup> groups, params ItemBuildRequest[] items)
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
                Groups          = groups,
                Items           = items.ToList(),
            }).Task;
            Require(report.FatalError == null && report.Failed == 0,
                $"{name}: the build runs ({report.FatalError}{string.Join("; ", report.Entries.Where(e => e.Outcome == BuildOutcome.Failed).Select(e => $"{e.Label}: {e.Detail}"))})");
            return (report, Path.Combine(modRoot, name));
        }

        IEnumerable<string> TexturesOf(string mod, string material)
            => MtrlReader.Read(File.ReadAllBytes(Directory.EnumerateFiles(mod, material + ".mtrl", SearchOption.AllDirectories).Single()))
                         .TextureOffsets.Select(t => t.Path);
        string DiffuseOf(string mod, string material) => TexturesOf(mod, material).Single(p => p.EndsWith("_base.tex", StringComparison.Ordinal));

        var (_, shared) = await Build("Shared", new List<PackGroup>(), Item(EquipSlot.Body, "Top", null), Item(EquipSlot.Legs, "Legs", null));
        var top = DiffuseOf(shared, "mt_c0201e6000_top_a");
        var legs = DiffuseOf(shared, "mt_c0201e6000_dwn_a");
        var sharedMeta = PenumbraModMeta.Load(shared);
        Require(legs != top && sharedMeta.TryGetFile(OptionRef.Default, top, out var topRel) && sharedMeta.TryGetFile(OptionRef.Default, legs, out var legsRel)
                && PathNormalizer.SameRel(topRel, legsRel) && Directory.EnumerateFiles(shared, "*_base.tex", SearchOption.AllDirectories).Count() == 1,
            $"the legs' material keeps its own diffuse path, pointed at the top's file, written once ({top}, {legs})");
        Require(TexturesOf(shared, "mt_c0201e6000_top_a").Concat(TexturesOf(shared, "mt_c0201e6000_dwn_a")).All(p => sharedMeta.TryGetFile(OptionRef.Default, p, out _)),
            "every texture path the materials use, the same white dummies too, has its own file entry");

        var group = new PackGroup { Name = "Pick", Options = { new PackOption { Name = "One" }, new PackOption { Name = "Two" } } };
        var (_, apart) = await Build("Apart", new List<PackGroup> { group },
            Item(EquipSlot.Body, "Top", PackPlace.Of(group.Id, group.Options[0].Id)), Item(EquipSlot.Legs, "Legs", PackPlace.Of(group.Id, group.Options[1].Id)));
        Require(DiffuseOf(apart, "mt_c0201e6000_dwn_a") != DiffuseOf(apart, "mt_c0201e6000_top_a")
                && Directory.EnumerateFiles(apart, "*_base.tex", SearchOption.AllDirectories).Count() == 2,
            "items in two options of one group keep a diffuse each");
    }

    private static void AStoppedWatcherIsNoticed(string root)
    {
        var folder = Path.Combine(root, "watched");
        Directory.CreateDirectory(folder);
        using var watcher = new ModFolderWatcher();
        watcher.Watch(folder);
        Require(!watcher.Failed, "a folder that can be watched is watched");

        watcher.NoteError(new InternalBufferOverflowException());
        Require(!watcher.Failed && watcher.TakeChanges(TimeSpan.Zero, out var meta, out var files) && meta && files,
            "after a buffer overflow the watcher keeps running, and everything counts as changed");

        watcher.NoteError(new IOException("the network name is no longer available"));
        Require(watcher.Failed, "any other error means the watcher stopped: the caller looks on a timer instead");
        watcher.Watch(folder);
        Require(!watcher.Failed, "and starting it again clears that");

        watcher.Watch(Path.Combine(root, "missing"));
        Require(watcher.Failed, "a folder that can't be watched stays on the timer");
    }

    private static void WriteMeta(string mod, JsonArray groups)
        => File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4,
            ["Identifier"]  = Guid.NewGuid(),
            ["Name"]        = Path.GetFileName(mod),
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject() },
            ["Groups"]      = groups,
        }.ToJsonString());

    /// <summary>
    /// The mod editor points meshes, not material slots: two meshes on one slot given different
    /// materials come out with that slot split. A set-up saved by slot still writes as it did.
    /// </summary>
    private static async Task MeshesOfOneMaterialCanBePointedApart(string root)
    {
        var mod = Path.Combine(root, "Mods", "Meshes Apart");
        Directory.CreateDirectory(mod);
        WriteMeta(mod, new JsonArray());
        var source = Path.Combine(root, "two-mesh.mdl");
        File.WriteAllBytes(source, InstantEdit.TestSupport.TestModels.TwoMeshModel());

        var perMesh = new ResourceReplacement
        {
            GamePath = Model, SourcePath = source, IsNew = true,
            MaterialNames = new List<string> { string.Empty, "/mt_c0101e0001_top_b.mtrl" }, MaterialNamesPerMesh = true,
        };
        var report = await Update(mod, "Meshes Apart", perMesh);
        Require(report.FatalError == null && !report.Entries.Any(e => e.Outcome == WriteOutcome.Failed),
            $"a model with its meshes pointed apart writes ({string.Join("; ", report.Entries.Select(e => $"{e.Outcome} {e.Detail}"))})");
        var written = File.ReadAllBytes(Path.Combine(mod, "chara", "equipment", "e0001", "model", "c0101e0001_top.mdl"));
        Require(ModelMaterialRewriter.ReadMeshMaterialsStrict(written).SequenceEqual(new[] { "/old.mtrl", "/mt_c0101e0001_top_b.mtrl" })
                && ModelMaterialRewriter.ReadMaterialsStrict(written).Count == 2,
            "mesh 0 keeps its material and mesh 1 loads the new one, from a slot of its own");

        var bySlot = new ResourceReplacement
        {
            GamePath = Model, SourcePath = source, IsNew = true,
            MaterialNames = new List<string> { "/mt_c0101e0001_top_c.mtrl" },
        };
        await Update(mod, "Meshes Apart", bySlot);
        written = File.ReadAllBytes(Path.Combine(mod, "chara", "equipment", "e0001", "model", "c0101e0001_top.mdl"));
        Require(ModelMaterialRewriter.ReadMeshMaterialsStrict(written).SequenceEqual(new[] { "/mt_c0101e0001_top_c.mtrl", "/mt_c0101e0001_top_c.mtrl" })
                && ModelMaterialRewriter.ReadMaterialsStrict(written).Count == 1,
            "a set-up saved by slot still renames that slot for every mesh on it");
    }

    private static string Source(string root, string name, byte marker)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, new byte[] { marker, 2, 3, 4 });
        return path;
    }

    private static WriteRequest Request(string mod, string folderName, params ResourceReplacement[] replacements)
    {
        var request = new WriteRequest
        {
            ModPath         = mod,
            ModFolderName   = folderName,
            Meta            = PenumbraModMeta.Load(mod),
            PreviousLedger  = StudioProjectStore.LoadLedger(mod) ?? new WriteLedger(),
            Sidecar         = new StudioProject(),
            CreatedHere     = true,
            PluginDirectory = Path.GetDirectoryName(mod)!,
        };
        request.Replacements.AddRange(replacements.Select(r => r.Clone()));
        return request;
    }

    private static Task<WriteReport> Update(string mod, string folderName, params ResourceReplacement[] replacements)
        => new WriteJob(Request(mod, folderName, replacements)).Task;

    /// <summary>The writer logs through Dalamud's log; a quiet one stands in for it here.</summary>
    internal static void EnsureLog()
    {
        if (typeof(StudioServices).GetProperty(nameof(StudioServices.Log))!.GetValue(null) != null)
            return;
        StudioServices.Initialize(null!, DispatchProxy.Create<IPluginLog, QuietLog>(), null!, null!, null!, null!);
    }
}

/// <summary>An <see cref="IPluginLog"/> that drops everything.</summary>
public class QuietLog : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod?.ReturnType is { IsValueType: true } type && type != typeof(void) ? Activator.CreateInstance(type) : null;
}
