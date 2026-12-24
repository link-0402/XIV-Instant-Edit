using System.Globalization;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using Penumbra.Api.Enums;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The shared preview-mod records and store the skin seam fix builds on: sources, previews saved
/// before the store was shared, round trips with every game path a file replaces, and the texts
/// applying reports.
/// </summary>
internal static class PreviewModScenarios
{
    private const string PreviewFolder = "Skin Seam Preview - A";

    public static void Run(string testRoot)
    {
        PreviewSource source = new NeckSeamSource
        {
            GamePath = "chara/x.mtrl", ActualPath = @"C:\Mods\Skin\x.mtrl", State = ResourceSourceState.LoadedMod, ModName = "Skin",
            ModDirectory = "Skin", RelativePath = "x.mtrl", Sha256 = "AB",
        };
        Require(source.IsModFile && source.Label == "Skin: x.mtrl",
            "preview mods: the neck seam's sources are the shared sources, with the same meaning");

        // A NeckSeamPreviews.json as the neck seam wrote it before the preview-mod service was shared.
        var folder = Path.Combine(testRoot, "PreviewStores");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "NeckSeamPreviews.json"),
            """
            [
              {
                "Id": "0f8fad5b-d9cb-469f-a165-70867728950e",
                "ModDirectory": "Neck Seam Preview - A",
                "ModIdentifier": "7c9e6679-7425-40de-944b-e07fc1f90ae7",
                "CollectionId": "550e8400-e29b-41d4-a716-446655440000",
                "CollectionName": "Default",
                "ActorName": "A",
                "ObjectIndex": 0,
                "Created": "2026-09-28T12:00:00+00:00",
                "Files": [
                  {
                    "Kind": "face material",
                    "GamePath": "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl",
                    "PreviewGamePath": "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl",
                    "PreviewRelativePath": "Files/chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl",
                    "PreviewSha256": "00",
                    "Source": {
                      "GamePath": "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl",
                      "ActualPath": "C:\\Mods\\Skin\\x.mtrl",
                      "State": "LoadedMod",
                      "ModName": "Skin",
                      "ModDirectory": "Skin",
                      "ModRootPath": "",
                      "RelativePath": "x.mtrl",
                      "ModStableId": null,
                      "Sha256": "AB"
                    },
                    "TextureRewrites": { "a_ns1.tex": "a.tex" }
                  }
                ],
                "Changes": [ "Face material: tile size" ]
              }
            ]
            """);
        var neckSeam = new NeckSeamPreviewStore(folder);
        neckSeam.Load();
        var old = neckSeam.Previews.Single();
        Require(neckSeam.LoadError.Length == 0 && old.Files.Single().Source.IsModFile && old.Files.Single().TextureRewrites["a_ns1.tex"] == "a.tex" &&
                neckSeam.HoldsMod("neck seam preview - a") && !neckSeam.HoldsMod("Skin") && neckSeam.PreviewFor("A") == old,
            "preview mods: neck seam previews saved before the shared store still load, and the store knows their mod folders");

        var store = new PreviewModStore<PreviewMod>(folder, "SharedPreviews.json", "shared previews");
        var preview = new PreviewMod
        {
            Id = Guid.NewGuid(), ModDirectory = PreviewFolder, ModIdentifier = Guid.NewGuid(), CollectionId = Guid.NewGuid(), CollectionName = "Default",
            ActorName = "A", ObjectIndex = 0, Created = DateTimeOffset.UtcNow, Changes = ["x.tex: welded"],
            Files =
            [
                new PreviewModFile
                {
                    Kind = "texture", GamePath = "chara/a/x.tex", GamePaths = ["chara/a/x.tex", "chara/b/x.tex"], PreviewRelativePath = "Files/chara/a/x.tex",
                    PreviewSha256 = "01", Note = "used by Default", Source = source,
                },
                new PreviewModFile
                {
                    Kind = "texture", GamePath = "chara/c/y.tex", PreviewRelativePath = "Files/chara/c/y.tex", PreviewSha256 = "02",
                    Source = new PreviewSource { GamePath = "chara/c/y.tex", ActualPath = "chara/c/y.tex", State = ResourceSourceState.GameData, Sha256 = "03" },
                },
            ],
        };
        store.Add(preview);
        var reloaded = new PreviewModStore<PreviewMod>(folder, "SharedPreviews.json", "shared previews");
        reloaded.Load();
        var files = reloaded.Previews.Single().Files;
        Require(reloaded.LoadError.Length == 0 && files[0].FixGamePaths.SequenceEqual(["chara/a/x.tex", "chara/b/x.tex"]) &&
                files[1].FixGamePaths.SequenceEqual(["chara/c/y.tex"]) && files[0].Note == "used by Default" && !files[1].Source.IsModFile &&
                reloaded.HoldsMod(PreviewFolder),
            "preview mods: previews survive a reload with every game path their files replace");
        // Applied, but Penumbra kept its mod: the preview stays without its files, so a later apply or discard only deletes the mod.
        reloaded.Add(preview with { Files = [] });
        var applied = new PreviewModStore<PreviewMod>(folder, "SharedPreviews.json", "shared previews");
        applied.Load();
        var writes = PreviewModService.Writes(applied.Previews.Single().Files.Select(file => (file, Array.Empty<byte>())));
        Require(applied.LoadError.Length == 0 && applied.HoldsMod(PreviewFolder) && writes.ModWrites.Count + writes.Additions.Count + writes.GameFiles.Count == 0,
            "preview mods: an applied preview whose mod is still there survives a reload with nothing left to write");
        reloaded.Remove(preview.Id);
        Require(reloaded.Previews.Count == 0 && !reloaded.HoldsMod(PreviewFolder), "preview mods: an applied or discarded preview is forgotten");

        var savedPath = Path.Combine(folder, "SharedPreviews.json");
        File.WriteAllText(savedPath, "{ not json");
        var broken = new PreviewModStore<PreviewMod>(folder, "SharedPreviews.json", "shared previews");
        broken.Load();
        broken.Add(preview);
        Require(broken.LoadError.Length > 0 && Directory.EnumerateFiles(folder, "SharedPreviews.json.unreadable-*").Any() && broken.Previews.Count == 1,
            "preview mods: an unreadable list is set aside, so the next save doesn't write over the previews it held");
        broken.Remove(preview.Id);

        // The list cannot be written (here: its folder is a file). The preview's mod is already active in Penumbra,
        // so adding it must not throw; it stays tracked this session and the error is reported.
        var blocker = Path.Combine(folder, "not-a-folder");
        File.WriteAllText(blocker, "x");
        var warnings = new List<string>();
        var unwritable = new PreviewModStore<PreviewMod>(Path.Combine(blocker, "config"), "SharedPreviews.json", "shared previews") { Warn = warnings.Add };
        unwritable.Load();
        unwritable.Add(preview);
        Require(unwritable.Previews.Count == 1 && unwritable.SaveError.Length > 0 && unwritable.LoadError.Length == 0 && warnings.Count == 1,
            "preview mods: a list that cannot be written is reported and logged once, and the preview is still tracked");
        File.Delete(blocker);
        unwritable.Add(preview with { Id = Guid.NewGuid() });
        Require(unwritable.Previews.Count == 2 && unwritable.SaveError.Length == 0 && warnings.Count == 1 &&
                File.Exists(Path.Combine(blocker, "config", "SharedPreviews.json")),
            "preview mods: once the list can be written again, the next save writes it and clears the error");

        var entry = PreviewModEntry.At("/chara\\x\\--y.tex", [1]);
        Require(entry.RelativePath == "Files/chara/x/--y.tex" && entry.GamePaths.SequenceEqual(["chara/x/--y.tex"]),
            "preview mods: a file mapped from one game path sits at Files/<game path>");

        var keptRoot = Path.Combine(folder, "kept-backups");
        var keptFile = Path.Combine(folder, "kept.mtrl");
        File.WriteAllBytes(keptFile, [1, 2, 3]);
        var days = TimeSpan.FromDays(30);
        var kept = new ModelBackupStore(keptRoot, () => days);
        var keptBackup = kept.Create(keptFile, "Skin", "chara/x/kept.mtrl");
        kept.Cleanup(DateTimeOffset.UtcNow + TimeSpan.FromDays(10));
        var keptLonger = File.Exists(keptBackup);
        days = TimeSpan.FromDays(7);
        kept.Cleanup(DateTimeOffset.UtcNow + TimeSpan.FromDays(10));
        Require(keptLonger && !File.Exists(keptBackup) && kept.RetentionDays == 7,
            "model backups: kept for the days set in Settings, read again at every cleanup");

        // An expired backup an indexer holds open, or one marked read-only, used to fail every save and the plugin's load.
        var lockedRoot = Path.Combine(folder, "locked-backups");
        var expiredDirectory = new ModelBackupStore(lockedRoot).Describe("Skin", "chara/x/old.mtrl").Directory;
        Directory.CreateDirectory(expiredDirectory);
        var stamp = (DateTimeOffset.UtcNow - TimeSpan.FromDays(30)).ToString("yyyyMMdd'T'HHmmss.ffffff'Z'", CultureInfo.InvariantCulture);
        var lockedBackup = Path.Combine(expiredDirectory, $"old.mtrl.{stamp}.bak");
        var readOnlyBackup = Path.Combine(expiredDirectory, $"old.tex.{stamp}.bak");
        File.WriteAllBytes(lockedBackup, [1]);
        File.WriteAllBytes(readOnlyBackup, [2]);
        File.SetAttributes(readOnlyBackup, FileAttributes.ReadOnly);
        try
        {
            using (File.Open(lockedBackup, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var reopened = new ModelBackupStore(lockedRoot);
                var made = reopened.Create(keptFile, "Skin", "chara/x/kept.mtrl");
                Require(File.Exists(made) && reopened.List("Skin", "chara/x/kept.mtrl").Count == 1 &&
                        File.Exists(lockedBackup) && File.Exists(readOnlyBackup),
                    "model backups: an expired backup that can't be deleted is skipped; the store opens and a save makes one backup");
            }
        }
        finally
        {
            File.SetAttributes(readOnlyBackup, FileAttributes.Normal);
        }
        Require(PreviewModWriter.UniqueModName("", _ => false, "Skin Seam Fix") == "Skin Seam Fix" &&
                PreviewModWriter.UniqueModName("Skin Seam Preview - A", name => name == "Skin Seam Preview - A") == "Skin Seam Preview - A (2)",
            "preview mods: new mod names fall back to the feature's name and are made unique");
        MaterialBesideModel(testRoot);
        RollbackOnPartialWrite(testRoot);
        HistoryCollector(testRoot);
        UndoAddedFiles(testRoot);
        WritesRoutes();
    }

    /// <summary>
    /// The history's undo of files a write added: their mappings go from every entry that got them, a file nothing maps then is backed up
    /// and deleted with the folders it leaves empty, a file another mapping still uses stays; a mod it can't read refuses.
    /// </summary>
    private static void UndoAddedFiles(string testRoot)
    {
        const string material = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        const string texture = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_base.tex";
        const string deleted = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_norm_split.tex";
        const string inFolder = "chara/human/c0801/obj/face/f0002/split/deeper/c0801f0002_fac_x.tex";
        const string kept = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_mask_split.tex";
        const string other = "chara/human/c0801/obj/face/f0003/texture/c0801f0003_fac_mask.tex";
        const string modName = "Added Ring Mod";
        var mods = Path.Combine(testRoot, "AddedUndoMods");
        if (Directory.Exists(mods))
            Directory.Delete(mods, true);
        var mod = Path.Combine(mods, modName);
        string Full(string gamePath) => Path.Combine(mod, gamePath.Replace('/', '\\'));
        foreach (var (path, bytes) in new[] { (material, new byte[] { 2 }), (texture, new byte[] { 3 }) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            File.WriteAllBytes(Full(path), bytes);
        }
        JsonObject Option(string name, JsonObject files) => new() { ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name, ["Files"] = files };
        var meta = ModMetadata.CreateV4ModMetadata(modName, "A", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [material] = material.Replace('/', '\\'), [texture] = texture.Replace('/', '\\') },
        });
        meta["Groups"] = new JsonArray
        {
            new JsonObject
            {
                ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Look",
                ["Options"] = new JsonArray
                {
                    Option("A", new JsonObject { [material] = material.Replace('/', '\\') }),
                    Option("B", new JsonObject { [material] = material.Replace('/', '\\') }),
                    Option("C", new JsonObject()),
                },
            },
        };
        File.WriteAllText(Path.Combine(mod, "meta.json"), meta.ToJsonString());
        var backups = new ModelBackupStore(Path.Combine(testRoot, "AddedUndoBackups"));
        var plan = PreviewModWriter.PlanFileAdditions(mod, modName, Full(material), material, [(deleted, [44]), (inFolder, [55]), (kept, [66])], "Open the material again");
        var changed = new List<HistoryFile>();
        PreviewModWriter.WriteInPlace([plan], [(Full(texture), modName, texture, [33])], backups, new PreviewWriteUndo(), changed);
        JsonObject[] Entries()
        {
            var read = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
            return [read["DefaultData"]!["Files"]!.AsObject(), .. read["Groups"]![0]!["Options"]!.AsArray().Select(option => option!["Files"]!.AsObject())];
        }
        bool Maps(JsonObject files, string gamePath) => files.Any(pair => string.Equals(pair.Key, gamePath, StringComparison.OrdinalIgnoreCase));
        Require(Entries() is [var d, var a, var b, var c] && new[] { d, a, b }.All(files => Maps(files, deleted) && Maps(files, inFolder) && Maps(files, kept)) &&
                !Maps(c, deleted),
            "preview mods: the added files are mapped where the material is");

        // Another option maps the kept file at another game path since, spelled with a leading ".\".
        var withOther = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!;
        withOther["Groups"]![0]!["Options"]![2]!["Files"]![other] = ".\\" + kept.Replace('/', '\\');
        File.WriteAllText(Path.Combine(mod, "meta.json"), withOther.ToJsonString());

        var added = changed.Where(HistoryUndoers.IsAdded).ToList();
        var replaced = changed.Single(file => !HistoryUndoers.IsAdded(file));
        var at = new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.Zero);
        PreviewModWriter.CheckAddedFiles(added, backups);
        var (warnings, changedMods) = PreviewModWriter.UndoAddedFiles(added, backups, at);
        var deletedBackups = backups.List(modName, deleted);
        Require(added.Count == 3 && warnings.Count == 0 && changedMods.SequenceEqual([modName]) && !File.Exists(Full(deleted)) && !File.Exists(Full(inFolder)) &&
                File.Exists(Full(kept)),
            "preview mods: undoing added files deletes those nothing maps and keeps one another mapping uses, also spelled with ./");
        Require(Entries() is [var d2, var a2, var b2, var c2] && new[] { d2, a2, b2, c2 }.All(files => !Maps(files, deleted) && !Maps(files, inFolder) && !Maps(files, kept)) &&
                Maps(c2, other) && Maps(d2, material) && Maps(a2, material) && Maps(b2, material),
            "preview mods: undoing added files takes their mappings from every entry and leaves the others");
        Require(!Directory.Exists(Path.Combine(mod, "chara", "human", "c0801", "obj", "face", "f0002", "split")) &&
                Directory.Exists(Path.GetDirectoryName(Full(deleted))) && Directory.Exists(mod),
            "preview mods: undoing added files removes the folders they leave empty, and no other");
        Require(deletedBackups.Count == 1 && File.ReadAllBytes(backups.Resolve(deletedBackups[0].TargetId, deletedBackups[0].Name)).SequenceEqual(new byte[] { 44 }) &&
                backups.ReadRestoredFrom(backups.Resolve(deletedBackups[0].TargetId, deletedBackups[0].Name)) == at && backups.List(modName, kept).Count == 0,
            "preview mods: an added file is backed up before it is deleted, marked as an undo's, and a kept one isn't");

        PreviewModWriter.RestoreFiles(backups, [(Full(texture), modName, texture, backups.Resolve(replaced.BackupTargetId, replaced.BackupName))], at);
        Require(File.ReadAllBytes(Full(texture)).SequenceEqual(new byte[] { 3 }), "preview mods: the write's replaced file goes back from its backup");

        Require(PreviewModWriter.UndoAddedFiles(added, backups, at) is { Warnings.Count: 0, Changed.Count: 0 } && File.Exists(Full(kept)) &&
                backups.List(modName, deleted).Count == 1,
            "preview mods: undoing added files again finds them done and changes no mod");

        string? Refusal(IReadOnlyList<HistoryFile> files, ModelBackupStore? store = null)
        {
            try { PreviewModWriter.CheckAddedFiles(files, store ?? backups); return null; }
            catch (IOException e) { return e.Message; }
        }
        var gone = added[0] with { ModDirectory = "Gone Ring Mod", ModName = "Gone Ring Mod" };
        Require(Refusal([gone]) is null && PreviewModWriter.UndoAddedFiles([gone], backups, at) is { Warnings.Count: 0, Changed.Count: 0 },
            "preview mods: an added file whose mod folder is gone is done");
        Require(Refusal([added[1] with { ModStableId = Guid.Parse("e2b84d16-7a3c-4f59-9d01-6c8e5f3a27b4") }]) is not null,
            "preview mods: undoing an added file refuses when another mod sits in its mod's folder");
        Require(Refusal([added[1] with { ModStableId = ModMetadata.ReadModStableIdentifierForRegression(mod) }]) is null,
            "preview mods: undoing an added file goes ahead when the folder still holds its mod");
        Require(Refusal(added, ModelBackupStore.Unavailable("The cache folder isn't available.")) is not null,
            "preview mods: undoing added files refuses when no backup can be made");
        var broken = Path.Combine(mods, "Broken Ring Mod");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "meta.json"), "{ not json");
        Require(Refusal([added[0] with { ModDirectory = "Broken Ring Mod", ModName = "Broken Ring Mod" }]) is not null,
            "preview mods: undoing an added file refuses when its mod's meta.json can't be read");
        Require(Refusal([added[0] with { RelativePath = "../" + modName + "/" + kept }]) is not null && File.Exists(Full(kept)),
            "preview mods: undoing an added file refuses a path outside its mod");
    }

    /// <summary> Where applying a preview, or the face asymmetry's automatic mode, sends each file: one place for the rules. </summary>
    private static void WritesRoutes()
    {
        PreviewSource Mod(string gamePath, byte[] bytes) => new()
        {
            GamePath = gamePath, ActualPath = @"C:\Mods\Ring Mod\" + gamePath.Replace('/', '\\'), State = ResourceSourceState.LoadedMod, ModName = "Ring Mod",
            ModDirectory = "Ring Mod", RelativePath = gamePath, Sha256 = PreviewSource.Hash(bytes),
        };
        PreviewSource Game(string gamePath) => new() { GamePath = gamePath, ActualPath = gamePath, State = ResourceSourceState.GameData, Sha256 = "AB" };
        PreviewModFile Record(string gamePath, PreviewSource source, bool newFile = false, List<string>? gamePaths = null, Dictionary<string, string>? rewrites = null) => new()
        {
            Kind = "file", GamePath = gamePath, GamePaths = gamePaths ?? [], PreviewRelativePath = "Files/" + gamePath, PreviewSha256 = "00", Source = source,
            NewFile = newFile, TextureRewrites = rewrites ?? new(StringComparer.OrdinalIgnoreCase),
        };

        const string model = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
        const string texture = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_base.tex";
        const string added = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_norm.tex";
        const string game = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_mask.tex";
        var modelSource = Mod(model, [1]);
        var writes = PreviewModService.Writes(
        [
            (Record(model, modelSource), [11]),
            (Record(texture, Mod(texture, [3])), [3]),
            (Record("/" + added.Replace('/', '\\'), modelSource, newFile: true), [44]),
            (Record(game, Game(game), gamePaths: [game, "chara/human/c0801/obj/face/f0003/texture/c0801f0003_fac_mask.tex"]), [55]),
        ]);
        Require(writes.ModWrites.Count == 1 && writes.ModWrites[0].Source == modelSource && writes.ModWrites[0].Bytes.SequenceEqual(new byte[] { 11 }),
            "preview writes: a changed mod file is written over its source");
        Require(writes.ModWrites.All(w => w.Source.GamePath != texture), "preview writes: a mod file whose bytes are the source's is skipped");
        Require(writes.Additions.Count == 1 && writes.Additions[0].Material == modelSource && writes.Additions[0].GamePath == added &&
                writes.Additions[0].Bytes.SequenceEqual(new byte[] { 44 }),
            "preview writes: a new file beside a mod file joins that file's mod at its normalized game path");
        Require(writes.GameFiles.Count == 1 && writes.GameFiles[0].RelativePath == "Files/" + game && writes.GameFiles[0].Bytes.SequenceEqual(new byte[] { 55 }) &&
                writes.GameFiles[0].GamePaths.SequenceEqual([game, "chara/human/c0801/obj/face/f0003/texture/c0801f0003_fac_mask.tex"]),
            "preview writes: a game-data file goes into the new mod at Files/<game path>, mapped from every game path it replaces");

        // Materials get their stored texture paths back before the hash check: one equal to its source then is skipped.
        const string material = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        const string previewTexture = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_base_ns1a2b3c4d.tex";
        var rewrites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [previewTexture] = texture };
        var previewMaterial = NeckSeamScenarios.Material([previewTexture], [(SkinMaterial.SkinTypeKey, SkinMaterial.SkinTypeFace)], []);
        var restored = MashupPlanning.RewriteMaterialTexturePaths(previewMaterial, rewrites);
        var rewritten = PreviewModService.Writes(
        [
            (Record(material, Mod(material, restored), rewrites: rewrites), previewMaterial),
            (Record(material, Game(material), rewrites: rewrites), previewMaterial),
        ]);
        Require(PreviewSource.Hash(previewMaterial) != PreviewSource.Hash(restored) && rewritten.ModWrites.Count == 0,
            "preview writes: a material equal to its source once its texture paths are put back is skipped");
        Require(rewritten.GameFiles.Count == 1 && SkinMaterial.Read(rewritten.GameFiles[0].Bytes).Textures.SequenceEqual([texture]),
            "preview writes: a written material reads its stored texture paths again");
    }

    /// <summary> A write with a collector lists each mod file it replaced, with its hashes and backup; a write put back lists nothing. </summary>
    private static void HistoryCollector(string testRoot)
    {
        const string model = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
        const string material = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        const string texture = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_base.tex";
        const string added = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_norm_split.tex";
        const string modName = "History Ring Mod";
        var modsRoot = Path.Combine(testRoot, "HistoryMods");
        var mod = Path.Combine(modsRoot, modName);
        if (Directory.Exists(mod))
            Directory.Delete(mod, true);
        string Full(string gamePath) => Path.Combine(mod, gamePath.Replace('/', '\\'));
        var old = new Dictionary<string, byte[]> { [model] = [1], [material] = [2], [texture] = [3], [added] = [4] };
        foreach (var (path, bytes) in old)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            File.WriteAllBytes(Full(path), bytes);
        }
        File.WriteAllText(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata(modName, "A", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [model] = model.Replace('/', '\\'), [material] = material.Replace('/', '\\'), [texture] = texture.Replace('/', '\\') },
        }).ToJsonString());
        const string fresh = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_mask_split.tex";
        var backups = new ModelBackupStore(Path.Combine(testRoot, "HistoryBackups"));
        PreviewModWriter.FileAdditionPlan Plan() =>
            PreviewModWriter.PlanFileAdditions(mod, modName, Full(material), material, [(added, [44]), (fresh, [55])], "Open the material again");
        (string, string, string, byte[])[] targets = [(Full(model), modName, model, [11]), (Full(texture), modName, texture, [33])];
        var written = new Dictionary<string, byte[]> { [model] = [11], [texture] = [33], [added] = [44] };
        bool Untouched() => old.All(pair => File.ReadAllBytes(Full(pair.Key)).SequenceEqual(pair.Value)) && !File.Exists(Full(fresh));

        var changed = new List<HistoryFile>();
        var undo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Plan()], targets, backups, undo, changed);
        bool Listed(string path) => changed.Count(file => file.RelativePath == path) == 1 && changed.Single(file => file.RelativePath == path) is var listed &&
                                    listed.ModDirectory == modName && string.Equals(listed.FullPath, Full(path), StringComparison.OrdinalIgnoreCase) &&
                                    listed.BeforeHash == PreviewSource.Hash(old[path]) && listed.AfterHash == PreviewSource.Hash(written[path]) &&
                                    listed.BackupTargetId == backups.Describe(modName, path).Id &&
                                    File.ReadAllBytes(backups.Resolve(listed.BackupTargetId, listed.BackupName)).SequenceEqual(old[path]);
        bool ListedNew(IReadOnlyList<HistoryFile> files, byte[] bytes) => files.Count(file => file.RelativePath == fresh) == 1 &&
            files.Single(file => file.RelativePath == fresh) is var listed && HistoryUndoers.IsAdded(listed) && listed.ModDirectory == modName &&
            string.Equals(listed.FullPath, Full(fresh), StringComparison.OrdinalIgnoreCase) && listed.GamePath == fresh &&
            listed.BeforeHash.Length == 0 && listed.BackupName.Length == 0 && listed.BackupTargetId.Length == 0 && listed.AfterHash == PreviewSource.Hash(bytes);
        Require(changed.Count == 4 && Listed(model) && Listed(texture) && Listed(added) && changed.Single(file => file.RelativePath == added).GamePath == added,
            "preview mods: a write lists each file it replaced (an added file already there too) with its hashes and the backup that holds the old bytes");
        Require(ListedNew(changed, [55]), "preview mods: a write lists a file it added to the mod, with no before-hash and no backup");
        Require(undo.Restore().Count == 0 && changed.Count == 0 && Untouched(),
            "preview mods: a write put back (its fix mod failed) takes its files off the list");

        // A write that only adds files is listed too; two materials adding the same new file list it once, as added, with what it holds last.
        PreviewModWriter.FileAdditionPlan Beside(string anchor, byte[] bytes, string file = fresh) =>
            PreviewModWriter.PlanFileAdditions(mod, modName, Full(anchor), anchor, [(file, bytes)], "Open the material again");
        var addsOnly = new List<HistoryFile>();
        var addsUndo = new PreviewWriteUndo();
        var addedId = Guid.Parse("c7a35e19-4f2b-4d86-b0e3-91d6a2f84c5b");
        PreviewSource Beneath(string gamePath) => new()
        {
            GamePath = gamePath, ActualPath = Full(gamePath), State = ResourceSourceState.LoadedMod, ModName = "Ring Mod Shown", ModDirectory = modName,
            RelativePath = gamePath, ModStableId = addedId, Sha256 = PreviewSource.Hash(old[gamePath]),
        };
        PreviewModWriter.WriteInPlace([Beside(material, [55]), Beside(texture, [66])], [], backups, addsUndo, addsOnly,
            PreviewModWriter.DescribeWritten([], [(Beneath(material), fresh, [55]), (Beneath(texture), fresh, [66])]));
        Require(addsOnly.Count == 1 && ListedNew(addsOnly, [66]) && File.ReadAllBytes(Full(fresh)).SequenceEqual(new byte[] { 66 }) &&
                backups.List(modName, fresh).Count == 0,
            "preview mods: a write that only adds a file lists it, once and with no backup, when two materials add it");
        Require(addsOnly[0].ModName == "Ring Mod Shown" && addsOnly[0].ModStableId == addedId,
            "preview mods: an added file gets its mod's name and id from the file it went beside");
        Require(addsUndo.Restore().Count == 0 && addsOnly.Count == 0 && Untouched(), "preview mods: an adds-only write put back lists nothing");

        // A file already there that two materials replace in one write: listed once, with the first before-hash and backup, and the last bytes.
        var twice = new List<HistoryFile>();
        var twiceUndo = new PreviewWriteUndo();
        var backupsBefore = backups.List(modName, added).Count;
        PreviewModWriter.WriteInPlace([Beside(material, [44], added), Beside(texture, [77], added)], [], backups, twiceUndo, twice);
        Require(twice is [var once] && once.BeforeHash == PreviewSource.Hash(old[added]) && once.AfterHash == PreviewSource.Hash([77]) &&
                File.ReadAllBytes(backups.Resolve(once.BackupTargetId, once.BackupName)).SequenceEqual(old[added]) &&
                backups.List(modName, added).Count == backupsBefore + 1,
            "preview mods: a file two materials replace in one write is listed once, backed up once, with what it holds last");
        Require(twiceUndo.Restore().Count == 0 && twice.Count == 0 && Untouched(), "preview mods: that write put back lists nothing");

        var stepChanged = new List<HistoryFile>();
        var stepUndo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Plan()], targets, backups, stepUndo, stepChanged);
        try { PreviewModWriter.RollbackOnFailureAsync<int>(stepUndo, () => throw new InvalidOperationException("The reload failed.")).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { }
        Require(stepChanged.Count == 0 && Untouched(), "preview mods: a write put back after its reload failed lists nothing");

        using (new FileStream(Full(texture), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failedChanged = new List<HistoryFile>();
            try { PreviewModWriter.WriteInPlace([Plan()], targets, backups, new PreviewWriteUndo(), failedChanged); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Require(failedChanged.Count == 0 && Untouched(), "preview mods: a write failing partway lists nothing");
        }

        // What the writer knows of each file: the source it replaces, or for an added file the material it goes beside.
        var stableId = Guid.Parse("3f1c2a9e-8b47-4d6a-9e21-5c7d0b4a1f63");
        PreviewSource Source(string gamePath, string relative) => new()
        {
            GamePath = gamePath, ActualPath = Full(relative), State = ResourceSourceState.LoadedMod, ModName = "Ring Mod Shown", ModDirectory = modName,
            RelativePath = relative, ModStableId = stableId, Sha256 = PreviewSource.Hash(old[relative]),
        };
        var describe = PreviewModWriter.DescribeWritten([(Source("chara/x/model.mdl", model), [11])], [(Source(material, material), added, [44])]);
        var inPlace = describe(new HistoryFile { ModDirectory = modName, RelativePath = model });
        var addedFile = describe(new HistoryFile { ModDirectory = modName, RelativePath = added, GamePath = added });
        Require(inPlace.ModName == "Ring Mod Shown" && inPlace.GamePath == "chara/x/model.mdl" && inPlace.ModStableId == stableId &&
                addedFile.ModName == "Ring Mod Shown" && addedFile.GamePath == added && addedFile.ModStableId == stableId,
            "preview mods: each listed file gets its mod's name, its game path and the mod's id");
    }

    /// <summary> An apply that fails partway puts every mod file, new file and meta.json back; a read-only file stops it before anything changes. </summary>
    private static void RollbackOnPartialWrite(string testRoot)
    {
        const string model = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
        const string material = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        const string texture = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_base.tex";
        var mod = Path.Combine(testRoot, "RollbackMod");
        if (Directory.Exists(mod))
            Directory.Delete(mod, true);
        string Full(string gamePath) => Path.Combine(mod, gamePath.Replace('/', '\\'));
        foreach (var (path, bytes) in new[] { (model, new byte[] { 1 }), (material, new byte[] { 2 }), (texture, new byte[] { 3 }) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
            File.WriteAllBytes(Full(path), bytes);
        }
        var meta = ModMetadata.CreateV4ModMetadata("Rollback Mod", "A", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [model] = model.Replace('/', '\\'), [material] = material.Replace('/', '\\'), [texture] = texture.Replace('/', '\\') },
        });
        File.WriteAllText(Path.Combine(mod, "meta.json"), meta.ToJsonString());
        var metaBefore = File.ReadAllBytes(Path.Combine(mod, "meta.json"));
        const string added = "chara/human/c0801/obj/face/f0002/texture/c0801f0002_fac_norm_split.tex";
        PreviewModWriter.FileAdditionPlan Plan() =>
            PreviewModWriter.PlanFileAdditions(mod, "Rollback Mod", Full(material), material, [(added, [9])], "Make the face again");
        (string, string, string, byte[])[] targets = [(Full(model), "Rollback Mod", model, [11]), (Full(texture), "Rollback Mod", texture, [33])];
        bool Untouched() => File.ReadAllBytes(Full(model)).SequenceEqual(new byte[] { 1 }) && File.ReadAllBytes(Full(texture)).SequenceEqual(new byte[] { 3 }) &&
                            File.ReadAllBytes(Path.Combine(mod, "meta.json")).SequenceEqual(metaBefore) && !File.Exists(Full(added)) &&
                            !Directory.EnumerateFiles(mod, "*.tmp", SearchOption.AllDirectories).Any();

        // The texture is held open without delete sharing, so its replacement fails after the model was written.
        using (new FileStream(Full(texture), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var threw = false;
            try { PreviewModWriter.WriteInPlace([Plan()], targets, null, new PreviewWriteUndo()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { threw = true; }
            Require(threw && Untouched(), "preview mods: a write failing partway puts the written model, the new file and meta.json back");
        }

        // A Studio save of meta.json that holds the gate when the write gets to it: a rollback puts back that save's meta.json, not an older one.
        var metaPath = Path.Combine(mod, "meta.json");
        var savedMeta = System.Text.Encoding.UTF8.GetBytes(meta.ToJsonString().Replace("\"A\"", "\"B\"", StringComparison.Ordinal));
        using (new FileStream(Full(texture), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var plan = Plan();
            var writer = new Thread(() =>
            {
                try { PreviewModWriter.WriteInPlace([plan], targets, null, new PreviewWriteUndo()); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            });
            lock (InstantEdit.Studio.Services.Project.ModFiles.Gate)
            {
                writer.Start();
                Require(SpinWait.SpinUntil(() => writer.ThreadState.HasFlag(ThreadState.WaitSleepJoin) &&
                        Directory.EnumerateFiles(mod, "*.tmp", SearchOption.AllDirectories).Count() == targets.Length, 10_000),
                    "preview mods: the write waits for the save");
                File.WriteAllBytes(metaPath, savedMeta);
            }
            writer.Join();
        }
        Require(!savedMeta.SequenceEqual(metaBefore) && File.ReadAllBytes(metaPath).SequenceEqual(savedMeta),
            "preview mods: a write that fails keeps a meta.json saved while it waited");
        File.WriteAllBytes(metaPath, metaBefore);

        File.SetAttributes(Full(texture), FileAttributes.ReadOnly);
        try
        {
            var refused = false;
            try { PreviewModWriter.WriteInPlace([Plan()], targets, null, new PreviewWriteUndo()); }
            catch (IOException) { refused = true; }
            Require(refused && Untouched(), "preview mods: a read-only mod file stops the apply before anything changes");
        }
        finally
        {
            File.SetAttributes(Full(texture), FileAttributes.Normal);
        }

        var undo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Plan()], targets, null, undo);
        Require(File.ReadAllBytes(Full(model)).SequenceEqual(new byte[] { 11 }) && File.ReadAllBytes(Full(texture)).SequenceEqual(new byte[] { 33 }) &&
                File.ReadAllBytes(Full(added)).SequenceEqual(new byte[] { 9 }) && undo.Mods.SequenceEqual(["Rollback Mod"]),
            "preview mods: a write that finishes writes every file and remembers its mod");
        Require(undo.Restore().Count == 0 && Untouched() && undo.IsEmpty,
            "preview mods: putting a finished write back (its fix mod failed) restores every file and meta.json");

        // New files in new folders: a rollback removes the folders it made, never one that was there before.
        var kept = Path.Combine(mod, "chara", "human", "c0801", "obj", "face", "f0002", "kept");
        Directory.CreateDirectory(kept);
        var freshRoot = Path.Combine(mod, "chara", "human", "c0801", "obj", "face", "f0002", "fresh");
        PreviewModWriter.FileAdditionPlan Folders() => PreviewModWriter.PlanFileAdditions(mod, "Rollback Mod", Full(material), material,
            [("chara/human/c0801/obj/face/f0002/fresh/deeper/c0801f0002_fac_a.tex", [8]), ("chara/human/c0801/obj/face/f0002/kept/c0801f0002_fac_b.tex", [7])],
            "Make the face again");
        var folderUndo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Folders()], targets, null, folderUndo);
        Require(Directory.Exists(Path.Combine(freshRoot, "deeper")) && Directory.EnumerateFiles(kept).Any(),
            "preview mods: a write with new files in new folders makes them");
        Require(folderUndo.Restore().Count == 0 && Untouched() && !Directory.Exists(freshRoot) && Directory.Exists(kept) &&
                !Directory.EnumerateFileSystemEntries(kept).Any(),
            "preview mods: putting a write back removes the folders it created and leaves a folder that was already there");

        // The same when a write fails partway (the held-open texture), and when a step after a finished write fails (Heels' reload).
        using (new FileStream(Full(texture), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var threw = false;
            try { PreviewModWriter.WriteInPlace([Folders()], targets, null, new PreviewWriteUndo()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { threw = true; }
            Require(threw && Untouched() && !Directory.Exists(freshRoot) && Directory.Exists(kept),
                "preview mods: a write failing partway also removes the folders it created");
        }
        var afterUndo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([], [(Full(model), "Rollback Mod", model, [11])], null, afterUndo);
        var restored = false;
        var failed = false;
        try
        {
            PreviewModWriter.RollbackOnFailureAsync<int>(afterUndo, () => throw new InvalidOperationException("The reload failed."),
                () => { restored = true; return Task.CompletedTask; }).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { failed = true; }
        Require(failed && restored && File.ReadAllBytes(Full(model)).SequenceEqual(new byte[] { 1 }) && afterUndo.IsEmpty,
            "preview mods: a step failing after a write (as Heels' reload) puts the model back and throws the failure");
        var folderAfter = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Folders()], targets, null, folderAfter);
        try { PreviewModWriter.RollbackOnFailureAsync<int>(folderAfter, () => throw new InvalidOperationException("The redraw failed.")).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { }
        Require(Untouched() && !Directory.Exists(freshRoot) && Directory.Exists(kept),
            "preview mods: a failed step after the write also removes created folders and keeps an existing empty one");
        Require(PreviewModWriter.RollbackOnFailureAsync(folderAfter, () => Task.FromResult(5)).GetAwaiter().GetResult() == 5,
            "preview mods: a step that succeeds after the write changes nothing");

        // The step after the write as production runs it: Penumbra answers a reload or the redraw with a failure, not an exception.
        bool RolledBack(Func<string, Task<ExportResult?>> reload, (string? Failure, string? Warning) redraw, out IReadOnlyList<string> warnings)
        {
            var stepUndo = new PreviewWriteUndo();
            PreviewModWriter.WriteInPlace([], [(Full(model), "Rollback Mod", model, [11])], null, stepUndo);
            warnings = [];
            try
            {
                warnings = PreviewModWriter.RollbackOnFailureAsync(stepUndo,
                    () => PreviewModWriter.ReloadAndRedrawAsync(["Rollback Mod"], reload, () => Task.FromResult(redraw))).GetAwaiter().GetResult();
            }
            catch (IOException) { }
            var back = File.ReadAllBytes(Full(model)).SequenceEqual(new byte[] { 1 });
            stepUndo.Restore();
            return back;
        }
        Task<ExportResult?> Reloaded(string _) => Task.FromResult<ExportResult?>(null);
        Task<ExportResult?> Refused(string _) => Task.FromResult<ExportResult?>(new ExportResult(false, "Penumbra rejected the mod (InvalidArgument)."));
        Require(RolledBack(Refused, (null, null), out _), "preview mods: a reload Penumbra refuses puts the model back");
        Require(RolledBack(Reloaded, ("The character could not be redrawn; redraw it in Penumbra.", null), out _),
            "preview mods: a failed redraw of the character puts the model back");
        Require(!RolledBack(Reloaded, (null, "Penumbra redraw failed for 1 owned object(s)."), out var soft) && soft.Count == 1,
            "preview mods: an owned object that wasn't redrawn is a warning and keeps the write");

        // Another writer changed meta.json after the write (a Studio save): putting the write back keeps that change and names the file.
        var changedUndo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Plan()], targets, null, changedUndo);
        var metaFile = Path.Combine(mod, "meta.json");
        var saved = JsonNode.Parse(File.ReadAllText(metaFile))!;
        saved["Name"] = "Rollback Mod Renamed";
        File.WriteAllText(metaFile, saved.ToJsonString());
        var studioSave = File.ReadAllBytes(metaFile);
        var leftChanged = changedUndo.Restore();
        Require(leftChanged.Count == 1 && leftChanged[0].Contains("meta.json", StringComparison.Ordinal) &&
                File.ReadAllBytes(metaFile).SequenceEqual(studioSave) && File.Exists(Full(added)) &&
                File.ReadAllBytes(Full(model)).SequenceEqual(new byte[] { 1 }) && File.ReadAllBytes(Full(texture)).SequenceEqual(new byte[] { 3 }),
            $"preview mods: a file changed since the write is left as it is and named, and the new files it maps stay ({string.Join(", ", leftChanged)})");
        File.WriteAllBytes(metaFile, metaBefore);
        File.Delete(Full(added));
        FixModActivation(testRoot);
    }

    /// <summary> A fix mod Penumbra won't add or enable is removed again and fails the apply, so its mod writes are put back. </summary>
    private static void FixModActivation(string testRoot)
    {
        string NewMod(string name)
        {
            var folder = Path.Combine(testRoot, "FixModActivation", name);
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "meta.json"),
                ModMetadata.CreateV4ModMetadata(name, "A", "", "", new JsonObject { ["Files"] = new JsonObject() }).ToJsonString());
            return folder;
        }
        Task<ExportResult?> AddRefused() => Task.FromResult<ExportResult?>(new ExportResult(false, "Penumbra rejected adding the mod (InvalidArgument)."));
        Task<ExportResult?> Added() => Task.FromResult<ExportResult?>(null);
        Task<ExportResult> Configured() => Task.FromResult(new ExportResult(true, "Applied."));
        Task<ExportResult> ConfigureRefused() => Task.FromResult(new ExportResult(false, "Penumbra rejected enabling the mod (CollectionMissing)."));
        string? Failure(string folder, Func<Task<ExportResult?>> add, Func<Task<ExportResult>> configure, Func<Task<PenumbraApiEc>> delete)
        {
            try
            {
                PreviewModWriter.ActivateNewModAsync(folder, ModMetadata.ReadModStableIdentifierForRegression(folder) ?? Guid.Empty, true,
                    add, configure, delete).GetAwaiter().GetResult();
                return null;
            }
            catch (IOException e) { return e.Message; }
        }

        var notAdded = NewMod("Skin Seam Fix - A");
        var notAddedError = Failure(notAdded, AddRefused, Configured, () => Task.FromResult(PenumbraApiEc.ModMissing));
        Require(notAddedError is not null && !Directory.Exists(notAdded),
            $"preview mods: a fix mod Penumbra didn't add fails the apply and its folder is deleted ({notAddedError})");

        var notEnabled = NewMod("Skin Seam Fix - B");
        var deleted = false;
        var notEnabledError = Failure(notEnabled, Added, ConfigureRefused, () =>
        {
            deleted = true;
            Directory.Delete(notEnabled, true);
            return Task.FromResult(PenumbraApiEc.Success);
        });
        Require(notEnabledError is not null && deleted && !Directory.Exists(notEnabled),
            $"preview mods: a fix mod Penumbra didn't enable fails the apply and is deleted in Penumbra ({notEnabledError})");

        var kept = NewMod("Skin Seam Fix - C");
        var keptError = Failure(kept, Added, ConfigureRefused, () => Task.FromResult(PenumbraApiEc.UnknownError));
        Require(keptError is not null && keptError.Contains("Skin Seam Fix - C", StringComparison.Ordinal) && Directory.Exists(kept),
            $"preview mods: a fix mod Penumbra won't delete is kept and named ({keptError})");

        var preview = NewMod("Skin Seam Preview - A");
        var previewWarnings = PreviewModWriter.ActivateNewModAsync(preview, Guid.Empty, false, AddRefused, Configured,
            () => Task.FromResult(PenumbraApiEc.Success)).GetAwaiter().GetResult();
        Require(previewWarnings.Count == 1 && Directory.Exists(preview),
            "preview mods: a preview mod Penumbra didn't add is kept, with a warning");
    }

    /// <summary> A new material added beside a model in its mod, mapped by every option that maps the model and no other. </summary>
    private static void MaterialBesideModel(string testRoot)
    {
        const string model = "chara/human/c0801/obj/face/f0002/model/c0801f0002_fac.mdl";
        const string material = "chara/human/c0801/obj/face/f0002/material/mt_c0801f0002_fac_a.mtrl";
        var mod = Path.Combine(testRoot, "FaceAnchorMod");
        if (Directory.Exists(mod))
            Directory.Delete(mod, true);
        var modelFile = Path.Combine(mod, "face", model.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(modelFile)!);
        File.WriteAllBytes(modelFile, [1]);
        var mapped = "face\\" + model.Replace('/', '\\');
        JsonObject Option(string name, string? file) => new()
        {
            ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = name,
            ["Files"] = file is null ? new JsonObject() : new JsonObject { [model] = file },
        };
        var meta = ModMetadata.CreateV4ModMetadata("Face Mod", "A", "", "", new JsonObject { ["Files"] = new JsonObject() });
        meta["Groups"] = new JsonArray
        {
            new JsonObject
            {
                ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString("D"), ["Name"] = "Face",
                ["Options"] = new JsonArray { Option("A", mapped), Option("B", mapped), Option("None", null) },
            },
        };
        File.WriteAllText(Path.Combine(mod, "meta.json"), meta.ToJsonString());
        var plan = PreviewModWriter.PlanFileAdditions(mod, "Face Mod", modelFile, model, [(material, [2, 3])], "Check the face again");
        Require(plan.Entries.Count == 2 && plan.Files.Single().RelativePath == "face/" + material,
            "preview mods: a new material goes beside the model, for the two options that map the model");
        PreviewModWriter.CommitFileAdditions(plan, null);
        var options = JsonNode.Parse(File.ReadAllText(Path.Combine(mod, "meta.json")))!["Groups"]![0]!["Options"]!.AsArray();
        var expected = "face\\" + material.Replace('/', '\\');
        Require(File.ReadAllBytes(Path.Combine(mod, "face", material.Replace('/', '\\'))).SequenceEqual(new byte[] { 2, 3 }) &&
                (string?)options[0]!["Files"]![material] == expected && (string?)options[1]!["Files"]![material] == expected &&
                options[2]!["Files"]![material] is null,
            "preview mods: the new material is written and mapped in every option that maps the model, and no other");

        // The other way round: a model added beside the material, which the options now map.
        var materialFile = Path.Combine(mod, "face", material.Replace('/', '\\'));
        var otherModel = "chara/human/c0801/obj/face/f0003/model/c0801f0003_fac.mdl";
        var beside = PreviewModWriter.PlanFileAdditions(mod, "Face Mod", materialFile, material, [(otherModel, [4])], "Check the face again");
        Require(beside.Entries.Count == 2 && beside.Files.Single().RelativePath == "face/" + otherModel,
            "preview mods: a new model goes beside the material, for the options that map the material");
    }
}
