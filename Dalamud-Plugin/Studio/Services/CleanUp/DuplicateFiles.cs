using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.CleanUp;

/// <summary>Files with the same content, one of which is kept; <see cref="Others"/> are mapped to it and deleted.</summary>
internal sealed record DuplicateSet(string Keeper, IReadOnlyList<string> Others, long BytesFreed);

/// <summary>The duplicates a scan found and which sets are ticked (all, to begin with), added up when a tick changes.</summary>
internal sealed class DuplicateList
{
    private readonly HashSet<DuplicateSet> _unticked = new(ReferenceEqualityComparer.Instance);

    public DuplicateList(IReadOnlyList<DuplicateSet> sets, int skipped)
    {
        Sets    = sets;
        Skipped = skipped;
        Ticked  = sets;
        AddUp();
    }

    public IReadOnlyList<DuplicateSet> Sets { get; }

    /// <summary>How many files couldn't be opened, so weren't compared.</summary>
    public int Skipped { get; }

    public IReadOnlyList<DuplicateSet> Ticked { get; private set; }

    /// <summary>How many files the ticked sets lose, and how many bytes.</summary>
    public int Copies { get; private set; }
    public long BytesFreed { get; private set; }

    public bool IsTicked(DuplicateSet set) => !_unticked.Contains(set);

    public void Tick(DuplicateSet set, bool ticked)
    {
        if (ticked ? !_unticked.Remove(set) : !_unticked.Add(set))
            return;
        Ticked = Sets.Where(IsTicked).ToArray();
        AddUp();
    }

    private void AddUp()
    {
        Copies     = Ticked.Sum(set => set.Others.Count);
        BytesFreed = Ticked.Sum(set => set.BytesFreed);
    }
}

/// <summary>
/// Files a mod carries more than once: the same size, the same SHA-256, the same bytes. Every
/// mapping of a copy is pointed at the one kept (the shortest path), and the copies are deleted.
/// Files Instant Edit wrote and files a ui/ game path uses are never touched, nor kept for others. Mod Optimizer's
/// duplicate tools, rebuilt here. Dalamud-free.
/// </summary>
internal static class DuplicateFiles
{
    /// <summary><see cref="Scan"/>'s sets as a list to tick, with the number of files it skipped.</summary>
    public static DuplicateList Find(PenumbraModMeta meta, string folder, IReadOnlySet<string> ledgerRelKeys, CancellationToken token)
    {
        var skipped = 0;
        var sets = Scan(meta, folder, ledgerRelKeys, token, _ => skipped++);
        return new DuplicateList(sets, skipped);
    }

    /// <param name="skipped">Hears of each file that couldn't be opened; it is left out.</param>
    public static IReadOnlyList<DuplicateSet> Scan(PenumbraModMeta meta, string folder, IReadOnlySet<string> ledgerRelKeys, CancellationToken token,
        Action<string>? skipped = null)
    {
        var model = CheckModel.Build(meta, folder);
        var usable = model.Mappings.GroupBy(m => m.RelPath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.All(m => !m.Key.StartsWith("ui/", StringComparison.Ordinal)))
            .Select(group => group.First().RelPath)
            .ToList();

        var files = new List<(string RelPath, string Path, long Size)>();
        // "tex/a.tex" and "tex/./a.tex" are one file, not two copies.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relPath in usable)
        {
            try
            {
                var path = ModPaths.Resolve(folder, relPath);
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 0 && seen.Add(path))
                    files.Add((relPath, path, info.Length));
            }
            catch (ArgumentException) { }
        }

        var result = new List<DuplicateSet>();
        foreach (var sizeGroup in files.GroupBy(f => f.Size).Where(g => g.Count() > 1))
        {
            var hashed = new List<(string Hash, string Path, string RelPath)>();
            foreach (var file in sizeGroup)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    hashed.Add((Convert.ToHexString(SHA256.HashData(stream)), file.Path, file.RelPath));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped?.Invoke(file.RelPath);
                }
            }
            foreach (var hashGroup in hashed.GroupBy(h => h.Hash).Where(g => g.Count() > 1))
            {
                var pending = hashGroup.ToList();
                while (pending.Count > 1)
                {
                    var first = pending[0];
                    // The first is always taken off the list, also when it was opened by another program just now.
                    var equal = pending.Where(item => item == first || SharedEntries.SameBytesOrFalse(first.Path, item.Path)).ToList();
                    pending.RemoveAll(equal.Contains);
                    if (equal.Count < 2)
                        continue;
                    // Files this plugin wrote are never deleted, and never the copy kept: Instant Edit rewrites
                    // them in place on its next update, which would change every mapping pointed at them.
                    // The copies the user (or another tool) made are kept and removed among themselves.
                    var ordered = equal.Select(item => item.RelPath)
                        .Where(rel => !ledgerRelKeys.Contains(PathNormalizer.RelKey(rel)))
                        .OrderBy(rel => rel.Length).ThenBy(rel => rel, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    if (ordered.Length > 1)
                        result.Add(new DuplicateSet(ordered[0], ordered.Skip(1).ToArray(), sizeGroup.Key * (ordered.Length - 1)));
                }
            }
        }
        return result.OrderByDescending(set => set.BytesFreed).ToArray();
    }

    /// <param name="onOwnerThread">Runs an action on the thread that owns <paramref name="project"/>; inline when null.</param>
    public static async Task<CleanUpResult> ApplyAsync(ModProject project, IReadOnlyList<DuplicateSet> sets, ModBackupStore backups, string cacheRoot,
        IModReloader penumbra, StudioSettings settings, CancellationToken token, Func<Action, Task>? onOwnerThread = null)
    {
        Task OnOwner(Action action)
        {
            if (onOwnerThread is not null)
                return onOwnerThread(action);
            action();
            return Task.CompletedTask;
        }

        var folder = project.FolderPath;
        var name = project.FolderName;
        await PendingCleanup.RetryAsync(settings, _ => false, token, folder).ConfigureAwait(false);
        if (sets.Count == 0)
            return new CleanUpResult(0, 0, Array.Empty<string>(), 0, 0);

        // The sets must still be what the scan found: every copy used, none by a ui/ path, the same bytes.
        var model = CheckModel.Build(PenumbraModMeta.Load(folder), folder);
        var usages = model.Mappings.GroupBy(m => m.RelPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var replacement = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var set in sets)
            {
                var keeper = ModPaths.Resolve(folder, set.Keeper);
                if (!usages.TryGetValue(set.Keeper, out var keeperUses) || keeperUses.Any(m => m.Key.StartsWith("ui/", StringComparison.Ordinal)))
                    throw new IOException($"{set.Keeper} changed since the duplicates were found.");
                foreach (var other in set.Others)
                {
                    var path = ModPaths.Resolve(folder, other);
                    if (!usages.TryGetValue(other, out var uses) || uses.Any(m => m.Key.StartsWith("ui/", StringComparison.Ordinal)) || !File.Exists(path) || !FileLocations.SameBytes(keeper, path))
                        throw new IOException($"{other} changed since the duplicates were found.");
                    replacement[other] = set.Keeper;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return new CleanUpResult(0, 0, new[] { $"Nothing was changed: {ex.Message} Scan again." }, 0, 0);
        }

        var metaPath = Path.Combine(folder, PenumbraModMeta.FileName);
        using var operation = backups.Begin(folder, ModBackupStore.IdOf(folder), $"Removed {replacement.Count} duplicate files", cacheRoot);
        MetaFiles original;
        try
        {
            original = MetaFiles.Take(folder);
            operation.KeepMeta();
            foreach (var other in replacement.Keys)
                operation.Keep(other);
            await OnOwner(() => project.EditStructure(meta =>
            {
                foreach (var file in meta.AllFiles().ToArray())
                    if (replacement.TryGetValue(file.RelPath.Replace('\\', '/'), out var keeper))
                        meta.SetFile(file.Option, file.GamePath, file.RelPath.Contains('\\') ? keeper.Replace('/', '\\') : keeper);
            }, looksSame: true)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new CleanUpResult(0, 0, new[] { $"Nothing was changed: {ex.Message}" }, 0, 0);
        }

        // meta.json is written: from here on it goes to the end, and what changed is in the backups whatever happens.
        var keep = true;
        CleanUpResult? result = null;
        try
        {
            if (!penumbra.Reload(name) || !penumbra.IsPresent(name))
            {
                original.PutBack(folder);
                keep = false;   // the mod is as it was
                await OnOwner(() => project.RefreshFromDisk(force: true)).ConfigureAwait(false);
                penumbra.Reload(name);
                return new CleanUpResult(0, 0, new[] { "Penumbra rejected the new mappings, so meta.json was restored." }, 0, 0);
            }

            // Checked again after the rewiring: a copy some mapping still points at (one the rewiring
            // missed) stays, as does everything when meta.json can't be read.
            var used = UsedPaths(folder);
            int pending = 0, kept = 0;
            long freed = 0;
            foreach (var other in replacement.Keys)
            {
                var path = ModPaths.Resolve(folder, other);
                if (used is null || used.Contains(path))
                {
                    operation.Forget(other);
                    kept++;
                    continue;
                }
                var size = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (await FileRetry.DeleteAsync(path, CancellationToken.None).ConfigureAwait(false))
                {
                    freed += size;
                    continue;
                }
                PendingCleanup.Add(settings, folder, other, "A duplicate file was locked after its mappings were updated.");
                operation.Pending(other);
                pending++;
            }
            FileRetry.DeleteEmptyDirectories(folder);
            return result = new CleanUpResult(replacement.Count - kept, 0, Array.Empty<string>(), pending, freed);
        }
        finally
        {
            if (keep && operation.CommitDone() is not null && result is not null)
                result.Unrecorded = true;
        }
    }

    /// <summary>The files on disk the mod's meta.json points at, or null when it can't be read.</summary>
    private static HashSet<string>? UsedPaths(string folder)
    {
        if (PendingCleanup.ReferencedBy(folder) is not { } used)
            return null;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relPath in used)
        {
            try { paths.Add(ModPaths.Resolve(folder, relPath)); }
            catch (ArgumentException) { }
        }
        return paths;
    }
}
