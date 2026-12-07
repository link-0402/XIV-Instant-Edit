using System.Reflection;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Services;
using InstantEdit.Services.History;
using InstantEdit.Services.PenumbraMods;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Restoring a model backup adds nothing to the save history: a race export's restore point, put back the way
/// <see cref="ModelBackupService.RestoreSourceBackupAsync"/> puts it back, through a race service that holds the log.
/// </summary>
internal static class ModelHistoryScenarios
{
    private const string TopPath = "chara/equipment/e6001/model/c0201e6001_top.mdl";
    private const string RacePath = "chara/equipment/e6001/model/c0801e6001_top.mdl";

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "instant-edit-model-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            RestoringARaceExportAddsNoEntry(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* temp */ }
        }
    }

    private static void RestoringARaceExportAddsNoEntry(string root)
    {
        var mod = Path.Combine(root, "Ring Mod");
        Directory.CreateDirectory(Path.Combine(mod, "Files"));
        File.WriteAllText(Path.Combine(mod, "meta.json"), ModMetadata.CreateV4ModMetadata("Ring Mod", "", "", "", new JsonObject
        {
            ["Files"] = new JsonObject { [TopPath] = "Files/top.mdl", [RacePath] = "Files/miqo.mdl" },
            ["FileSwaps"] = new JsonObject(),
            ["Manipulations"] = new JsonArray(),
        }).ToJsonString());
        var imported = Path.Combine(mod, "Files", "top.mdl");
        var raceFile = Path.Combine(mod, "Files", "miqo.mdl");
        var exported = Path.Combine(root, "export.mdl");
        File.WriteAllText(imported, "imported model");
        File.WriteAllText(raceFile, "old race model");
        File.WriteAllText(exported, "new race model");

        var store = new ModelBackupStore(Path.Combine(root, "Config"));
        var writer = new ModelFileWriter(store);
        var history = new HistoryLog(null);
        var race = new RaceExportService(null!, DispatchProxy.Create<IPluginLog, QuietLog>(), new SemaphoreSlim(1, 1), null!, store, null!,
            null!, writer, null!, null!, history);

        // The export: its restore point, the race's model written, the mod's options, and its one entry.
        var planError = RaceExportService.PlanRaceModel(mod, TopPath, "Files/top.mdl", 801, 1, out var plan);
        var pointError = RaceExportService.CreateRaceRestorePoint(store, mod, "Ring Mod", imported, plan!, raceFile, exported, null, out var point,
            out _);
        Require(planError is null && pointError is null && writer.WriteModelToOriginalLocation(mod, raceFile, exported) is null,
            "model history: the race export is written");
        File.WriteAllText(Path.Combine(mod, "meta.json"), plan!.Meta.ToJsonString());
        ModelFileWriter.AddToHistory(history, HistorySource.RaceExport, "Race export", [point!], mod, TopPath, null, e => throw e);
        Require(history.Entries.Count == 1 && store.List("Ring Mod", "Files/miqo.mdl").Count == 1,
            "model history: the export is one entry, and the race's old model is backed up once");

        // The restore: the imported model from its restore point, then the export's changes undone.
        var backup = store.Resolve(point!.BackupTargetId, point.BackupName);
        Require(writer.RestoreModelBackup(imported, backup, "Ring Mod", "Files/top.mdl") is null &&
                race.UndoRaceExport(mod, "Ring Mod", store.ReadRaceState(backup)!).Count == 0,
            "model history: the restore point is restored");
        Require(File.ReadAllText(raceFile) == "old race model" && File.ReadAllText(imported) == "imported model" &&
                history.Entries.Single().Source == HistorySource.RaceExport,
            "model history: restoring a model backup puts the race's model back and adds no entry");
    }
}
