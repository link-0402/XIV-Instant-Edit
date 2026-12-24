using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using InstantEdit.Services.History;
using static InstantEdit.Services.PenumbraMods.ModPaths;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Writes an exported model over its file in a source mod, or a managed backup back over it, keeping a
/// managed backup of the file it replaces.
/// </summary>
internal sealed class ModelFileWriter
{
    private readonly ModelBackupStore _backups;

    public ModelFileWriter(ModelBackupStore backups)
    {
        _backups = backups;
    }

    /// <summary>
    /// Writes <paramref name="exportedFile"/> over <paramref name="targetFile"/>, first backing up a file already there when
    /// <paramref name="modDirectory"/> and <paramref name="targetRelativePath"/> are given. <paramref name="changed"/> gets the
    /// backed-up file once it is written over, for the history (its game path, mod name and id are the caller's to fill in).
    /// </summary>
    internal string? WriteModelToOriginalLocation(
        string modFolder,
        string targetFile,
        string exportedFile,
        string? modDirectory = null,
        string? targetRelativePath = null,
        JsonObject? estState = null,
        JsonObject? hairSkeletonState = null,
        ICollection<HistoryFile>? changed = null)
    {
        try
        {
            var fullTarget = Path.GetFullPath(targetFile);
            var parent = Path.GetDirectoryName(fullTarget);
            if (parent is null || !IsPathWithin(fullTarget, modFolder) ||
                !string.Equals(Path.GetExtension(fullTarget), ".mdl", StringComparison.OrdinalIgnoreCase) ||
                HasReparsePointInPath(modFolder, parent) ||
                (File.Exists(fullTarget) && (File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0))
                return "The original mod path isn't safe to write to.";

            Directory.CreateDirectory(parent);
            HistoryFile? replaced = null;
            if (modDirectory is not null && targetRelativePath is not null && File.Exists(fullTarget))
            {
                var beforeHash = changed is null ? null : TextureFiles.Hash(File.ReadAllBytes(fullTarget));
                var backup = _backups.Create(fullTarget, modDirectory, targetRelativePath);
                if (estState is not null)
                    _backups.WriteEstState(backup, estState);
                if (hairSkeletonState is not null)
                    _backups.WriteHairSkeletonState(backup, hairSkeletonState);
                if (beforeHash is not null)
                    replaced = BackedUpFile(modFolder, modDirectory, targetRelativePath, beforeHash,
                        TextureFiles.Hash(File.ReadAllBytes(exportedFile)), backup);
            }
            var temporary = Path.Combine(parent, $".instant-edit-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(exportedFile, temporary, true);
                File.Move(temporary, fullTarget, true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            if (replaced is not null)
                changed!.Add(replaced);

            return null;
        }
        catch (Exception e)
        {
            return $"Could not write the original model file: {e.Message}";
        }
    }

    /// <summary> A model file a write backed up, as the history keeps it; <paramref name="modFolder"/> is the mod's own folder. </summary>
    internal static HistoryFile BackedUpFile(string modFolder, string modDirectory, string relative, string beforeHash, string afterHash,
        string backup) => new()
    {
        ModDirectory = modDirectory,
        ModName = modDirectory,
        ModRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder))) ?? string.Empty,
        RelativePath = relative.Replace('\\', '/'),
        BeforeHash = beforeHash,
        AfterHash = afterHash,
        BackupTargetId = Path.GetFileName(Path.GetDirectoryName(backup)) ?? string.Empty,
        BackupName = Path.GetFileName(backup),
    };

    /// <summary>
    /// Adds one history entry for the files an export backed up (none: no entry), with the model's game path (for a file without
    /// its own) and the mod's name and id. A history that can't take it is warned about: the export it records already went through.
    /// </summary>
    internal static void AddToHistory(HistoryLog? history, HistorySource source, string label, IReadOnlyCollection<HistoryFile> files,
        string modFolder, string gamePath, Guid? modStableId, Action<Exception> warn)
    {
        if (history is null || files.Count == 0)
            return;
        // A meta.json that can't be read only costs the entry the mod's display name.
        string? name = null;
        try
        {
            if (ModMetadata.LoadV4ModMetadata(modFolder)["Name"] is JsonValue value && value.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text))
                name = text;
        }
        catch (Exception)
        {
            name = null;
        }
        try
        {
            history.Add(HistoryEntries.Model(source, label,
                [.. files.Select(file => file with
                {
                    GamePath = file.GamePath.Length > 0 ? file.GamePath : gamePath, ModName = name ?? file.ModDirectory, ModStableId = modStableId,
                })],
                DateTimeOffset.UtcNow));
        }
        catch (Exception e)
        {
            warn(e);
        }
    }

    /// <summary>
    /// Deletes model files an export just made, when the mod's options couldn't be pointed at them: left behind, they would keep their
    /// names from the next try. Only for files that weren't there before the export. False when one couldn't be deleted.
    /// </summary>
    internal static bool DeleteCreated(params IEnumerable<string> files)
    {
        var all = true;
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { all = false; }
        }
        return all;
    }

    internal string? RestoreModelBackup(
        string targetFile, string backupFile, string modDirectory, string targetRelativePath, JsonObject? estState = null,
        JsonObject? hairSkeletonState = null)
    {
        try
        {
            if (File.Exists(targetFile))
            {
                var backup = _backups.Create(targetFile, modDirectory, targetRelativePath);
                if (estState is not null)
                    _backups.WriteEstState(backup, estState);
                if (hairSkeletonState is not null)
                    _backups.WriteHairSkeletonState(backup, hairSkeletonState);
            }
            var temporary = Path.Combine(Path.GetDirectoryName(targetFile)!, $".instant-edit-restore-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(backupFile, temporary, false);
                File.Move(temporary, targetFile, true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            return null;
        }
        catch (Exception e)
        {
            return $"Could not restore the model backup: {e.Message}";
        }
    }

    internal static bool TryGetBackupOriginal(string? backupName, out string originalName)
    {
        originalName = "";
        if (string.IsNullOrWhiteSpace(backupName) || backupName.Length > 512 ||
            backupName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || backupName.Contains('/') || backupName.Contains('\\'))
            return false;
        var match = Regex.Match(
            backupName,
            @"^(?<original>.+\.mdl)\.\d{8}T\d{6}\.\d{6}Z\.bak$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success)
            originalName = match.Groups["original"].Value;
        else if (backupName.EndsWith(".mdl.bak", StringComparison.OrdinalIgnoreCase))
            originalName = backupName[..^4];
        else
            return false;
        return originalName.Length <= 255 && originalName is not ".mdl" and not "." and not "..";
    }
}
