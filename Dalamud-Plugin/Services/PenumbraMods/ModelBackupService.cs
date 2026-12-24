using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using static InstantEdit.Services.PenumbraMods.FrameworkThread;
using static InstantEdit.Services.PenumbraMods.ModelFileWriter;
using static InstantEdit.Services.PenumbraMods.ModOptionGroups;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// The managed backups of a source model: restoring one over the model, with the EST entries, hair
/// skeleton and race export changes it carries, and clearing them.
/// </summary>
internal sealed class ModelBackupService
{
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly SemaphoreSlim _exportGate;
    private readonly ModelBackupStore _backups;
    private readonly SourceMods _sources;
    private readonly ModActivation _activation;
    private readonly ModelFileWriter _writer;
    private readonly EstEntryService _est;
    private readonly RaceExportService _race;
    private readonly HairSkeletonService _hair;

    public ModelBackupService(IFramework framework, IPluginLog log, SemaphoreSlim exportGate, ModelBackupStore backups,
        SourceMods sources, ModActivation activation, ModelFileWriter writer, EstEntryService est, RaceExportService race,
        HairSkeletonService hair)
    {
        _framework = framework;
        _log = log;
        _exportGate = exportGate;
        _backups = backups;
        _sources = sources;
        _activation = activation;
        _writer = writer;
        _est = est;
        _race = race;
        _hair = hair;
    }

    /// <summary>
    /// Restore a timestamped MDL backup beside an authorized source model; with <paramref name="backupHash"/>, only while the backup
    /// still has that hash.
    /// </summary>
    public async Task<ExportResult> RestoreSourceBackupAsync(
        string sourceModDirectory,
        string sourceFilePath,
        string? sourceModRootPath,
        string? targetRelativePath,
        string sourceGamePath,
        string backupName,
        string backupTargetId,
        Guid? sourceModStableId = null,
        string? backupHash = null)
    {
        if (!IsSafeModName(sourceModDirectory) || !IsSafeGamePath(sourceGamePath) ||
            !IsSafeLocalModelPath(sourceFilePath) || !TryGetBackupOriginal(backupName, out var originalName))
            return new ExportResult(false, ResultCode.InvalidRestore, "The backup restore request is invalid.");

        await _exportGate.WaitAsync().ConfigureAwait(false);
        string? committedTarget = null;
        try
        {
            var resolved = await _sources.ResolveSourceModTargetAsync(
                sourceModDirectory,
                sourceFilePath,
                sourceModRootPath,
                targetRelativePath,
                sourceModStableId).ConfigureAwait(false);
            if (resolved.Target is null)
                return new ExportResult(
                    false,
                    resolved.Code,
                    resolved.Error ?? "The original Penumbra mod is no longer available.");

            if (!string.Equals(Path.GetExtension(originalName), ".mdl", StringComparison.OrdinalIgnoreCase))
                return new ExportResult(false, ResultCode.InvalidRestore, "The backup target is invalid.");
            if (targetRelativePath is null)
                return new ExportResult(false, ResultCode.BackupUnavailable, "Backup storage is unavailable.");
            // Not the import's old name once another mod has it: those backups are that mod's.
            var names = ModelBackupStore.NamesOf(sourceModDirectory, resolved.Target.Directory, resolved.Target.Folder);
            if (BackedUpModel(_backups, resolved.Target.Folder, names, targetRelativePath,
                    sourceGamePath, backupTargetId) is not { } effectiveRelativePath)
                return new ExportResult(false, ResultCode.InvalidBackupTarget, "This backup doesn't belong to this import.");
            var targetPath = effectiveRelativePath == targetRelativePath
                ? resolved.Target.FilePath
                : Path.GetFullPath(Path.Combine(resolved.Target.Folder, effectiveRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            var parent = Path.GetDirectoryName(targetPath)!;
            var backupPath = _backups.Resolve(backupTargetId, backupName);
            if (!string.Equals(Path.GetFileName(targetPath), originalName, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(backupPath).Length == 0)
                return new ExportResult(false, ResultCode.BackupMissing, "The backup doesn't match this model.");
            if (HasReparsePointInPath(resolved.Target.Folder, parent) ||
                (File.Exists(backupPath) && (File.GetAttributes(backupPath) & FileAttributes.ReparsePoint) != 0) ||
                (File.Exists(targetPath) && (File.GetAttributes(targetPath) & FileAttributes.ReparsePoint) != 0))
                return new ExportResult(false, ResultCode.DestinationUnsafe, "The backup path contains an unsupported link.");
            if (!ModelBackupStore.IsWhole(backupPath, backupHash))
                return new ExportResult(false, ResultCode.BackupMissing, ModelBackupStore.Damaged(effectiveRelativePath));

            // The hair's EST entries go with the model both ways: the backup taken of the
            // current file keeps today's, and the restored backup's own are put back.
            JsonObject? currentEst = null;
            try
            {
                currentEst = _est.CaptureEstState(resolved.Target.Folder, resolved.Target.Directory, effectiveRelativePath);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                _log.Warning(e, "Could not read the EST entries to keep with the pre-restore backup.");
            }
            var restoredEst = _backups.ReadEstState(backupPath);
            // The hair skeleton goes with the model the same way.
            var currentHairSkeleton = _hair.TryCaptureState(resolved.Target.Folder, resolved.Target.Directory, effectiveRelativePath);
            var restoredHairSkeleton = _backups.ReadHairSkeletonState(backupPath);
            // A race export's restore point also undoes what the export changed in the mod's options.
            var raceState = _backups.ReadRaceState(backupPath);
            var writeError = _writer.RestoreModelBackup(targetPath, backupPath, names[0], effectiveRelativePath, currentEst,
                currentHairSkeleton);
            if (writeError is not null)
                return new ExportResult(false, ResultCode.RestoreWriteFailed, writeError);
            committedTarget = targetPath;
            _backups.Share(names, effectiveRelativePath);

            var warnings = new List<string>();
            if (restoredEst is not null)
            {
                try
                {
                    warnings.AddRange(_est.RestoreEstState(resolved.Target.Folder, resolved.Target.Directory, restoredEst));
                }
                catch (Exception e)
                {
                    _log.Error(e, "Could not restore the backup's EST entries.");
                    warnings.Add($"The backup's EST entries could not be restored: {e.Message}");
                }
            }
            if (restoredHairSkeleton is not null)
                warnings.AddRange(_hair.TryRestoreState(
                    resolved.Target.Folder, resolved.Target.Directory, effectiveRelativePath, restoredHairSkeleton));
            if (raceState is not null)
            {
                try
                {
                    // An export from before the mod folder was renamed kept the race's model under the old name.
                    if (ModJson.JsonString(raceState["raceFile"]) is { } raceFile)
                        _backups.Share(names, raceFile);
                    warnings.AddRange(_race.UndoRaceExport(resolved.Target.Folder, resolved.Target.Directory, raceState));
                }
                catch (Exception e)
                {
                    _log.Error(e, "Could not undo the race export's option changes.");
                    warnings.Add($"The race model's options could not be restored: {e.Message}");
                }
            }

            var reloadError = await _framework.RunOnFrameworkThread(
                () => _activation.ReloadModOnFramework(resolved.Target.Directory)).ConfigureAwait(false);
            if (reloadError is not null)
                warnings.Add(reloadError.Message);
            else
            {
                var redrawWarning = await _framework.RunOnFrameworkThread(
                    _activation.RedrawPlayerOwnedEntitiesOnFramework).ConfigureAwait(false);
                if (redrawWarning is not null)
                    warnings.Add(redrawWarning);
            }

            var code = warnings.Count == 0 ? ResultCode.BackupRestored : ResultCode.BackupRestoredWithWarnings;
            var message = warnings.Count == 0
                ? $"Restored {originalName} and reloaded {resolved.Target.Directory}."
                : $"Restored {originalName} with {warnings.Count} warning(s).";
            return new ExportResult(true, code, message, warnings, targetPath);
        }
        catch (Exception e)
        {
            _log.Error(e, "Failed to restore a model backup.");
            if (committedTarget is not null)
                return new ExportResult(
                    true,
                    ResultCode.BackupRestoredWithWarnings,
                    $"Restored {originalName}, but follow-up steps failed.",
                    [$"Follow-up steps failed: {e.Message}"],
                    committedTarget);
            return new ExportResult(false, ResultCode.RestoreFailed, $"Failed to restore the model backup: {e.Message}");
        }
        finally
        {
            _exportGate.Release();
        }
    }

    public async Task<ExportResult> ClearManagedBackupsAsync(
        string sourceModDirectory, string sourceFilePath, string? sourceModRootPath,
        string? targetRelativePath, string sourceGamePath, string backupTargetId,
        Guid? sourceModStableId = null)
    {
        if (targetRelativePath is null)
            return new ExportResult(false, ResultCode.BackupUnavailable, "Backup storage is unavailable.");
        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var resolved = await _sources.ResolveSourceModTargetAsync(
                sourceModDirectory, sourceFilePath, sourceModRootPath, targetRelativePath, sourceModStableId).ConfigureAwait(false);
            if (resolved.Target is null)
                return new ExportResult(false, resolved.Code, resolved.Error ?? "The source mod is unavailable.");
            var names = ModelBackupStore.NamesOf(sourceModDirectory, resolved.Target.Directory, resolved.Target.Folder);
            if (BackedUpModel(_backups, resolved.Target.Folder, names, targetRelativePath,
                    sourceGamePath, backupTargetId) is not { } relativePath)
                return new ExportResult(false, ResultCode.InvalidBackupTarget, "This backup doesn't belong to this import.");
            // Under each of the mod folder's names (see Share), or they would be back with the next one.
            foreach (var name in names)
                _backups.Clear(_backups.Describe(name, relativePath).Id);
            return new ExportResult(true, ResultCode.BackupsCleared, "Backups cleared.");
        }
        catch (Exception error)
        {
            return new ExportResult(false, ResultCode.BackupClearFailed, error.Message);
        }
        finally
        {
            _exportGate.Release();
        }
    }

    /// <summary>
    /// The mod-relative model whose backups <paramref name="backupTargetId"/> names, under any of the mod folder's
    /// <paramref name="directories"/> (<see cref="ModelBackupStore.NamesOf"/>): the import's own (<paramref name="targetRelativePath"/>), or
    /// one an option has at the game path. Null when it's neither.
    /// </summary>
    internal static string? BackedUpModel(ModelBackupStore backups, string modFolder, IReadOnlyList<string> directories, string targetRelativePath,
        string sourceGamePath, string backupTargetId)
    {
        bool Names(string relative) => directories.Any(directory => backups.Describe(directory, relative).Id == backupTargetId);
        if (Names(targetRelativePath))
            return targetRelativePath;
        // Options that share one model file share its backups, so any of them will do.
        return ReadVariantTargets(modFolder, sourceGamePath).SelectMany(group => group.Options)
            .Select(option => option.ModelPath).FirstOrDefault(Names);
    }
}
