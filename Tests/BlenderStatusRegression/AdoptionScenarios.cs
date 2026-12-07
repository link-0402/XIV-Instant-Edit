using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The mod editor keeps no link to a file outside the mod: files of the user's own are written into
/// the mod once, then their replacements are let go of. Afterwards the sidecar names no local file,
/// changing or deleting those files changes nothing, and the write's backup undoes it.
/// </summary>
internal static class AdoptionScenarios
{
    private const string Model = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string Added = "chara/equipment/e0001/model/c0201e0001_top.mdl";

    public static async Task RunAsync()
    {
        ModWriterScenarios.EnsureLog();
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-adoption-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await PickedFilesAreCopiedInOnce(root);
            await ASecondPickWritesOverTheCopy(root);
            await AFileNeverPointedAtIsPointedNextTime(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    /// <summary>A file replaced and one added from files of the user's own, written through the mod editor's session.</summary>
    private static async Task PickedFilesAreCopiedInOnce(string root)
    {
        var mod = Path.Combine(root, "Mods", "Picked Mod");
        Directory.CreateDirectory(Path.Combine(mod, "own"));
        File.WriteAllBytes(Path.Combine(mod, "own", "top.mdl"), [9, 9, 9, 9]);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 3,
            ["Name"]        = "Picked Mod",
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Model] = @"own\top.mdl" } },
        }.ToJsonString());
        var outside = Path.Combine(root, "My files");
        Directory.CreateDirectory(outside);
        var replaced = Path.Combine(outside, "top.mdl");
        var added    = Path.Combine(outside, "extra.mdl");
        File.WriteAllBytes(replaced, [1, 2, 3, 4]);
        File.WriteAllBytes(added, [5, 6, 7, 8]);
        var metaBefore = File.ReadAllText(Path.Combine(mod, "meta.json"));

        var (project, session) = Open(mod);
        session.SetReplacement(Model, OptionRef.Default, replaced, isNew: false);
        session.SetReplacement(Added, OptionRef.Default, added, isNew: true);
        session.Flush();
        Require(!File.ReadAllText(StudioProjectStore.PathIn(mod)).Contains(outside.Replace(@"\", @"\\")),
            "while it waits for its write, the sidecar names the picked files without their folder");

        var config = Path.Combine(root, "Config");
        var cache  = Path.Combine(root, "Cache");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(cache);
        var backups = new ModBackupStore(config);
        var request = Request(project, backups, cache);
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && report.Failed == 0, $"the picked files are written ({report.FatalError}{string.Join("; ", report.Entries.Select(e => e.Detail))})");

        // What ModSync does with a finished write of the open mod.
        project.AdoptLedger(report.NewLedger!);
        var adopted = session.AdoptWritten(request.Replacements);
        Require(adopted.Count == 2 && project.Sidecar.Replacements.Count == 0 && project.Sidecar.Ledger.Files.Count == 0,
            "written, both replacements are let go of with their ledger lines");
        bool linked = false;
        SourceLinks.Visit(project.Sidecar, (_, path) => { linked |= path.Length > 0 && !SourceLinks.IsInMod(path, mod); return path; });
        Require(!linked, "no file field of the sidecar reaches outside the mod");
        Require(!File.Exists(StudioProjectStore.PathIn(mod)) || !File.ReadAllText(StudioProjectStore.PathIn(mod)).Contains(":\\\\"),
            "and the sidecar on disk holds no absolute path");

        var meta = PenumbraModMeta.Load(mod);
        bool hasModel = meta.TryGetFile(OptionRef.Default, Model, out var modelRel);
        bool hasAdded = meta.TryGetFile(OptionRef.Default, Added, out var addedRel);
        Require(hasModel && hasAdded && !PathNormalizer.SameRel(modelRel, @"own\top.mdl")
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, modelRel)).SequenceEqual(new byte[] { 1, 2, 3, 4 })
                && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, addedRel)).SequenceEqual(new byte[] { 5, 6, 7, 8 }),
            $"the mod has a copy of each file ({modelRel}, {addedRel})");
        var files = Snapshot(mod);

        // The files of the user's own change, then go: nothing in the mod follows them.
        File.WriteAllBytes(replaced, [7, 7, 7, 7]);
        File.Delete(added);
        var reopened = ModProject.Load(mod);
        Require(reopened.Sidecar.Replacements.Count == 0, "opened again, the mod has nothing set up from those files");
        var again = await new WriteJob(Request(reopened, backups, cache)).Task;
        Require(again.FatalError == null && again.FilesWritten == 0 && again.Retracted == 0 && again.Deleted == 0 && !again.MetaWritten,
            $"the next update has nothing to write, take back or delete ({again.FilesWritten}, {again.Retracted}, {again.Deleted})");
        Require(Snapshot(mod).SequenceEqual(files), "and every file of the mod is as the first write left it");

        // Undo: the write's backup puts the mod back as it was.
        var entry = backups.For(mod).FirstOrDefault();
        Require(entry is { Label: "Changed 2 files" }, $"the write left a backup ({string.Join(", ", backups.For(mod).Select(e => e.Label))})");
        var restored = backups.Restore(entry!.Id, mod, cache, new FakeReloader());
        Require(restored.Skipped.Count == 0 && File.ReadAllText(Path.Combine(mod, "meta.json")) == metaBefore
                && !File.Exists(PathNormalizer.ToDiskPath(mod, modelRel)) && !File.Exists(PathNormalizer.ToDiskPath(mod, addedRel))
                && File.ReadAllBytes(Path.Combine(mod, "own", "top.mdl")).SequenceEqual(new byte[] { 9, 9, 9, 9 }),
            $"restoring it gives the mod its own file back and takes the copies out (skipped: {string.Join(", ", restored.Skipped)})");
    }

    /// <summary>A mod with its own model at <see cref="Model"/>, and a folder of the user's own files beside it.</summary>
    private static (string Mod, string Outside) ModWithOwnModel(string root, string name)
    {
        var mod = Path.Combine(root, "Mods", name);
        Directory.CreateDirectory(Path.Combine(mod, "own"));
        File.WriteAllBytes(Path.Combine(mod, "own", "top.mdl"), [9, 9, 9, 9]);
        File.WriteAllText(Path.Combine(mod, "meta.json"), new JsonObject
        {
            ["FileVersion"] = 3,
            ["Name"]        = name,
            ["DefaultData"] = new JsonObject { ["Files"] = new JsonObject { [Model] = @"own\top.mdl" } },
        }.ToJsonString());
        var outside = Path.Combine(root, name + " files");
        Directory.CreateDirectory(outside);
        return (mod, outside);
    }

    /// <summary>Picks a file for the model, writes it and lets it go, as the mod window does.</summary>
    private static async Task<WriteReport> PickAndWrite(ModProject project, ModSession session, string file, ModBackupStore backups, string cache)
    {
        session.SetReplacement(Model, OptionRef.Default, file, isNew: false);
        var request = Request(project, backups, cache);
        var report = await new WriteJob(request).Task;
        project.AdoptLedger(report.NewLedger!);
        project.RefreshFromDisk(force: true);
        session.AdoptWritten(request.Replacements);
        return report;
    }

    /// <summary>A second pick at the same place is written over the first one's copy, and undoing keeps what meta.json still needs.</summary>
    private static async Task ASecondPickWritesOverTheCopy(string root)
    {
        var (mod, outside) = ModWithOwnModel(root, "Second Pick");
        var first  = Path.Combine(outside, "first.mdl");
        var second = Path.Combine(outside, "second.mdl");
        File.WriteAllBytes(first, [1, 1, 1, 1]);
        File.WriteAllBytes(second, [2, 2, 2, 2]);
        var cache = Path.Combine(root, "Cache Second Pick");
        Directory.CreateDirectory(cache);
        var backups = new ModBackupStore(Path.Combine(root, "Config Second Pick"));
        var (project, session) = Open(mod);

        var one = await PickAndWrite(project, session, first, backups, cache);
        bool hasCopy = PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, Model, out var copy);
        Require(one.FatalError == null && hasCopy
                && project.Sidecar.AdoptedCopies.SingleOrDefault() is { } kept && PathNormalizer.SameRel(kept.RelPath, copy),
            "the first pick's copy is listed in the sidecar, by its place in the mod");
        var files = Snapshot(mod).Select(f => f.Rel).ToList();

        var two = await PickAndWrite(project, session, second, backups, cache);
        bool hasNow = PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, Model, out var now);
        Require(two.FatalError == null && two.Failed == 0 && hasNow
                && PathNormalizer.SameRel(now, copy) && File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, copy)).SequenceEqual(new byte[] { 2, 2, 2, 2 }),
            $"the second pick is written over that copy ({now}; {string.Join("; ", two.Entries.Select(e => e.Detail))})");
        Require(Snapshot(mod).Select(f => f.Rel).SequenceEqual(files), "and no other copy is left in the mod");

        var undoSecond = backups.For(mod).First();
        Require(undoSecond.Label == "Replaced c0101e0001_top.mdl", $"the second write has a backup of its own ({undoSecond.Label})");
        backups.Restore(undoSecond.Id, mod, cache, new FakeReloader());
        Require(File.ReadAllBytes(PathNormalizer.ToDiskPath(mod, copy)).SequenceEqual(new byte[] { 1, 1, 1, 1 }), "restoring it puts the first pick's copy back");

        // meta.json changed since the first write: undoing that one keeps the copy meta.json still points at.
        var metaPath = Path.Combine(mod, "meta.json");
        var edited = JsonNode.Parse(File.ReadAllText(metaPath))!;
        edited["Description"] = "changed elsewhere";
        File.WriteAllText(metaPath, edited.ToJsonString());
        var undoFirst = backups.For(mod).Last();
        var restored = backups.Restore(undoFirst.Id, mod, cache, new FakeReloader());
        Require(restored.Skipped.Contains("meta.json") && restored.Skipped.Any(s => PathNormalizer.SameRel(s, copy)) && File.Exists(PathNormalizer.ToDiskPath(mod, copy)),
            $"a copy the changed meta.json still points at is not deleted, and is listed as skipped ({string.Join(", ", restored.Skipped)})");
    }

    /// <summary>A file a write copied in but couldn't point meta.json at: the next write points it, though its pick is gone.</summary>
    private static async Task AFileNeverPointedAtIsPointedNextTime(string root)
    {
        var (mod, outside) = ModWithOwnModel(root, "Unpointed");
        Directory.CreateDirectory(Path.Combine(mod, "instant_edit"));
        byte[] copied = [3, 3, 3, 3];
        File.WriteAllBytes(Path.Combine(mod, "instant_edit", "top.mdl"), copied);
        var sidecar = new StudioProject();
        sidecar.Replacements.Add(new ResourceReplacement { GamePath = Model, SourcePath = Path.Combine(outside, "gone.mdl") });
        sidecar.Ledger.Files.Add(new LedgerFile
        {
            GamePath = Model, RelPath = @"instant_edit\top.mdl", OriginalRelPath = @"own\top.mdl", Intent = "copy:before",
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(copied)), EntryNotPointed = true,
        });
        StudioProjectStore.Save(mod, sidecar);

        var (project, session) = Open(mod);
        Require(project.Sidecar.Replacements.Count == 1, "opened, the set-up waiting for meta.json stays");
        var request = Request(project, new ModBackupStore(Path.Combine(root, "Config Unpointed")), Path.Combine(root, "Cache Unpointed"));
        var report = await new WriteJob(request).Task;
        Require(report.FatalError == null && PenumbraModMeta.Load(mod).TryGetFile(OptionRef.Default, Model, out var rel) && PathNormalizer.SameRel(rel, @"instant_edit\top.mdl"),
            $"the next write points meta.json at the copy, though its file is gone ({report.FatalError})");
        project.AdoptLedger(report.NewLedger!);
        session.AdoptWritten(request.Replacements);
        Require(project.Sidecar.Replacements.Count == 0 && project.Sidecar.Ledger.Files.Count == 0, "and then lets the set-up go");
    }

    /// <summary>The mod open in a session, as a mod window has it (without the plugin's host).</summary>
    internal static (ModProject Project, ModSession Session) Open(string mod)
    {
        var editor = (ModEditor)RuntimeHelpers.GetUninitializedObject(typeof(ModEditor));
        var project = ModProject.Load(mod);
        var session = new ModSession(editor);
        SetBacking(editor, nameof(ModEditor.Project), project);
        SetBacking(editor, nameof(ModEditor.Session), session);
        session.Attach(project);
        return (project, session);
    }

    private static void SetBacking(object target, string property, object value)
        => target.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>A write of the mod's set-ups, as <c>ModSession.CreateWriteRequest</c> takes it, with backups.</summary>
    private static WriteRequest Request(ModProject project, ModBackupStore backups, string cache)
    {
        var request = new WriteRequest
        {
            ModPath         = project.FolderPath,
            ModFolderName   = project.FolderName,
            Meta            = PenumbraModMeta.Load(project.FolderPath),
            PreviousLedger  = project.Sidecar.Ledger.Clone(),
            Sidecar         = StudioProjectStore.DeepClone(project.Sidecar),
            Backups         = backups,
            CacheRoot       = () => cache,
            PluginDirectory = Path.GetDirectoryName(project.FolderPath)!,
        };
        request.Replacements.AddRange(project.Sidecar.Replacements.Select(r => r.Clone()));
        return request;
    }

    /// <summary>Every file of the mod folder but the sidecar and meta.json's backup, with its bytes.</summary>
    private static List<(string Rel, string Sha)> Snapshot(string mod)
        => Directory.EnumerateFiles(mod, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(mod, f))
            .Where(r => r != StudioProject.FileName && !r.EndsWith(PenumbraModMeta.BackupSuffix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(r => (r, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(mod, r))))))
            .ToList();
}
