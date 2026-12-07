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
        Require(new PreviewApplyResult(["Skin", "Face"], 2, "Neck Seam Fix - A", 1, []).Describe("Neck seam fix applied") ==
                "Neck seam fix applied: wrote 2 files into Skin, Face (backups kept for 7 days); put 1 game file in the mod Neck Seam Fix - A." &&
                new PreviewApplyResult([], 0, null, 0, []).Describe("Neck seam fix applied") == "Nothing needed writing; the preview was removed.",
            "preview mods: applying reports what it wrote the way the neck seam always has");
        Require(new PreviewApplyResult(["Skin"], 1, null, 0, [], BackupDays: 30).Describe("Applied") ==
                "Applied: wrote 1 file into Skin (backups kept for 30 days).",
            "preview mods: the apply message names the backup days set in Settings");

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
        var backups = new ModelBackupStore(Path.Combine(testRoot, "HistoryBackups"));
        PreviewModWriter.FileAdditionPlan Plan() => PreviewModWriter.PlanFileAdditions(mod, modName, Full(material), material, [(added, [44])], "Open the material again");
        (string, string, string, byte[])[] targets = [(Full(model), modName, model, [11]), (Full(texture), modName, texture, [33])];
        var written = new Dictionary<string, byte[]> { [model] = [11], [texture] = [33], [added] = [44] };
        bool Untouched() => old.All(pair => File.ReadAllBytes(Full(pair.Key)).SequenceEqual(pair.Value));

        var changed = new List<HistoryFile>();
        var undo = new PreviewWriteUndo();
        PreviewModWriter.WriteInPlace([Plan()], targets, backups, undo, changed);
        bool Listed(string path) => changed.Count(file => file.RelativePath == path) == 1 && changed.Single(file => file.RelativePath == path) is var listed &&
                                    listed.ModDirectory == modName && string.Equals(listed.FullPath, Full(path), StringComparison.OrdinalIgnoreCase) &&
                                    listed.BeforeHash == PreviewSource.Hash(old[path]) && listed.AfterHash == PreviewSource.Hash(written[path]) &&
                                    listed.BackupTargetId == backups.Describe(modName, path).Id &&
                                    File.ReadAllBytes(backups.Resolve(listed.BackupTargetId, listed.BackupName)).SequenceEqual(old[path]);
        Require(changed.Count == 3 && Listed(model) && Listed(texture) && Listed(added) && changed.Single(file => file.RelativePath == added).GamePath == added,
            "preview mods: a write lists each file it replaced (an added file already there too) with its hashes and the backup that holds the old bytes");
        Require(undo.Restore().Count == 0 && changed.Count == 0 && Untouched(),
            "preview mods: a write put back (its fix mod failed) takes its files off the list");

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
