using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

internal static class VariantExportScenarios
{
    private const string GamePath = "chara/equipment/e0001/model/c0101e0001_top.mdl";

    public static void Run(string testRoot)
    {
        SelectedGroupKeepsIdentity(Path.Combine(testRoot, "SelectedGroupV4"));
        NewGroupUsesName(Path.Combine(testRoot, "NewGroupV4"));
        OptionTargetKeepsIdentity(Path.Combine(testRoot, "OptionTargetV4"));
        UnsupportedMetadataIsRejected(Path.Combine(testRoot, "UnsupportedMetadata"));
        AttributeGroupsAreGeneratedAndUpdated(Path.Combine(testRoot, "AttributeGroups"));
        AttributeGroupsWithoutACapture(testRoot);
        ExportReceiptsMatchOperation();
        VariantFileIsNeverTaken(Path.Combine(testRoot, "VariantFileTaken"));
        ImportsAreAlwaysBackedUp(Path.Combine(testRoot, "ImportHistory"));
        AVariantWithoutItsOptionLeavesNoModel(Path.Combine(testRoot, "VariantTakenBack"));
        BackupsFollowARenamedModFolder(Path.Combine(testRoot, "BackupsRenamed"));
        FirstVanillaExportsIgnoreBackups();
    }

    /// <summary>An import over a model the mod has is backed up without being asked, and goes in the history; a new file does neither.</summary>
    private static void ImportsAreAlwaysBackedUp(string root)
    {
        // The mod's folder sits in a folder standing in for Penumbra's, named after the mod's directory.
        var mod = Path.Combine(Path.GetFullPath(root), "Ring Mod");
        Directory.CreateDirectory(Path.Combine(mod, "Files"));
        File.WriteAllText(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata("Ring Mod Display", "", "", "",
            new JsonObject { ["Files"] = new JsonObject { [GamePath] = "Files/ring.mdl" } }).ToJsonString());
        var target = Path.Combine(mod, "Files", "ring.mdl");
        var exported = Path.Combine(root, "export.mdl");
        File.WriteAllText(target, "old model");
        File.WriteAllText(exported, "new model");
        var store = new ModelBackupStore(Path.Combine(root, "Config"));
        var writer = new ModelFileWriter(store);
        var changed = new List<HistoryFile>();
        Require(writer.WriteModelToOriginalLocation(mod, target, exported, "Ring Mod", "Files/ring.mdl", changed: changed) is null,
            "model import: the export is written over the mod's model");
        var backups = store.List("Ring Mod", "Files/ring.mdl");
        Require(backups.Count == 1 && changed.Count == 1 &&
                File.ReadAllText(store.Resolve(backups[0].TargetId, backups[0].Name)) == "old model" &&
                File.ReadAllText(target) == "new model" &&
                changed[0] is { RelativePath: "Files/ring.mdl", ModDirectory: "Ring Mod" } file &&
                file.BeforeHash == TextureFiles.Hash("old model"u8) && file.AfterHash == TextureFiles.Hash("new model"u8) &&
                file.BackupTargetId == backups[0].TargetId && file.BackupName == backups[0].Name &&
                file.FullPath == target,
            "model import: with no backup asked for, the model it replaces gets one backup and one history file, old and new hashes");

        var history = new HistoryLog(null);
        var stableId = Guid.Parse("4b9e2c71-8a3d-4f60-b5e1-0c7d9a2f6e83");
        ModelFileWriter.AddToHistory(history, HistorySource.ModelImport, "Imported from Blender", changed, mod, GamePath, stableId,
            error => throw error);
        Require(history.Entries.Single() is { Source: HistorySource.ModelImport, Label: "Imported from Blender", ModName: "Ring Mod Display" } entry &&
                entry.Files.Single() is { GamePath: GamePath, ModName: "Ring Mod Display" } recorded && recorded.ModStableId == stableId,
            "model import: one entry, named after the mod, whose file carries the game path and mod id a restore needs");

        var created = Path.Combine(mod, "Files", "ring_b.mdl");
        var none = new List<HistoryFile>();
        Require(writer.WriteModelToOriginalLocation(mod, created, exported, "Ring Mod", "Files/ring_b.mdl", changed: none) is null &&
                File.Exists(created) && store.List("Ring Mod", "Files/ring_b.mdl").Count == 0 && none.Count == 0,
            "model import: an export that creates its file makes no backup and no history file");
        ModelFileWriter.AddToHistory(history, HistorySource.ModelImport, "Imported from Blender", none, mod, GamePath, stableId,
            error => throw error);
        Require(history.Entries.Count == 1, "model import: an export that replaced nothing adds no entry");

        File.WriteAllText(Path.Combine(mod, "meta.json"), "not json");
        ModelFileWriter.AddToHistory(history, HistorySource.ModelImport, "Imported from Blender", changed, mod, GamePath, stableId,
            error => throw error);
        Require(history.Entries.Count == 2 && history.Entries.Count(entry => entry.ModName == "Ring Mod") == 1,
            "model import: a meta.json that can't be read still adds the entry, named after the mod's folder");
    }

    /// <summary>A variant whose group can't be written takes its new model back, so the name is free for the next try.</summary>
    private static void AVariantWithoutItsOptionLeavesNoModel(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Files"));
        var groupId = Guid.NewGuid();
        var metaFile = Path.Combine(root, "meta.json");
        File.WriteAllText(metaFile, Metadata(Group(groupId, "Sizes")).ToJsonString());
        Require(ModOptionGroups.PrepareVariantGroup(root, GamePath, "Files/Large.mdl", "Large", "Sizes", out var prepared, null, $"group:{groupId:D}") is null,
            "variant save: the group is planned");
        var model = Path.Combine(root, "Files", "Large.mdl");
        File.WriteAllText(model, "new model");
        File.WriteAllText(metaFile, Metadata(Group(Guid.NewGuid(), "Other")).ToJsonString());   // the group went meanwhile
        Require(ModOptionGroups.CommitVariantGroup(prepared!) is not null, "variant save: the group that is gone isn't written");
        Require(ModelFileWriter.DeleteCreated(model) && !File.Exists(model), "variant save: the model it made goes again");

        File.WriteAllText(model, "new model");
        using (new FileStream(model, FileMode.Open, FileAccess.Read, FileShare.Read))
            Require(!ModelFileWriter.DeleteCreated(model) && File.Exists(model), "variant save: a model held open stays, and the export hears of it");
    }

    /// <summary>
    /// After Penumbra renamed the mod's folder an import still lists the backups under the old name, and new ones go under the new name:
    /// each name gets the other's, both ids belong to the import, and a name another mod has by then is left alone.
    /// </summary>
    private static void BackupsFollowARenamedModFolder(string root)
    {
        var mods = Path.Combine(Path.GetFullPath(root), "mods");
        var mod = Path.Combine(mods, "Ring Mod v2");
        Directory.CreateDirectory(Path.Combine(mod, "Files"));
        var option = Guid.NewGuid();
        File.WriteAllText(Path.Combine(mod, "meta.json"), Metadata(new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "Sizes", ["Type"] = "Single",
            ["Options"] = new JsonArray(new JsonObject { ["Id"] = option, ["Name"] = "Large", ["Files"] = new JsonObject { [GamePath] = "Files/large.mdl" } }),
        }).ToJsonString());
        var model = Path.Combine(mod, "Files", "ring.mdl");
        var store = new ModelBackupStore(Path.Combine(root, "Config"));
        File.WriteAllText(model, "before the rename");
        var older = store.Create(model, "Ring Mod", "Files/ring.mdl");
        store.WriteEstState(older, new JsonObject { ["kept"] = "older" });
        File.WriteAllText(model, "after the rename");
        var newer = store.Create(model, "Ring Mod v2", "Files/ring.mdl");

        var names = ModelBackupStore.NamesOf("Ring Mod", "Ring Mod v2", mod);
        Require(names.SequenceEqual(["Ring Mod", "Ring Mod v2"]) && ModelBackupStore.NamesOf("ring mod V2", "Ring Mod v2", mod).Count == 1,
            "model backups: a renamed mod folder has two names, another case of its own is one");
        store.Share(names, "Files/ring.mdl");
        string[] both = [Path.GetFileName(newer), Path.GetFileName(older)];
        var underOld = store.List("Ring Mod", "Files/ring.mdl");
        var underNew = store.List("Ring Mod v2", "Files/ring.mdl");
        Require(underOld.Select(backup => backup.Name).SequenceEqual(both) && underNew.Select(backup => backup.Name).SequenceEqual(both),
            $"model backups: both names list the backups from before and after the rename ({underOld.Count}, {underNew.Count})");
        Require(File.ReadAllText(store.Resolve(underOld[0].TargetId, underOld[0].Name)) == "after the rename" &&
                store.ReadEstState(store.Resolve(underNew[1].TargetId, underNew[1].Name))?["kept"]?.GetValue<string>() == "older",
            "model backups: a shared backup keeps its contents and what belongs to it");

        string? Named(string directory, string relative) => ModelBackupService.BackedUpModel(store, mod, ["Ring Mod", "Ring Mod v2"], "Files/ring.mdl", GamePath,
            store.Describe(directory, relative).Id);
        Require(Named("Ring Mod", "Files/ring.mdl") == "Files/ring.mdl" && Named("Ring Mod v2", "Files/ring.mdl") == "Files/ring.mdl" &&
                Named("Ring Mod", "Files/large.mdl") == "Files/large.mdl" && Named("Ring Mod v2", "Files/large.mdl") == "Files/large.mdl" &&
                Named("Band Mod", "Files/ring.mdl") is null && Named("Ring Mod v2", "Files/other.mdl") is null,
            "model backups: a backup of either name belongs to the import, one of another mod or model doesn't");

        Directory.CreateDirectory(Path.Combine(mods, "Ring Mod"));
        var now = ModelBackupStore.NamesOf("Ring Mod", "Ring Mod v2", mod);
        Require(now.SequenceEqual(["Ring Mod v2"]) && ModelBackupService.BackedUpModel(store, mod, now, "Files/ring.mdl", GamePath, store.Describe("Ring Mod", "Files/ring.mdl").Id) is null,
            "model backups: an old name another mod has by now isn't shared, and its backups are that mod's");

        Require(ModelBackupStore.IsWhole(older, TextureFiles.Hash("before the rename"u8)) && ModelBackupStore.IsWhole(older, "") &&
                !ModelBackupStore.IsWhole(older, TextureFiles.Hash("something else"u8)),
            "model backups: a backup is checked against its recorded hash, when there is one");
    }

    /// <summary>The add-on's old backup flag no longer refuses a game model's first export.</summary>
    private static void FirstVanillaExportsIgnoreBackups()
    {
        Require(ExportServer.FirstVanillaRefusal(new ExportServer.ExportRequest { NewModName = "Ring Mod", BackupExisting = true }) is null,
            "first vanilla export: a request still sending backupExisting is not refused for it");
        Require(ExportServer.FirstVanillaRefusal(new ExportServer.ExportRequest { NewModName = "Ring Mod", VariantName = "Blue" }) is
                { Success: false, Code: ResultCode.InvalidPendingExport } refusal && !refusal.Message.Contains("backup"),
            "first vanilla export: a variant is still refused, without mentioning backups");
    }

    private static void VariantFileIsNeverTaken(string root)
    {
        var file = Path.Combine(root, "Files", "Large.mdl");
        var groupId = Guid.NewGuid();
        var sizes = Group(groupId, "Sizes");
        var meta = Metadata(sizes);
        Require(!ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", "Sizes", null),
            "variant save: an existing Large.mdl no option maps is never written over by a save set up in Penumbra");
        Require(ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", null, null),
            "variant save: not set up in Penumbra, a Large.mdl no option maps is written over, so it can be saved again");
        var unrelated = new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "Other", ["Type"] = "Single",
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = Guid.NewGuid(), ["Name"] = "Large",
                ["Files"] = new JsonObject { ["chara/equipment/e0002/model/c0101e0002_top.mdl"] = "Files/Large.mdl" },
            }),
        };
        meta["Groups"]!.AsArray().Add(unrelated);
        Require(!ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", "Sizes", null) &&
                !ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", null, null),
            "variant save: Large.mdl mapped by an option named Large in another group is never written over");
        meta["Groups"]!.AsArray().Remove(unrelated);
        sizes["Options"]!.AsArray().Add(new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "Large", ["Files"] = new JsonObject { [GamePath] = "Files/Large.mdl" },
        });
        // As read from disk, where IDs are strings.
        meta = JsonNode.Parse(meta.ToJsonString())!.AsObject();
        Require(ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", "Sizes", null) &&
                ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Large", "", $"group:{groupId:D}"),
            "variant save: the same variant saved again into its own option writes over its file");
        Require(!ModOptionGroups.MayOverwriteVariantFile(meta, root, file, GamePath, "Small", "Sizes", null),
            "variant save: another variant name never takes that file");
    }

    private static JsonObject Metadata(params JsonObject[] groups) => new()
    {
        ["FileVersion"] = 4,
        ["Identifier"] = Guid.NewGuid(),
        ["LastWrite"] = DateTime.UtcNow.AddMinutes(-1),
        ["Name"] = "User mod",
        ["DefaultData"] = null,
        ["Groups"] = groups.Length == 0 ? null : new JsonArray(groups),
    };

    private static void NewGroupUsesName(string root)
    {
        Directory.CreateDirectory(root);
        var metaPath = Path.Combine(root, "meta.json");
        File.WriteAllText(metaPath, Metadata().ToJsonString());
        for (var option = 1; option <= 2; option++)
        {
            Require(ModOptionGroups.PrepareVariantGroup(root, GamePath, $"Files/new{option}.mdl",
                    $"New {option}", "New Group", out var prepared) is null &&
                    ModOptionGroups.CommitVariantGroup(prepared!) is null,
                "v4: New Group creates or reuses a compatible name");
        }
        var meta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var group = meta["Groups"]!.AsArray().Single()!;
        Require(group["Options"]!.AsArray().Count == 3 && group["DefaultSettings"]!.GetValue<int>() == 1,
            "v4: name-based reuse retains both new options and None, and keeps the default the first export set");
        Require(Guid.TryParse(group["Id"]!.GetValue<string>(), out _) &&
                group["Options"]!.AsArray().All(option => Guid.TryParse(option!["Id"]!.GetValue<string>(), out _)) &&
                DateTimeOffset.Parse(meta["LastWrite"]!.GetValue<string>()) > DateTimeOffset.UtcNow.AddMinutes(-1) &&
                !Directory.EnumerateFiles(root).Any(path => Path.GetFileName(path).StartsWith("group_", StringComparison.OrdinalIgnoreCase)),
            "v4: new groups and options receive GUIDs and update embedded metadata only");
    }

    private static JsonObject Group(Guid id, string name) => new()
    {
        ["Id"] = id,
        ["Name"] = name,
        ["Type"] = "Single",
        ["Description"] = "User description",
        ["Priority"] = 42,
        ["CustomMetadata"] = new JsonObject { ["Keep"] = true },
        ["Options"] = new JsonArray(new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "Original",
            ["Files"] = new JsonObject { [GamePath] = "Files/original.mdl" },
            ["FileSwaps"] = new JsonObject { ["a"] = "b" },
        }),
    };

    private static void SelectedGroupKeepsIdentity(string root)
    {
        Directory.CreateDirectory(root);
        var selectedId = Guid.NewGuid();
        var selected = Group(selectedId, "Renamed");
        var sibling = Group(Guid.NewGuid(), "Renamed");
        var oldName = Group(Guid.NewGuid(), "Cached Name");
        var metaPath = Path.Combine(root, "meta.json");
        selected["Page"] = 2;
        selected["Layout"] = new JsonArray("Hide", "DefaultClosed");
        selected["Condition"] = new JsonObject { ["Type"] = "True" };
        selected["Options"]![0]!["Layout"] = new JsonArray("Separator");
        selected["Options"]![0]!["Color"] = 4;
        var meta = Metadata(selected, sibling, oldName);
        meta["PageNames"] = new JsonObject { ["2"] = "Second" };
        File.WriteAllText(metaPath, meta.ToJsonString());
        var target = $"group:{selectedId:D}";
        var error = ModOptionGroups.PrepareVariantGroup(root, GamePath, "Files/new.mdl", "New",
            "Cached Name", out var prepared, targetId: target);
        Require(error is null && prepared is not null, "v4: renamed group resolves by selected identity");
        Require(ModOptionGroups.CommitVariantGroup(prepared!) is null, "v4: selected group commits");
        var writtenMeta = JsonNode.Parse(File.ReadAllText(metaPath))!;
        var written = writtenMeta["Groups"]![0]!;
        Require(written["Name"]!.GetValue<string>() == "Renamed" &&
                written["Description"]!.GetValue<string>() == "User description" &&
                written["Priority"]!.GetValue<int>() == 42 &&
                written["CustomMetadata"]!["Keep"]!.GetValue<bool>() &&
                written["Page"]!.GetValue<int>() == 2 &&
                written["Layout"]!.AsArray().Count == 2 &&
                written["Condition"]!["Type"]!.GetValue<string>() == "True" &&
                written["Options"]![0]!["Layout"]!.AsArray().Count == 1 &&
                written["Options"]![0]!["Color"]!.GetValue<int>() == 4 &&
                writtenMeta["PageNames"]!["2"]!.GetValue<string>() == "Second" &&
                written["Options"]!.AsArray().Count == 2 &&
                written["Options"]!.AsArray().All(option =>
                    !string.Equals(option?["Name"]?.GetValue<string>(), "None", StringComparison.OrdinalIgnoreCase)) &&
                written["Options"]![1]!["Files"]![GamePath]!.GetValue<string>() == "Files/new.mdl" &&
                written["DefaultSettings"] is null,
            "v4: optional and extension metadata survives adding the new option, and the group keeps its own default");
        Require(JsonNode.DeepEquals(writtenMeta["Groups"]![1], sibling) &&
                JsonNode.DeepEquals(writtenMeta["Groups"]![2], oldName) && writtenMeta["Groups"]!.AsArray().Count == 3,
            "v4: duplicate and cached names cannot redirect the selected write");

        foreach (var stale in new[] { "missing", "incompatible" })
        {
            if (stale == "incompatible")
            {
                written["Type"] = "Multi";
                File.WriteAllText(metaPath, writtenMeta.ToJsonString());
            }
            var before = Directory.GetFiles(root).ToDictionary(path => path, File.ReadAllText);
            var staleId = stale == "missing"
                ? $"group:{Guid.NewGuid():D}"
                : target;
            Require(ModOptionGroups.PrepareVariantGroup(root, GamePath, "Files/new.mdl", "New",
                    "Cached Name", out var rejected, targetId: staleId) is not null && rejected is null &&
                    before.All(pair => File.ReadAllText(pair.Key) == pair.Value),
                $"v4: {stale} group is rejected without filesystem changes");
        }
    }

    private static void OptionTargetKeepsIdentity(string root)
    {
        Directory.CreateDirectory(root);
        var groupId = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var selectedId = Guid.NewGuid();
        var group = Group(groupId, "Duplicate");
        group["Options"] = new JsonArray(
            new JsonObject { ["Id"] = firstId, ["Name"] = "Same", ["Files"] = new JsonObject { [GamePath] = "Files/first.mdl" } },
            new JsonObject { ["Id"] = selectedId, ["Name"] = "Same", ["Files"] = new JsonObject { [GamePath] = "Files/selected.mdl" } });
        var metaPath = Path.Combine(root, "meta.json");
        var meta = Metadata(group);
        File.WriteAllText(metaPath, meta.ToJsonString());
        var optionTarget = $"option:{groupId:D}:{selectedId:D}";
        var exposed = ModOptionGroups.ReadVariantTargetsForRegression(root, GamePath);
        Require(exposed.Single().Id == $"group:{groupId:D}" && exposed.Single().Options[1].Id == optionTarget,
            "v4: variant target responses expose GUID-only group and option IDs");

        group["Name"] = "Renamed";
        group["Options"] = new JsonArray(group["Options"]![1]!.DeepClone(), group["Options"]![0]!.DeepClone());
        File.WriteAllText(metaPath, meta.ToJsonString());
        Require(ModOptionGroups.ResolveVariantOptionPathForRegression(root, GamePath, optionTarget)?
                    .EndsWith(Path.Combine("Files", "selected.mdl"), StringComparison.OrdinalIgnoreCase) == true,
            "v4: option target survives group and option renaming/reordering with duplicate names");
        Require(ModOptionGroups.ResolveVariantOptionPathForRegression(root, GamePath,
                    $"option:{groupId:D}:{Guid.NewGuid():D}") is null,
            "v4: stale option GUIDs are rejected");
    }

    private static void UnsupportedMetadataIsRejected(string root)
    {
        foreach (var version in new[] { 3, 5 })
        {
            var folder = Path.Combine(root, $"v{version}");
            Directory.CreateDirectory(folder);
            var metaPath = Path.Combine(folder, "meta.json");
            File.WriteAllText(metaPath, new JsonObject { ["FileVersion"] = version, ["Groups"] = new JsonArray() }.ToJsonString());
            var before = File.ReadAllText(metaPath);
            var error = ModOptionGroups.PrepareVariantGroup(folder, GamePath, "Files/new.mdl", "New", "Group", out var prepared);
            Require(prepared is null && error?.Contains("Penumbra 1.7.1.0", StringComparison.Ordinal) == true &&
                    File.ReadAllText(metaPath) == before,
                $"v{version}: unsupported metadata fails actionably before mutation");
        }
    }

    private static void AttributeGroupsAreGeneratedAndUpdated(string root)
    {
        Directory.CreateDirectory(root);
        var metaPath = Path.Combine(root, "meta.json");
        var requestedName = "XIV Instant Edit c0101e0001_top Parts (IMC)";
        var userGroup = Group(Guid.NewGuid(), requestedName);
        userGroup["CustomMetadata"] = new JsonObject { ["Keep"] = "user" };
        var meta = Metadata(userGroup);
        var unrelatedDefaultManipulation = new JsonObject
        {
            ["Type"] = "Eqp",
            ["Manipulation"] = new JsonObject { ["SetId"] = 1, ["Slot"] = "Body", ["Entry"] = 7 },
        };
        meta["DefaultData"] = new JsonObject
        {
            ["Files"] = new JsonObject(),
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(unrelatedDefaultManipulation),
        };
        meta["CustomRootMetadata"] = new JsonObject { ["Keep"] = true };
        File.WriteAllText(metaPath, meta.ToJsonString());

        var path = "chara/equipment/e0001/model/c0101e0001_top.mdl";
        var masks = new Dictionary<string, int>
        {
            // These reproduce MDL-table-position masks from an older add-on.
            // The plugin must canonicalize them from the suffix instead.
            ["atr_tv_a"] = 16,
            ["atr_tv_c"] = 32,
            ["atr_tv_b"] = 8,
        };
        var tags = new[] { "atr_tv_a", "atr_tv_c", "atr_tv_b", "atrx_cape" };
        var sourceImc = new JsonArray(new JsonObject
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JsonObject
            {
                ["ObjectType"] = "Equipment",
                ["PrimaryId"] = 1,
                ["Variant"] = 1,
                ["EquipSlot"] = "Body",
                ["Entry"] = new JsonObject
                {
                    ["MaterialId"] = 3,
                    ["DecalId"] = 2,
                    ["VfxId"] = 5,
                    ["MaterialAnimationId"] = 4,
                    ["AttributeMask"] = 511,
                    ["SoundId"] = 2,
                },
            },
        });
        var beforeMissingImc = File.ReadAllText(metaPath);
        var missingImc = AttributeGroupService.WriteAttributeGroupsForRegression(root, path, tags, masks);
        Require(missingImc?.Contains("attribute_group_imc_unavailable", StringComparison.Ordinal) == true &&
                File.ReadAllText(metaPath) == beforeMissingImc,
            "attribute groups: a missing source IMC entry is rejected instead of guessing a material ID");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(root, path, tags, masks, sourceImc) is null,
            "attribute groups: standard and custom groups are generated together");

        var written = JsonNode.Parse(File.ReadAllText(metaPath))!.AsObject();
        var groups = written["Groups"]!.AsArray().OfType<JsonObject>().ToArray();
        var imc = groups.Single(group => group["Type"]?.GetValue<string>() == "Imc");
        var atr = groups.Single(group => group["Type"]?.GetValue<string>() == "Multi");
        Require(imc["Name"]!.GetValue<string>() == requestedName + " (2)" &&
                imc["AllVariants"]!.GetValue<bool>() && imc["OnlyAttributes"]!.GetValue<bool>() &&
                imc["Identifier"]!["PrimaryId"]!.GetValue<int>() == 1 &&
                imc["Identifier"]!["ObjectType"]!.GetValue<string>() == "Equipment" &&
                imc["Identifier"]!["EquipSlot"]!.GetValue<string>() == "Body" &&
                imc["Identifier"]!["BodySlot"]!.GetValue<string>() == "Unknown" &&
                imc["Options"]!.AsArray().Count == 3 &&
                imc["Options"]!.AsArray().Single(option => option!["Name"]!.GetValue<string>() == "A")!["AttributeMask"]!.GetValue<int>() == 1 &&
                imc["Options"]!.AsArray().Single(option => option!["Name"]!.GetValue<string>() == "B")!["AttributeMask"]!.GetValue<int>() == 2 &&
                imc["Options"]!.AsArray().Single(option => option!["Name"]!.GetValue<string>() == "C")!["AttributeMask"]!.GetValue<int>() == 4 &&
                imc["DefaultEntry"]!["MaterialId"]!.GetValue<int>() == 3 &&
                imc["DefaultEntry"]!["DecalId"]!.GetValue<int>() == 2 &&
                imc["DefaultEntry"]!["VfxId"]!.GetValue<int>() == 5 &&
                imc["DefaultEntry"]!["MaterialAnimationId"]!.GetValue<int>() == 4 &&
                imc["DefaultEntry"]!["AttributeMask"]!.GetValue<int>() == 0 &&
                imc["DefaultEntry"]!["SoundId"]!.GetValue<int>() == 2 &&
                imc["DefaultSettings"]!.GetValue<int>() == 7,
            "attribute groups: IMC identity, captured entry, flags, and canonical suffix masks are correct");
        var manipulation = atr["Options"]!.AsArray().Single()!["Manipulations"]!.AsArray().Single()!;
        var defaultManipulations = written["DefaultData"]!["Manipulations"]!.AsArray();
        var defaultAtr = defaultManipulations.OfType<JsonObject>().Single(item =>
            item["Type"]?.GetValue<string>() == "Atr");
        Require(atr["Options"]!.AsArray().Count == 1 &&
                manipulation["Type"]!.GetValue<string>() == "Atr" &&
                manipulation["Manipulation"]!["Entry"]!.GetValue<bool>() &&
                manipulation["Manipulation"]!["Attribute"]!.GetValue<string>() == "atrx_cape" &&
                manipulation["Manipulation"]!["Slot"]!.GetValue<string>() == "Body" &&
                manipulation["Manipulation"]!["Id"]!.GetValue<int>() == 1 &&
                manipulation["Manipulation"]!["GenderRaceCondition"]!.GetValue<int>() == 0 &&
                defaultManipulations.Count == 2 &&
                !defaultAtr["Manipulation"]!["Entry"]!.GetValue<bool>() &&
                defaultAtr["Manipulation"]!["Attribute"]!.GetValue<string>() == "atrx_cape" &&
                defaultAtr["Manipulation"]!["GenderRaceCondition"]!.GetValue<int>() == 0,
            "attribute groups: default data disables atrx while the user-facing option enables it");
        Require(written["CustomRootMetadata"]!["Keep"]!.GetValue<bool>() &&
                groups.Single(group => group["Type"]?.GetValue<string>() == "Single")["CustomMetadata"]!["Keep"]!.GetValue<string>() == "user",
            "attribute groups: unrelated metadata and user groups survive generation");

        var imcId = imc["Id"]!.GetValue<string>();
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    root,
                    path,
                    ["atr_tv_a", "atr_tv_b", "atrx_cape"],
                    new Dictionary<string, int> { ["atr_tv_a"] = 1, ["atr_tv_b"] = 8 },
                    sourceImc) is null,
            "attribute groups: rerunning updates managed groups");
        var rerun = JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]!.AsArray().OfType<JsonObject>().ToArray();
        Require(rerun.Count(group => group["Type"]?.GetValue<string>() is "Imc" or "Multi") == 2 &&
                rerun.Single(group => group["Type"]?.GetValue<string>() == "Imc")["Id"]!.GetValue<string>() == imcId &&
                rerun.Single(group => group["Type"]?.GetValue<string>() == "Imc")["Options"]!.AsArray().Count == 2 &&
                JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Manipulations"]!.AsArray()
                    .OfType<JsonObject>().Count(item => item["Type"]?.GetValue<string>() == "Atr") == 1,
            "attribute groups: managed group identity is stable across reruns");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    root,
                    path,
                    ["atr_tv_a"],
                    new Dictionary<string, int> { ["atr_tv_a"] = 1 },
                    sourceImc) is null &&
                JsonNode.Parse(File.ReadAllText(metaPath))!["Groups"]!.AsArray()
                    .OfType<JsonObject>().All(group => group["Type"]?.GetValue<string>() != "Multi") &&
                JsonNode.Parse(File.ReadAllText(metaPath))!["DefaultData"]!["Manipulations"]!.AsArray()
                    .OfType<JsonObject>().All(item => item["Type"]?.GetValue<string>() != "Atr"),
            "attribute groups: removed custom tags remove the managed ATR group and defaults");

        var conflictRoot = Path.Combine(root, "Conflict");
        Directory.CreateDirectory(conflictRoot);
        var conflictMetaPath = Path.Combine(conflictRoot, "meta.json");
        File.WriteAllText(conflictMetaPath, Metadata(UserAtrGroup("Body", 1)).ToJsonString());
        var before = File.ReadAllText(conflictMetaPath);
        var conflict = AttributeGroupService.WriteAttributeGroupsForRegression(
            conflictRoot, path, ["atrx_new"], new Dictionary<string, int>());
        Require(conflict?.Contains("conflict", StringComparison.OrdinalIgnoreCase) == true &&
                File.ReadAllText(conflictMetaPath) == before,
            "attribute groups: unmanaged exact-identity ATR conflicts are rejected without mutation");

        // Penumbra cannot load an IMC group for hair or faces (the game has no IMC
        // file for them), so part variants on them never ask for an IMC entry.
        const string hairPath = "chara/human/c0801/obj/hair/h0154/model/c0801h0154_hir.mdl";
        var hairRoot = Path.Combine(root, "Hair");
        Directory.CreateDirectory(hairRoot);
        File.WriteAllText(Path.Combine(hairRoot, "meta.json"), Metadata(new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "XIV Instant Edit c0801h0154_hir Parts (IMC)", ["Type"] = "Imc",
            ["Description"] = $"Managed by XIV Instant Edit attribute group v1: imc|{hairPath}",
            ["Identifier"] = new JsonObject
            {
                ["PrimaryId"] = 154, ["SecondaryId"] = 0, ["Variant"] = 1,
                ["ObjectType"] = "Character", ["EquipSlot"] = "Nothing", ["BodySlot"] = "Hair",
            },
            ["DefaultEntry"] = new JsonObject { ["MaterialId"] = 6 },
            ["Options"] = new JsonArray(),
        }).ToJsonString());
        var hair = AttributeGroupService.WriteAttributeGroupsForRegression(
            hairRoot,
            hairPath,
            ["atr_hv_a", "atr_tv_b", "atr_kam", "atr_bak", "atr_fv_e", "atrx_bangs"],
            new Dictionary<string, int> { ["atr_hv_a"] = 1, ["atr_tv_b"] = 2 });
        var hairMeta = JsonNode.Parse(File.ReadAllText(Path.Combine(hairRoot, "meta.json")))!;
        Require(hair is null &&
                hairMeta["Groups"]!.AsArray().OfType<JsonObject>()
                    .Select(group => group["Type"]?.GetValue<string>()).SequenceEqual(["Multi"]),
            "attribute groups: hair variants and vanilla hair attributes need no IMC entry, and an old managed IMC group is removed");
        Require(AtrManipulations(hairMeta).Count() == 2 &&
                AtrManipulations(hairMeta).All(atr =>
                    atr["Slot"]!.GetValue<string>() == "Hair" && atr["Id"]!.GetValue<int>() == 154 &&
                    atr["Attribute"]!.GetValue<string>() == "atrx_bangs"),
            "attribute groups: hair atrx toggles target Penumbra's Hair slot, not the invalid Unknown slot");

        var faceRoot = Path.Combine(root, "Face");
        Directory.CreateDirectory(faceRoot);
        File.WriteAllText(Path.Combine(faceRoot, "meta.json"), Metadata().ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    faceRoot,
                    "chara/human/c0101/obj/face/f0001/model/c0101f0001_fac.mdl",
                    ["atr_fv_a", "atr_fv_g", "atr_mim", "atr_kao", "atrx_scar"],
                    new Dictionary<string, int>()) is null,
            "attribute groups: face toggles and vanilla face attributes are accepted next to atrx toggles");
        var faceMeta = JsonNode.Parse(File.ReadAllText(Path.Combine(faceRoot, "meta.json")))!;
        Require(AtrManipulations(faceMeta).Count() == 2 &&
                AtrManipulations(faceMeta).All(atr =>
                    atr["Slot"]!.GetValue<string>() == "Face" && atr["Id"]!.GetValue<int>() == 1),
            "attribute groups: face atrx toggles target Penumbra's Face slot");

        var hairConflictRoot = Path.Combine(root, "HairConflict");
        Directory.CreateDirectory(hairConflictRoot);
        var hairConflictMetaPath = Path.Combine(hairConflictRoot, "meta.json");
        File.WriteAllText(hairConflictMetaPath, Metadata(UserAtrGroup("Hair", 154)).ToJsonString());
        var hairConflictBefore = File.ReadAllText(hairConflictMetaPath);
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    hairConflictRoot, hairPath, ["atrx_bangs"], new Dictionary<string, int>())?
                    .Contains("conflict", StringComparison.OrdinalIgnoreCase) == true &&
                File.ReadAllText(hairConflictMetaPath) == hairConflictBefore,
            "attribute groups: unmanaged Hair-slot ATR toggles for the same hair ID are conflicts");

        // Exports before 2.0.0 wrote Slot "Unknown" for hair and face; Penumbra dropped those as invalid.
        var legacyRoot = Path.Combine(root, "LegacyHair");
        Directory.CreateDirectory(legacyRoot);
        var legacyMetaPath = Path.Combine(legacyRoot, "meta.json");
        var legacyMeta = Metadata(new JsonObject
        {
            ["Id"] = Guid.NewGuid(), ["Name"] = "XIV Instant Edit c0801h0154_hir Parts (ATR)", ["Type"] = "Multi",
            ["Description"] = $"Managed by XIV Instant Edit attribute group v1: atr|{hairPath}",
            ["Priority"] = 1,
            ["Options"] = new JsonArray(new JsonObject
            {
                ["Id"] = Guid.NewGuid(), ["Name"] = "atrx_bangs",
                ["Manipulations"] = new JsonArray(LegacyHairAtr("atrx_bangs", true)),
            }),
        });
        legacyMeta["DefaultData"] = new JsonObject
        {
            ["Files"] = new JsonObject(),
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(LegacyHairAtr("atrx_bangs", false)),
        };
        File.WriteAllText(legacyMetaPath, legacyMeta.ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    legacyRoot, hairPath, ["atrx_bangs"], new Dictionary<string, int>()) is null,
            "attribute groups: a legacy Unknown-slot hair export is not treated as a conflict");
        var migrated = JsonNode.Parse(File.ReadAllText(legacyMetaPath))!;
        Require(migrated["Groups"]!.AsArray().Count == 1 &&
                AtrManipulations(migrated).Count() == 2 &&
                AtrManipulations(migrated).All(atr => atr["Slot"]!.GetValue<string>() == "Hair") &&
                !migrated["DefaultData"]!["Manipulations"]![0]!["Manipulation"]!["Entry"]!.GetValue<bool>(),
            "attribute groups: re-exporting replaces legacy Unknown-slot hair toggles and defaults");

        var captured = AttributeGroupService.ManipulationsWithAtrDefaults(
            new JsonArray(LegacyHairAtr("atrx_bangs", true), LegacyHairAtr("atrx_other", false)),
            hairPath,
            ["atrx_bangs"]);
        var capturedAtr = captured.OfType<JsonObject>().Select(item => item["Manipulation"]!).ToArray();
        Require(capturedAtr.Length == 3 &&
                capturedAtr[0]["Slot"]!.GetValue<string>() == "Hair" && capturedAtr[0]["Entry"]!.GetValue<bool>() &&
                capturedAtr[1]["Slot"]!.GetValue<string>() == "Unknown" &&
                capturedAtr[2]["Slot"]!.GetValue<string>() == "Hair" && !capturedAtr[2]["Entry"]!.GetValue<bool>(),
            "attribute groups: mashups carry legacy hair toggles for exported tags over to the Hair slot");

        var gameAttributesRoot = Path.Combine(root, "GameAttributesOnGear");
        Directory.CreateDirectory(gameAttributesRoot);
        File.WriteAllText(Path.Combine(gameAttributesRoot, "meta.json"), Metadata().ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    gameAttributesRoot, path, ["atr_hv_a", "atr_fv_b", "atr_nek", "atr_vsr", "atr_lod117"],
                    new Dictionary<string, int> { ["atr_hv_a"] = 1 }) is null &&
                (JsonNode.Parse(File.ReadAllText(Path.Combine(gameAttributesRoot, "meta.json")))!["Groups"]
                    as JsonArray)?.Count is null or 0,
            "attribute groups: the game's own attributes, sent by older add-ons too, are accepted without a group");

        var unknownRoot = Path.Combine(root, "UnknownAttribute");
        Directory.CreateDirectory(unknownRoot);
        File.WriteAllText(Path.Combine(unknownRoot, "meta.json"), Metadata().ToJsonString());
        var unknownBefore = File.ReadAllText(Path.Combine(unknownRoot, "meta.json"));
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    unknownRoot, path, ["atr_cape"], new Dictionary<string, int>())?
                    .Contains("must start with atrx_", StringComparison.Ordinal) == true &&
                File.ReadAllText(Path.Combine(unknownRoot, "meta.json")) == unknownBefore,
            "attribute groups: a custom attribute without the atrx_ prefix is still refused");

        var tenSuffixRoot = Path.Combine(root, "TenSuffixes");
        Directory.CreateDirectory(tenSuffixRoot);
        File.WriteAllText(Path.Combine(tenSuffixRoot, "meta.json"), Metadata().ToJsonString());
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(
                    tenSuffixRoot, path, ["atr_tv_a", "atr_tv_i", "atr_tv_j"],
                    new Dictionary<string, int> { ["atr_tv_a"] = 1, ["atr_tv_i"] = 256, ["atr_tv_j"] = 512 },
                    sourceImc) is null,
            "attribute groups: _i and _j part variants are accepted");
        var tenSuffixGroup = JsonNode.Parse(File.ReadAllText(Path.Combine(tenSuffixRoot, "meta.json")))!["Groups"]!
            .AsArray().OfType<JsonObject>().Single(group => group["Type"]?.GetValue<string>() == "Imc");
        Require(tenSuffixGroup["Options"]!.AsArray()
                    .Select(option => (option!["Name"]!.GetValue<string>(), option["AttributeMask"]!.GetValue<int>()))
                    .SequenceEqual([("A", 1), ("I", 256), ("J", 512)]) &&
                tenSuffixGroup["DefaultSettings"]!.GetValue<int>() == 7,
            "attribute groups: _i and _j use IMC attribute bits 8 and 9");

        CheckAccessoryImcGroups(root);
    }

    /// <summary>
    /// A necklace like the converted Kunoichi cloak: a0060 has four variants with materials 1 to 4, and
    /// the swap mod points variants 2 to 4 at material 1 in its default data.
    /// </summary>
    private static void CheckAccessoryImcGroups(string root)
    {
        const string necklace = "chara/accessory/a0060/model/c0201a0060_nek.mdl";
        string[] tags = ["atr_nv_a", "atr_nv_b", "atr_nv_c", "atr_nv_d"];
        var masks = new Dictionary<string, int> { ["atr_nv_a"] = 1, ["atr_nv_b"] = 2, ["atr_nv_c"] = 4, ["atr_nv_d"] = 8 };
        var game = new[] { 1, 1, 2, 3, 4 }.Select(material => Entry(material)).ToArray();

        static JsonObject Entry(int material, int vfx = 0) => new()
        {
            ["MaterialId"] = material, ["DecalId"] = 0, ["VfxId"] = vfx, ["MaterialAnimationId"] = 0, ["AttributeMask"] = 1023, ["SoundId"] = 0,
        };
        static JsonArray Imc(params (int Variant, JsonObject Entry)[] entries) => new(entries.Select(item => (JsonNode)new JsonObject
        {
            ["Type"] = "Imc",
            ["Manipulation"] = new JsonObject
            {
                ["ObjectType"] = "Accessory", ["PrimaryId"] = 60, ["Variant"] = item.Variant, ["EquipSlot"] = "Neck", ["Entry"] = item.Entry,
            },
        }).ToArray());
        string Folder(string name)
        {
            var folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "meta.json"), Metadata().ToJsonString());
            return folder;
        }
        JsonObject ImcGroup(string folder)
            => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!["Groups"]!.AsArray()
                .OfType<JsonObject>().Single(group => group["Type"]?.GetValue<string>() == "Imc");

        var swap = Folder("NecklaceSwap");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(swap, necklace, tags, masks,
                    Imc((2, Entry(1)), (3, Entry(1)), (4, Entry(1))), game) is null,
            "accessory attribute groups: a necklace's part toggles are generated");
        var swapGroup = ImcGroup(swap);
        Require(swapGroup["Identifier"]!["ObjectType"]!.GetValue<string>() == "Accessory" &&
                swapGroup["Identifier"]!["EquipSlot"]!.GetValue<string>() == "Neck" &&
                swapGroup["Identifier"]!["PrimaryId"]!.GetValue<int>() == 60 &&
                swapGroup["AllVariants"]!.GetValue<bool>() && !swapGroup["OnlyAttributes"]!.GetValue<bool>() &&
                swapGroup["DefaultEntry"]!["MaterialId"]!.GetValue<int>() == 1 &&
                swapGroup["DefaultEntry"]!["AttributeMask"]!.GetValue<int>() == 0 &&
                swapGroup["Options"]!.AsArray().Select(option => option!["AttributeMask"]!.GetValue<int>()).SequenceEqual([1, 2, 4, 8]),
            "accessory attribute groups: a swap that gives every variant material 1 keeps it, instead of the game's materials 2 to 4");

        // Sera Yura's top: the swap kept the game's leftover VfxId on one variant.
        var leftoverVfx = Folder("NecklaceSwapLeftoverVfx");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(leftoverVfx, necklace, tags, masks,
                    Imc((2, Entry(1)), (3, Entry(1)), (4, Entry(1, vfx: 4))), game) is null &&
                ImcGroup(leftoverVfx)["DefaultEntry"]!["MaterialId"]!.GetValue<int>() == 1 &&
                ImcGroup(leftoverVfx)["DefaultEntry"]!["VfxId"]!.GetValue<int>() == 0,
            "accessory attribute groups: variants that differ only in their effect still get a group, with the most common effect");

        var plain = Folder("NecklacePlain");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(plain, necklace, tags, masks, Imc((1, Entry(1))), game) is null &&
                ImcGroup(plain)["OnlyAttributes"]!.GetValue<bool>() &&
                ImcGroup(plain)["DefaultEntry"]!["MaterialId"]!.GetValue<int>() == 1,
            "accessory attribute groups: a mod without IMC changes of its own keeps every variant's game entry");

        // An earlier export made an IMC group; now the mod changes one variant's effect, which that group would undo.
        var mixed = Folder("NecklaceMixed");
        string[] mixedTags = [.. tags, "atrx_cape"];
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mixed, necklace, mixedTags, masks, Imc((1, Entry(1))), game) is null,
            "accessory attribute groups: the earlier export's groups are written");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(mixed, necklace, mixedTags, masks, Imc((1, Entry(1, vfx: 7))), game)?
                    .StartsWith("attribute_group_imc_mixed:", StringComparison.Ordinal) == true,
            "accessory attribute groups: one group can't keep IMC changes that differ between variants, which is said");
        var mixedGroups = JsonNode.Parse(File.ReadAllText(Path.Combine(mixed, "meta.json")))!["Groups"]!.AsArray().OfType<JsonObject>().ToArray();
        Require(mixedGroups.All(group => group["Type"]?.GetValue<string>() != "Imc") &&
                mixedGroups.Single(group => group["Type"]?.GetValue<string>() == "Multi")["Options"]!.AsArray()
                    .Single()!["Name"]!.GetValue<string>() == "atrx_cape",
            "accessory attribute groups: then the earlier IMC group goes, so the mod's variants stay, and the atrx_ toggles are still written");

        // An import whose capture failed read none of the mod's IMC entries: they are unknown, not absent (bridge test 09).
        var unknown = Folder("NecklaceUnknown");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(unknown, necklace, mixedTags, masks, null, game)?
                    .StartsWith("attribute_group_imc_unknown:", StringComparison.Ordinal) == true &&
                JsonNode.Parse(File.ReadAllText(Path.Combine(unknown, "meta.json")))!["Groups"]!.AsArray().OfType<JsonObject>()
                    .All(group => group["Type"]?.GetValue<string>() != "Imc"),
            "accessory attribute groups: with the mod's own variant entries unknown, no IMC group is written over them, which is said");

        // The converted cloak still carried the body's atr_tv_ tags, which a necklace's IMC entry never hides.
        var converted = Folder("ConvertedCloak");
        var convertedBefore = File.ReadAllText(Path.Combine(converted, "meta.json"));
        var refused = AttributeGroupService.WriteAttributeGroupsForRegression(converted, necklace, ["atr_tv_a", "atr_tv_b", "atr_nv_c"],
            new Dictionary<string, int> { ["atr_tv_a"] = 1, ["atr_tv_b"] = 2, ["atr_nv_c"] = 4 }, null, game);
        Require(refused?.StartsWith("attribute_group_invalid:", StringComparison.Ordinal) == true && refused.Contains("atr_tv_a, atr_tv_b", StringComparison.Ordinal) &&
                refused.Contains("atr_nv_a, atr_nv_b", StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(converted, "meta.json")) == convertedBefore,
            "accessory attribute groups: another slot's part tags are refused with the names to use");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(converted, "chara/accessory/a0064/model/c0101a0064_ear.mdl", ["atr_gv_a"],
                    new Dictionary<string, int> { ["atr_gv_a"] = 1 })?.Contains("atr_ev_", StringComparison.Ordinal) == true,
            "accessory attribute groups: the refusal names the model's own family");
    }

    private static IEnumerable<JsonObject> AtrManipulations(JsonNode meta)
        => meta["Groups"]!.AsArray()
            .SelectMany(group => group!["Options"]?.AsArray() ?? [])
            .SelectMany(option => option!["Manipulations"]?.AsArray() ?? [])
            .Concat(meta["DefaultData"]?["Manipulations"]?.AsArray() ?? [])
            .OfType<JsonObject>()
            .Where(item => item["Type"]?.GetValue<string>() == "Atr")
            .Select(item => item["Manipulation"]!.AsObject());

    private static JsonObject UserAtrGroup(string slot, int id) => new()
    {
        ["Id"] = Guid.NewGuid(), ["Name"] = "User ATR", ["Type"] = "Multi",
        ["Options"] = new JsonArray(new JsonObject
        {
            ["Name"] = "Existing",
            ["Manipulations"] = new JsonArray(new JsonObject
            {
                ["Type"] = "Atr",
                ["Manipulation"] = new JsonObject
                {
                    ["Attribute"] = "atrx_existing", ["Entry"] = true,
                    ["Slot"] = slot, ["Id"] = id, ["GenderRaceCondition"] = 801,
                },
            }),
        }),
    };

    private static JsonObject LegacyHairAtr(string attribute, bool entry) => new()
    {
        ["Type"] = "Atr",
        ["Manipulation"] = new JsonObject
        {
            ["Entry"] = entry, ["Attribute"] = attribute,
            ["Slot"] = "Unknown", ["Id"] = 154, ["GenderRaceCondition"] = 0,
        },
    };

    private static void ExportReceiptsMatchOperation()
    {
        using var registry = new ExportContextRegistry("operation-regression");
        var context = registry.CreateGameContext(GamePath, GamePath, 0, 42428);
        var original = new ExportServer.ExportRequest
        {
            Schema = "instant-edit.export", Version = 3, VariantName = "Variant",
            VariantGroupName = "Variants", VariantTarget = "group", VariantTargetId = "group:original",
            SetupInPenumbra = true,
            CreateAttributeGroups = true,
            AttributeTags = ["atr_tv_a"],
            AttributeMasks = new Dictionary<string, int> { ["atr_tv_a"] = 1 },
        };
        var fingerprint = ExportServer.ExportRequestFingerprint(original);
        const string exportId = "operation-export";
        const string file = "C:/Temp/export.mdl";
        var hash = new string('a', 64);
        Require(registry.TryBeginExport(registry.PluginInstanceId, context.ContextId, exportId, context.Capability,
            file, 3, hash, out var owner, out _, fingerprint) && owner!.IsOwner, "normal export reserves its complete operation");
        var receipt = new ExportReceipt(true, ResultCode.ExportApplied, "complete");
        registry.CompleteExport(context.ContextId, exportId, receipt);
        Require(registry.TryBeginExport(registry.PluginInstanceId, context.ContextId, exportId, context.Capability,
            file, 3, hash, out var duplicate, out _, fingerprint) && !duplicate!.IsOwner &&
            duplicate.Completion.Result == receipt, "exact normal export retry returns the original receipt");
        var changes = new Dictionary<string, Action<ExportServer.ExportRequest>>
        {
            ["schema"] = request => request.Schema = "different",
            ["version"] = request => request.Version = 2,
            ["variant name"] = request => request.VariantName = "Other",
            ["group name"] = request => request.VariantGroupName = "Other",
            ["target kind"] = request => request.VariantTarget = "new_group",
            ["target ID"] = request => request.VariantTargetId = "group:other",
            ["setup"] = request => request.SetupInPenumbra = false,
            ["backup"] = request => request.BackupExisting = true,
            ["new mod"] = request => request.NewModName = "New mod",
            ["attribute toggle"] = request => request.CreateAttributeGroups = false,
            ["attribute tags"] = request => request.AttributeTags = ["atr_tv_b"],
            ["attribute masks"] = request => request.AttributeMasks = new Dictionary<string, int> { ["atr_tv_a"] = 2 },
            ["EST entries"] = request => request.EstEntries = [new EstEntryRequest { Slot = "Hair", Entry = 160, Race = "c0801" }],
        };
        foreach (var (name, change) in changes)
        {
            var changed = JsonSerializer.Deserialize<ExportServer.ExportRequest>(JsonSerializer.Serialize(original))!;
            change(changed);
            Require(!registry.TryBeginExport(registry.PluginInstanceId, context.ContextId, exportId, context.Capability,
                file, 3, hash, out _, out var code, ExportServer.ExportRequestFingerprint(changed)) && code == ResultCode.DuplicateExportId,
                $"changed {name} cannot reuse an export receipt");
        }
    }

    /// <summary>Attribute groups of game-model exports whose resource capture failed.</summary>
    private static void AttributeGroupsWithoutACapture(string root)
    {
        root = Path.Combine(root, "FailedCapture");
        Directory.CreateDirectory(root);
        const string necklace = "chara/accessory/a0060/model/c0201a0060_nek.mdl";
        string[] tags = ["atr_nv_a", "atr_nv_b"];
        var masks = new Dictionary<string, int> { ["atr_nv_a"] = 1, ["atr_nv_b"] = 2 };
        // a0060 has four variants with materials 1 to 4.
        var game = new[] { 1, 1, 2, 3, 4 }.Select(material => new JsonObject
        {
            ["MaterialId"] = material, ["DecalId"] = 0, ["VfxId"] = 0, ["MaterialAnimationId"] = 0, ["AttributeMask"] = 1023, ["SoundId"] = 0,
        }).ToArray();

        // fixes-1: a game model's context with a failed capture has no mod entries to keep.
        var gameContext = FailedCaptureContext(InstantEditImportContext.GameSource, necklace);
        var gameEntries = AttributeGroupService.KnownManipulations(gameContext);
        Require(gameContext.ResourceManifest is null && gameEntries is { Count: 0 },
            "attribute groups without a capture: a game model's context without a capture has no unknown IMC entries");
        var gameMod = FailedCaptureFolder(root, "GameNecklace");
        Require(AttributeGroupService.WriteAttributeGroupsForRegression(gameMod, necklace, tags, masks, gameEntries, game) is null &&
                FailedCaptureImcGroup(gameMod) is { } group && group["OnlyAttributes"]!.GetValue<bool>(),
            "attribute groups without a capture: so its part toggles get their IMC group on every export path, as the vanilla Quick Export does");

        // A promoted game context (its mod made by the first export) still counts as a game model.
        var promoted = gameContext with
        {
            DestinationState = InstantEditImportContext.ReadyDestination, SourceModDirectory = "GameNecklace",
        };
        Require(AttributeGroupService.KnownManipulations(promoted) is { Count: 0 },
            "attribute groups without a capture: the same holds for Sizes and Race exports into the mod the first export made");

        // A mod's context whose capture failed keeps the refusal: its own entries are unknown.
        var modContext = FailedCaptureContext(InstantEditImportContext.ModSource, necklace);
        Require(AttributeGroupService.KnownManipulations(modContext) is null &&
                AttributeGroupService.WriteAttributeGroupsForRegression(FailedCaptureFolder(root, "ModNecklace"), necklace, tags, masks,
                        AttributeGroupService.KnownManipulations(modContext), game)?
                    .StartsWith("attribute_group_imc_unknown:", StringComparison.Ordinal) == true,
            "attribute groups without a capture: a mod whose import didn't read its IMC entries still gets no IMC group");

        // A capture that worked is used as it is, for either kind.
        var captured = new JsonArray(new JsonObject { ["Type"] = "Atr" });
        var manifest = new ResourceDependencyManifest { Materials = [], Manipulations = captured };
        Require(ReferenceEquals(AttributeGroupService.KnownManipulations(modContext with { ResourceManifest = manifest }), captured) &&
                ReferenceEquals(AttributeGroupService.KnownManipulations(gameContext with { ResourceManifest = manifest }), captured),
            "attribute groups without a capture: a captured manifest's entries are used as captured");
    }

    private static InstantEditImportContext FailedCaptureContext(string kind, string gamePath) => new()
    {
        PluginInstanceId = "test", ContextId = Guid.NewGuid().ToString("N"), ImportId = Guid.NewGuid().ToString("N"),
        Capability = "test", GamePath = gamePath, ResolvedGamePath = gamePath, ObjectIndex = 0, CallbackPort = 1,
        SourceKind = kind,
        DestinationState = kind == InstantEditImportContext.GameSource
            ? InstantEditImportContext.NewModRequiredDestination
            : InstantEditImportContext.ReadyDestination,
    };

    private static string FailedCaptureFolder(string root, string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 4, ["Identifier"] = Guid.NewGuid(), ["LastWrite"] = DateTime.UtcNow.AddMinutes(-1),
            ["Name"] = name, ["DefaultData"] = null, ["Groups"] = null,
        }.ToJsonString());
        return folder;
    }

    private static JsonObject? FailedCaptureImcGroup(string folder)
        => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "meta.json")))!["Groups"]?.AsArray()
            .OfType<JsonObject>().SingleOrDefault(group => group["Type"]?.GetValue<string>() == "Imc");
}
