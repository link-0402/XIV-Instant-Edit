using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// What <see cref="ItemRemoval.Apply"/> took out of the mod, the operation that backed it up, and the
/// options a group took with it (<see cref="Gone"/>) or moved up (<see cref="Moved"/>, see <see cref="ModProject.ForgetOptions"/>).
/// <see cref="Unrecorded"/>: why the backup list couldn't be saved, or null.
/// </summary>
internal sealed record ItemRemovalResult(int Files, int Manipulations, int Groups, int Deleted, BackupEntry Backup,
    IReadOnlyCollection<OptionRef> Gone, IReadOnlyDictionary<OptionRef, OptionRef> Moved, Exception? Unrecorded = null);

/// <summary>
/// Takes an item out of an open mod in one write of meta.json: its file entries, its metadata entries
/// and its part toggle group, with what was set up here for them. Files nothing uses any more are
/// deleted. meta.json and those files are backed up first, as one operation named after the item.
/// </summary>
internal static class ItemRemoval
{
    /// <summary>
    /// The files an item takes with it: the keys of its compile as read and those its saves set, but
    /// none another item as read makes, or points a material at.
    /// </summary>
    public static List<(OptionRef Option, string GamePath)> FilesOf(LiveCompile? baseline, IEnumerable<(OptionRef Option, string GamePath)> applied,
        IEnumerable<LiveCompile> others)
    {
        var shared = new HashSet<string>(StringComparer.Ordinal);
        var pointed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in others)
        {
            shared.UnionWith(other.Files.Keys);
            foreach (var recipe in other.Files.Values)
                foreach (var tex in recipe.Authored?.Textures ?? [])
                    if (tex.IsShared)
                        pointed.Add(PathNormalizer.GamePath(tex.SharedGamePath));
        }

        var files = new Dictionary<string, (OptionRef Option, string GamePath)>(StringComparer.Ordinal);
        var places = (baseline?.Files.Values.Select(r => (OptionRef.Parse(r.Option), r.GamePath)) ?? []).Concat(applied);
        foreach (var (option, gamePath) in places)
        {
            var path = PathNormalizer.GamePath(gamePath);
            var key = WriteConflict.KeyFor(option, path);
            if (!shared.Contains(key) && !pointed.Contains(path))
                files.TryAdd(key, (option, path));
        }
        return files.Values.ToList();
    }

    /// <summary>Throws, with nothing changed, when the backup can't be made or meta.json can't be written.</summary>
    public static ItemRemovalResult Apply(ModProject project, ModBackupStore backups, string cacheRoot, string itemName,
        IReadOnlyList<(OptionRef Option, string GamePath)> files, IReadOnlyList<(OptionRef Option, string Identity)> manipulations,
        IReadOnlyList<string> groupIds, IReadOnlyCollection<AddedItem>? added)
    {
        var folder = project.FolderPath;
        project.RefreshFromDisk();
        var rels = files.Select(f => project.Meta.TryGetFile(f.Option, f.GamePath, out var rel) ? rel : null).OfType<string>()
            .Where(rel => !PathNormalizer.IsAbsolute(rel) && PathNormalizer.IsSafeRel(rel))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        using var operation = backups.Begin(folder, ModBackupStore.IdOf(folder), $"Remove {itemName}", cacheRoot);
        operation.KeepMeta();
        foreach (var rel in rels)
            if (File.Exists(PathNormalizer.ToDiskPath(folder, rel)))
                operation.Keep(rel);

        int removedFiles = 0, removedMeta = 0, removedGroups = 0;
        var gone = new List<OptionRef>();
        var origin = new Dictionary<OptionRef, OptionRef>();   // each option moved by a group going, by its address before the edit
        project.EditStructure(meta =>
        {
            foreach (var (option, gamePath) in files)
                if (meta.RemoveFile(option, gamePath))
                    removedFiles++;
            foreach (var (option, identity) in manipulations)
                if (meta.RemoveManipulation(option, identity))
                    removedMeta++;

            // Groups last: one addressed by position moves the options after it up.
            OptionRef Original(OptionRef now) => origin.TryGetValue(now, out var was) ? was : now;
            foreach (var id in groupIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (meta.FindGroupView(id) is not { } view)
                    continue;
                var options = view.FileSets.Select(o => o.Ref).ToList();
                if (!meta.RemoveGroup(id, out var shifted))
                    continue;
                removedGroups++;
                gone.AddRange(options.Select(Original));
                var next = new Dictionary<OptionRef, OptionRef>();
                foreach (var (now, after) in shifted)
                    next[after] = Original(now);
                foreach (var (now, was) in origin)
                    if (!shifted.ContainsKey(now) && !options.Contains(now))
                        next.TryAdd(now, was);
                origin = next;
            }
        });
        var moved = origin.Where(p => p.Key != p.Value).ToDictionary(p => p.Value, p => p.Key);

        // What was set up here for them goes too. A removal set up here stays: without it the next
        // update would put the entry back.
        var fileKeys = files.Select(f => WriteConflict.KeyFor(f.Option, PathNormalizer.GamePath(f.GamePath))).ToHashSet(StringComparer.Ordinal);
        var metaKeys = manipulations.Select(m => ModMetaMerger.ManipulationKey(m.Option, m.Identity)).ToHashSet(StringComparer.Ordinal);
        var sidecar = project.Sidecar;
        sidecar.Replacements.RemoveAll(r => !r.Removes && fileKeys.Contains(WriteConflict.KeyFor(OptionRef.Parse(r.Option), PathNormalizer.GamePath(r.GamePath))));
        sidecar.Manipulations.RemoveAll(e => !e.Removes && metaKeys.Contains(ModMetaMerger.ManipulationKey(OptionRef.Parse(e.Option), e.Identity)));
        sidecar.OwnedGroups.RemoveAll(g => groupIds.Contains(g.Id, StringComparer.OrdinalIgnoreCase));
        if (added != null)
            sidecar.AddedItems.RemoveAll(added.Contains);
        project.MarkSidecarDirty();
        if (gone.Count > 0 || moved.Count > 0)   // a part toggle group has no options with files of its own, but the ones after it move up
            project.ForgetOptions(gone, moved, Array.Empty<string>());

        // The files left unused. Those an update wrote are deleted by the next update, as stale.
        var referenced = project.Meta.ReferencedRelKeys();
        var written = sidecar.Ledger.Files.Concat(StudioProjectStore.LoadLedger(folder)?.Files ?? [])
            .Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet(StringComparer.Ordinal);
        var inUse = project.RelKeysInUse(readDisk: true);
        int deleted = 0;
        foreach (var rel in rels)
        {
            var key = PathNormalizer.RelKey(rel);
            if (referenced.Contains(key))
                operation.Forget(rel);
            else if (written.Contains(key))
                operation.Pending(rel);
            else if (inUse.Contains(key))
                operation.Forget(rel);
            else
            {
                try
                {
                    var path = PathNormalizer.ToDiskPath(folder, rel);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    operation.Forget(rel);   // left as it was
                }
            }
        }
        if (deleted > 0)
            FileRetry.DeleteEmptyDirectories(folder);
        operation.OptionsMoved(moved);
        var unrecorded = operation.CommitDone();
        return new ItemRemovalResult(removedFiles, removedMeta, removedGroups, deleted, operation.Entry, gone, moved, unrecorded);
    }
}
