using System.Globalization;
using InstantEdit.Models;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Services.PreviewMods;
using InstantEdit.Services.TextureCompression;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Services.History;

/// <summary>
/// The undoer for each source, each going through its feature's own restore. The features' services are reached through delegates the
/// plugin wires, so this stays Dalamud-free. No undoer writes to the history: the runner marks and trims the entries.
/// </summary>
internal static class HistoryUndoers
{
    /// <remarks>Without <paramref name="heels"/> a Heels row goes back as a plain preview save, and so do body parts without <paramref name="bodyParts"/>.</remarks>
    public static IReadOnlyDictionary<HistorySource, IHistoryUndoer> Build(PreviewUndoer preview, ModelUndoer model, TextureSessionUndoer textureSession,
        CompressionUndoer compression, RefitUndoer refit, AnimationUndoer animation, ModBrowserUndoer modBrowser, SoundLibraryUndoer soundLibrary,
        PhysicsUndoer physics, HeelsUndoer? heels = null, BodyPartsUndoer? bodyParts = null)
        => new Dictionary<HistorySource, IHistoryUndoer>
    {
        [HistorySource.TextureSession] = textureSession,
        [HistorySource.TextureCopy] = preview,
        [HistorySource.TextureVariant] = preview,
        [HistorySource.Compression] = compression,
        [HistorySource.Refit] = refit,
        [HistorySource.Material] = preview,
        [HistorySource.NeckSeam] = preview,
        [HistorySource.SkinSeam] = preview,
        [HistorySource.FaceAsymmetry] = preview,
        [HistorySource.Heels] = (IHistoryUndoer?)heels ?? preview,
        [HistorySource.Animation] = animation,
        [HistorySource.AnimationBatch] = animation,
        [HistorySource.ModelImport] = model,
        [HistorySource.RaceExport] = model,
        [HistorySource.SizesExport] = model,
        [HistorySource.ModBrowser] = modBrowser,
        [HistorySource.ImportedBackup] = new ImportedUndoer(preview, model),
        [HistorySource.SoundLibrary] = soundLibrary,
        [HistorySource.Physics] = physics,
        [HistorySource.BodyParts] = (IHistoryUndoer?)bodyParts ?? preview,
    };

    /// <summary>The Mod Browser's own Restore put back operation <paramref name="entryId"/>: its history row is undone too.</summary>
    public static void MarkModBrowserRestored(HistoryLog history, Guid entryId, DateTimeOffset at)
    {
        var record = entryId.ToString("N");
        if (history.Entries.FirstOrDefault(entry => entry.State == HistoryState.Done && entry.Source == HistorySource.ModBrowser && entry.Record == record) is { } found)
            history.MarkUndone(found.Id, at);
    }

    /// <summary>
    /// The Physics window's own Undo took back <paramref name="edit"/>: its history row is undone too. The planner can't tell for a save whose
    /// file was there before it, as nothing it lists changes.
    /// </summary>
    public static void MarkPhysicsUndone(HistoryLog history, PhysicsOwnerEdit edit, DateTimeOffset at)
    {
        var record = HistoryEntries.PhysicsRecord(edit);
        if (history.Entries.FirstOrDefault(entry => entry.State == HistoryState.Done && entry.Source == HistorySource.Physics && entry.Record == record) is { } found)
            history.MarkUndone(found.Id, at);
    }

    internal static bool HasBackup(HistoryFile file) => file.BackupName.Length > 0 && file.BackupTargetId.Length > 0;

    /// <summary>A file a preview-family save added to its mod: nothing was there before it, so it has no backup.</summary>
    internal static bool IsAdded(HistoryFile file) => file.BeforeHash.Length == 0 && !HasBackup(file) && file.BackupPath.Length == 0;

    internal static string NoBackup(HistoryFile file) => $"No backup for {Path.GetFileName(file.RelativePath)}.";

    internal static void Warn(ICollection<string>? warnings, IEnumerable<string>? items)
    {
        if (warnings is null || items is null)
            return;
        foreach (var item in items)
            warnings.Add(item);
    }
}

/// <summary>
/// Preview-family saves (materials, seams, face asymmetry, heels, texture copies and variants, imported backups of other files): each
/// file is put back from its managed backup through the preview writer's restore, which reloads the mods and redraws the player. It
/// never compares the file's hash, so overwriting a file changed since needs nothing more. A row's files the save added to a mod
/// (<see cref="HistoryUndoers.IsAdded"/>) are taken back after the others are restored, through <paramref name="undoAdded"/> (given the
/// save's time; it reloads and redraws once it changed anything), so a failure there leaves only a mapped file too many; both checks
/// (<paramref name="checkAdded"/> for them) run before either writes.
/// </summary>
/// <remarks><paramref name="restore"/> and <paramref name="undoAdded"/> return their warnings.</remarks>
internal sealed class PreviewUndoer(Func<IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>, Task> check,
    Func<IReadOnlyList<(PreviewSource Source, ManagedBackup Backup)>, Task<IReadOnlyList<string>>> restore, Func<string, string> hashOf,
    Func<IReadOnlyList<HistoryFile>, Task>? checkAdded = null,
    Func<IReadOnlyList<HistoryFile>, DateTimeOffset, Task<IReadOnlyList<string>>>? undoAdded = null) : IHistoryUndoer
{
    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        var (added, replaced) = Split(entry.Files);
        if (replaced.Count > 0)
            await CheckFilesAsync(replaced, entry.LastAt).ConfigureAwait(false);
        if (added.Count > 0)
            await (checkAdded ?? throw new IOException(HistoryUndoers.NoBackup(added[0])))(added).ConfigureAwait(false);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var (added, replaced) = Split(entry.Files);
        var undo = added.Count == 0 ? null : undoAdded ?? throw new IOException(HistoryUndoers.NoBackup(added[0]));
        if (replaced.Count > 0)
            await RestoreFilesAsync(replaced, entry.LastAt, warnings).ConfigureAwait(false);
        if (undo is not null)
            HistoryUndoers.Warn(warnings, await undo(added, entry.LastAt).ConfigureAwait(false));
    }

    private static (List<HistoryFile> Added, List<HistoryFile> Replaced) Split(IReadOnlyList<HistoryFile> files)
        => (files.Where(HistoryUndoers.IsAdded).ToList(), files.Where(file => !HistoryUndoers.IsAdded(file)).ToList());

    /// <summary>Every backup resolves and every mod is registered; writes nothing.</summary>
    internal Task CheckFilesAsync(IReadOnlyList<HistoryFile> files, DateTimeOffset at) => check(Pairs(files, at));

    internal async Task RestoreFilesAsync(IReadOnlyList<HistoryFile> files, DateTimeOffset at, ICollection<string>? warnings)
        => HistoryUndoers.Warn(warnings, await restore(Pairs(files, at)).ConfigureAwait(false));

    /// <summary>The preview writer's view of each file, as it is now, with its backup (made about <paramref name="at"/>).</summary>
    private List<(PreviewSource Source, ManagedBackup Backup)> Pairs(IReadOnlyList<HistoryFile> files, DateTimeOffset at)
    {
        var pairs = new List<(PreviewSource, ManagedBackup)>();
        foreach (var file in files)
        {
            if (!HistoryUndoers.HasBackup(file))
                throw new IOException(HistoryUndoers.NoBackup(file));
            var source = new PreviewSource
            {
                GamePath = file.GamePath,
                ActualPath = file.FullPath,
                State = ResourceSourceState.LoadedMod,
                ModName = file.ModName.Length > 0 ? file.ModName : file.ModDirectory,
                ModDirectory = file.ModDirectory,
                ModRootPath = Path.Combine(file.ModRoot, file.ModDirectory),
                RelativePath = file.RelativePath.Replace('\\', '/'),
                ModStableId = file.ModStableId,
                Sha256 = hashOf(file.FullPath),
                BackupSha256 = file.BeforeHash,
            };
            pairs.Add((source, new ManagedBackup(file.BackupTargetId, file.BackupName, at)));
        }
        return pairs;
    }
}

/// <summary>
/// A Heels offset fix: put back as a preview save is, with the heels service told around the write, whichever button started it, so its
/// automatic fix leaves the model alone. <paramref name="busy"/> says why the service can't take an undo now (a fix runs), null when it can.
/// <paramref name="starting"/> takes the service for the write (it throws while a fix runs) and gives back what ends that, told whether the
/// files went back and the restore's warnings; it is called once whatever happens.
/// </summary>
internal sealed class HeelsUndoer(PreviewUndoer files, Func<string?> busy,
    Func<IReadOnlyList<HistoryFile>, Action<bool, IReadOnlyList<string>>> starting) : IHistoryUndoer
{
    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        if (busy() is { } reason)
            throw new InvalidOperationException(reason);
        return files.CheckFilesAsync(entry.Files, entry.LastAt);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var ended = starting(entry.Files);
        var restored = new List<string>();
        var undone = false;
        try
        {
            await files.RestoreFilesAsync(entry.Files, entry.LastAt, restored).ConfigureAwait(false);
            undone = true;
        }
        finally
        {
            ended(undone, restored);
            HistoryUndoers.Warn(warnings, restored);
        }
    }
}

/// <summary>
/// Added body parts: the models are put back as a preview save is, then the on/off options the save gave their mods go
/// (<paramref name="removeToggles"/>, given the row's record; it returns warnings). The service is told around it as <see cref="HeelsUndoer"/>'s is.
/// </summary>
internal sealed class BodyPartsUndoer(PreviewUndoer files, Func<string?> busy, Func<HistoryEntry, Action<bool, IReadOnlyList<string>>> starting,
    Func<string, Task<IReadOnlyList<string>>> removeToggles) : IHistoryUndoer
{
    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        if (busy() is { } reason)
            throw new InvalidOperationException(reason);
        return files.CheckFilesAsync(entry.Files, entry.LastAt);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var ended = starting(entry);
        var restored = new List<string>();
        var undone = false;
        try
        {
            await files.RestoreFilesAsync(entry.Files, entry.LastAt, restored).ConfigureAwait(false);
            undone = true;
            // Options without their parts do nothing, so one that stays is a warning, not a failed undo.
            if (entry.Record.Length > 0)
                restored.AddRange(await removeToggles(entry.Record).ConfigureAwait(false));
        }
        finally
        {
            ended(undone, restored);
            HistoryUndoers.Warn(warnings, restored);
        }
    }
}

/// <summary>What <see cref="ModelUndoer"/> hands the model backup restore for one file.</summary>
/// <param name="ModFolder">The mod's own folder, which the restore takes as the source mod's root.</param>
/// <param name="BackupHash">What the backup must still hash to; "" when the history doesn't know.</param>
internal sealed record ModelRestore(string ModDirectory, string FilePath, string ModFolder, string RelativePath, string GamePath, string BackupName,
    string BackupTargetId, Guid? ModStableId, string BackupHash = "");

/// <summary>
/// Model exports (Blender imports, race and sizes exports, imported model backups): each backed-up file through the model backup restore,
/// whose message comes back when it fails (null when it went through) and which adds its warnings to the list it is handed. A race
/// export's race file has no backup of its own: restoring the restore point puts it back.
/// </summary>
internal sealed class ModelUndoer(Func<ModelRestore, ICollection<string>?, Task<string?>> restore, Func<ModelRestore, Task<string?>> registered) : IHistoryUndoer
{
    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        // An entry that restores nothing would read as undone with every file as it was.
        if (await CheckFilesAsync(entry.Source, entry.Files).ConfigureAwait(false) == 0)
            throw new IOException(entry.Files.Count > 0 ? HistoryUndoers.NoBackup(entry.Files[0]) : "Nothing to undo.");
    }

    public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
        => RestoreFilesAsync(entry.Source, entry.Files, warnings);

    /// <summary>Refuses as <see cref="Restores"/> does, and when a file's mod is no longer registered (<paramref name="registered"/>'s reason); how many files it restores.</summary>
    internal async Task<int> CheckFilesAsync(HistorySource source, IReadOnlyList<HistoryFile> files)
    {
        var restores = Restores(source, files);
        foreach (var file in restores)
            if (await registered(file).ConfigureAwait(false) is { } error)
                throw new IOException(error);
        return restores.Count;
    }

    internal async Task RestoreFilesAsync(HistorySource source, IReadOnlyList<HistoryFile> files, ICollection<string>? warnings)
    {
        foreach (var file in Restores(source, files))
            if (await restore(file, warnings).ConfigureAwait(false) is { } error)
                throw new IOException(error);
    }

    /// <summary>The restores the files take; throws the refusal for a file that can't be put back this way.</summary>
    internal static IReadOnlyList<ModelRestore> Restores(HistorySource source, IReadOnlyList<HistoryFile> files)
    {
        var restores = new List<ModelRestore>();
        foreach (var file in files)
        {
            if (!HistoryUndoers.HasBackup(file))
            {
                if (source == HistorySource.RaceExport || file.BeforeHash.Length == 0)
                    continue;
                throw new IOException(HistoryUndoers.NoBackup(file));
            }
            // Imported backups lack the game path the restore checks the model against.
            if (source == HistorySource.ImportedBackup && file.GamePath.Length == 0)
                throw new InvalidOperationException("Use Blender's Backups panel to restore this.");
            restores.Add(new ModelRestore(file.ModDirectory, file.FullPath, Path.Combine(file.ModRoot, file.ModDirectory), file.RelativePath, file.GamePath,
                file.BackupName, file.BackupTargetId, file.ModStableId, file.BeforeHash));
        }
        return restores;
    }
}

/// <summary>An imported backup row: its models as model backups, every other file as a preview save.</summary>
internal sealed class ImportedUndoer(PreviewUndoer preview, ModelUndoer model) : IHistoryUndoer
{
    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        var (models, others) = Split(entry);
        await model.CheckFilesAsync(entry.Source, models).ConfigureAwait(false);
        if (others.Count > 0)
            await preview.CheckFilesAsync(others, entry.LastAt).ConfigureAwait(false);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var (models, others) = Split(entry);
        await model.RestoreFilesAsync(entry.Source, models, warnings).ConfigureAwait(false);
        if (others.Count > 0)
            await preview.RestoreFilesAsync(others, entry.LastAt, warnings).ConfigureAwait(false);
    }

    private static (List<HistoryFile> Models, List<HistoryFile> Others) Split(HistoryEntry entry)
    {
        static bool IsModel(HistoryFile file) => string.Equals(Path.GetExtension(file.RelativePath), ".mdl", StringComparison.OrdinalIgnoreCase);
        return (entry.Files.Where(IsModel).ToList(), entry.Files.Where(file => !IsModel(file)).ToList());
    }
}

/// <summary>
/// A texture session's row, taken back to before one of its saves. A live session whose file still holds its last save goes back
/// through its own restore (Undo replace for a drop it can still undo), so the session follows; otherwise (the session is gone, or
/// its file changed since) the file is put back from that save's backup as a preview save is. Which of the two is decided when the
/// undo runs: the runner checks every operation before any is undone. The session's restore normalises a texture's mip table, so a
/// backup that changes under that (<paramref name="keepsBytes"/> false, in practice a mod's own file the plugin didn't write) is put
/// back byte for byte instead, and the session conflicts on its next save.
/// </summary>
internal sealed class TextureSessionUndoer(Func<Guid, TextureEditSession?> session, Func<Guid, bool> claimed, Func<Guid, TextureVersion?, Task> restoreVersion,
    Func<Guid, Task> undoReplace, Func<TextureEditSession, bool> canUndoReplace, Func<HistorySave, bool> keepsBytes, PreviewUndoer files,
    Func<string, string> hashOf) : IHistoryUndoer
{
    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        var (id, target, file) = Target(entry, save);
        var live = session(id);
        if (live is not null && claimed(id))
            throw new InvalidOperationException(TextureEditService.ClaimedMessage + ".");
        // A save with no backup was over the captured original, which only a session that can take the restore keeps.
        if (target.BackupName.Length == 0)
        {
            if (live is null || !CanRestore(live, file))
                throw new IOException(HistoryUndoers.NoBackup(file));
            return;
        }
        await files.CheckFilesAsync([file], target.At).ConfigureAwait(false);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var (id, target, file) = Target(entry, save);
        if (session(id) is { } live && Follows(live, file) && (target.BackupName.Length == 0 || keepsBytes(target)))
        {
            if (target.Replaced && live.Replacement is { } drop && string.Equals(drop.Hash, target.AfterHash, StringComparison.OrdinalIgnoreCase) && canUndoReplace(live))
                await undoReplace(id).ConfigureAwait(false);
            else
                await restoreVersion(id, target.BackupName.Length == 0 ? null : new TextureVersion { Backup = target.BackupName }).ConfigureAwait(false);
            return;
        }
        await files.RestoreFilesAsync([file], target.At, warnings).ConfigureAwait(false);
    }

    /// <summary>The session can take the restore itself: nothing stops its saves, and its file is where the row's is and holds its last save.</summary>
    private bool Follows(TextureEditSession live, HistoryFile file)
        => CanRestore(live, file) &&
           live.LastCommittedHash.Length > 0 && string.Equals(hashOf(live.TargetFile), live.LastCommittedHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>What holds for the whole run: nothing stops the session's saves, and its file is where the row's is.</summary>
    private static bool CanRestore(TextureEditSession live, HistoryFile file)
        => !live.Conflict && !live.NeedsMod && live.PendingCopy is null &&
           string.Equals(Path.GetFullPath(live.TargetFile), Path.GetFullPath(file.FullPath), StringComparison.OrdinalIgnoreCase);

    /// <summary>The session, the save to go back to before, and the row's file with that save's backup.</summary>
    private static (Guid Id, HistorySave Target, HistoryFile File) Target(HistoryEntry entry, int? save)
    {
        var index = save ?? 0;
        if (entry.Files.Count == 0 || index < 0 || index >= entry.Saves.Count)
            throw new InvalidOperationException("That save isn't in the history.");
        if (!Guid.TryParseExact(entry.Record, "N", out var id))
            throw new InvalidOperationException("The history entry is damaged.");
        var target = entry.Saves[index];
        return (id, target, entry.Files[0] with { BeforeHash = target.BeforeHash, BackupTargetId = target.BackupTargetId, BackupName = target.BackupName });
    }
}

/// <summary>A compression run through the compression service's restore of that run; an imported row (no run id) by its own files.</summary>
/// <remarks><paramref name="refusal"/> (run, the row's files) says why the restore would refuse before writing: the list can't be written, or the
/// run's records (those files' records, for an imported row) are no longer listed; null when it wouldn't.</remarks>
internal sealed class CompressionUndoer(Func<Guid, bool, Task<CompressionRestore>> restoreRun, Func<IReadOnlyList<string>, bool, Task<CompressionRestore>> restoreFiles,
    Func<Guid, IReadOnlyList<string>, string?> refusal) : IHistoryUndoer
{
    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        if (refusal(Run(entry), Files(entry)) is { } reason)
            throw new InvalidOperationException(reason);
        return Task.CompletedTask;
    }

    private static List<string> Files(HistoryEntry entry) => entry.Files.Select(file => file.FullPath).ToList();

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var run = Run(entry);
        // Every record from before runs had ids shares the empty id: restoring by it would restore them all.
        var result = run == Guid.Empty
            ? await restoreFiles(Files(entry), overwrite).ConfigureAwait(false)
            : await restoreRun(run, overwrite).ConfigureAwait(false);
        Throw(result, warnings);
    }

    private static Guid Run(HistoryEntry entry)
        => Guid.TryParseExact(entry.Record, "N", out var run) ? run : throw new InvalidOperationException("The history entry is damaged.");

    /// <summary>Adds the restore's warnings, then throws the first file that wasn't put back.</summary>
    internal static void Throw(CompressionRestore result, ICollection<string>? warnings)
    {
        HistoryUndoers.Warn(warnings, result.Warnings);
        if (result.Failed.Count > 0)
            throw new IOException(result.Failed[0]);
        if (result.Changed.Count > 0)
            throw new IOException($"{result.Changed[0]} has changed since.");
    }
}

/// <summary>A refit group through the compression service's restore of the group refit at that time.</summary>
/// <remarks><paramref name="refusal"/> says why the restore would refuse before writing (the list can't be written, the group is gone); null when it wouldn't.</remarks>
internal sealed class RefitUndoer(Func<DateTimeOffset, bool, Task<CompressionRestore>> restoreGroup, Func<DateTimeOffset, string?> refusal) : IHistoryUndoer
{
    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        if (refusal(Refit(entry)) is { } reason)
            throw new InvalidOperationException(reason);
        return Task.CompletedTask;
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
        => CompressionUndoer.Throw(await restoreGroup(Refit(entry), overwrite).ConfigureAwait(false), warnings);

    private static DateTimeOffset Refit(HistoryEntry entry)
        => DateTimeOffset.TryParseExact(entry.Record, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : throw new InvalidOperationException("The history entry is damaged.");
}

/// <summary>
/// What preparing the open clips for one step's undo gives back: whether they have read the undo back since (<see cref="Settled"/>), and,
/// once they have, what the layers the step carried back onto them as unsaved edits are for a later step of the same run (<see cref="Carried"/>,
/// null when it carried none): given that step's entry, the drop of those layers when they are all that stops it, else null. The drop gives
/// back what puts the layers back as unsaved edits, for a step whose undo doesn't go through.
/// </summary>
internal sealed record OpenClipsUndoing(Func<bool> Settled, Func<Func<HistoryEntry, Func<Action>?>?>? Carried = null);

/// <summary>
/// An animation save or a Save every actor batch, through the animation editor's own Undo last save. <paramref name="refusal"/> says why
/// it can't (null when it can); <paramref name="start"/> starts the undo, null while the editor is busy; <paramref name="undone"/> says
/// whether the save's journal (every save of the batch) is undone; <paramref name="status"/> is the editor's message when it isn't.
/// <paramref name="openBlock"/> is the Timeline's reason to refuse (an open clip it wrote has unsaved changes or a save running; null when none).
/// Everything that reads or changes the editor or the Timeline runs through <paramref name="thread"/> (the game thread): the checks, the
/// preparing and the start in one visit. <paramref name="start"/> calls the <see cref="Action"/> it is given, which
/// prepares the open clips to read again (<paramref name="undoing"/>), only once it will start the job.
/// After the job the step waits, a frame at a time up to <paramref name="settleTimeout"/>, until the open clips have settled.
/// Within one run (<see cref="IHistoryRunScope"/>) the layers a step carried back onto an open clip go when a later step reads that clip
/// again and they are all that stops it: a chain over a layered save finishes. Outside a run, and from an earlier run, nothing is dropped.
/// A step that dropped layers and then doesn't undo (its job fails or never starts) puts them back once its clips have settled.
/// </summary>
internal sealed class AnimationUndoer(IGameThread thread, Func<HistoryEntry, string?> refusal, Func<HistoryEntry, string?> openBlock,
    Func<HistoryEntry, OpenClipsUndoing> undoing, Func<HistoryEntry, Action, Task?> start, Func<HistoryEntry, bool> undone, Func<string> status,
    TimeSpan? settleTimeout = null)
    : IHistoryUndoer, IHistoryRunScope
{
    public const string WaitForSave = "Wait for the save to finish.";

    private readonly object _lock = new();
    // What the steps of the run in progress carried back onto open clips; null outside a run.
    private List<Func<HistoryEntry, Func<Action>?>>? _carried;

    public void RunStarts()
    {
        lock (_lock)
            _carried = [];
    }

    public void RunEnds()
    {
        lock (_lock)
            _carried = null;
    }

    private Func<HistoryEntry, Func<Action>?>[] Carried()
    {
        lock (_lock)
            return _carried is null ? [] : [.. _carried];
    }

    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        // The planner never lets a changed animation file through; an undo by journal can't overwrite one.
        if (overwrite)
            throw new InvalidOperationException("An animation that changed since can't be overwritten.");
        if (await thread.Run(() => refusal(entry) ?? openBlock(entry)).ConfigureAwait(false) is { } reason)
            throw new InvalidOperationException(reason);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        OpenClipsUndoing? prepared = null;
        // What puts back the layers this step dropped, should its undo not go through; filled on the game thread as the job starts.
        var putBacks = new List<Action>();
        Task? job;
        try
        {
            // One visit: nothing is prepared (or dropped) unless every check passes and the job starts.
            job = await thread.Run(() =>
            {
                if (refusal(entry) is { } refused)
                    throw new InvalidOperationException(refused);
                // Layers an earlier step of this run carried back onto a clip this one reads again aren't the user's edits: when they are all
                // that stops this step, they go as its job starts. Each drop says so only after the same checks the open block makes.
                var drops = Carried().Select(carried => carried(entry)).OfType<Func<Action>>().ToList();
                if (drops.Count == 0 && openBlock(entry) is { } reason)
                    throw new InvalidOperationException(reason);
                return start(entry, () =>
                {
                    foreach (var drop in drops)
                        putBacks.Add(drop());
                    prepared = undoing(entry);
                });
            }).ConfigureAwait(false);
        }
        catch when (putBacks.Count > 0)
        {
            await PutBackAsync(prepared, putBacks).ConfigureAwait(false);
            throw;
        }
        if (job is null)
        {
            await PutBackAsync(prepared, putBacks).ConfigureAwait(false);
            throw new InvalidOperationException("Another animation job is running.");
        }
        await job.ConfigureAwait(false);
        // The open clips read the undo back over the next frames; the next step's check refuses while they are busy.
        var settled = await SettleAsync(prepared).ConfigureAwait(false);
        // What came back as unsaved edits is known only now, once the clips were read again.
        if (settled && prepared?.Carried is { } carried && await thread.Run(carried).ConfigureAwait(false) is { } kept)
            lock (_lock)
                _carried?.Add(kept);
        // The editor's job never throws: a failure is its status. The layers dropped for it come back on top of the file it left.
        var undid = await thread.Run(() =>
        {
            if (undone(entry))
                return true;
            foreach (var putBack in putBacks)
                putBack();
            return false;
        }).ConfigureAwait(false);
        if (!settled)
            throw new IOException(WaitForSave);
        if (!undid)
            throw new IOException(status());
    }

    /// <summary>Waits, a frame at a time up to the settle timeout, until the open clips have read the undo back; false when they didn't in time.</summary>
    private async Task<bool> SettleAsync(OpenClipsUndoing? prepared)
    {
        if (prepared is null)
            return true;
        var limit = settleTimeout ?? TimeSpan.FromSeconds(10);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!await thread.Run(prepared.Settled).ConfigureAwait(false))
        {
            if (clock.Elapsed > limit)
                return false;
            await thread.NextFrame().ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>A step that dropped layers and then never started puts them back, once its clips have read their file again.</summary>
    private async Task PutBackAsync(OpenClipsUndoing? prepared, List<Action> putBacks)
    {
        if (putBacks.Count == 0)
            return;
        await SettleAsync(prepared).ConfigureAwait(false);
        await thread.Run(() =>
        {
            foreach (var putBack in putBacks)
                putBack();
            return true;
        }).ConfigureAwait(false);
    }
}

/// <summary>The game's main thread, for work the editor and the Timeline only allow there.</summary>
internal interface IGameThread
{
    /// <summary>Runs <paramref name="work"/> on the game thread (at once when already there).</summary>
    Task<T> Run<T>(Func<T> work);

    /// <summary>Completes on the next frame.</summary>
    Task NextFrame();
}

/// <summary>
/// A Mod Browser operation through the Mod Browser's own restore, from the store's record of it. It raises no Restored: the runner marks the row.
/// As the Mod Browser's own Restore does, it first saves the mod's open editor (<paramref name="flush"/>, so its pending edits aren't written over the
/// restore) and asks for a new check of the mod afterwards (<paramref name="recheck"/>), both given the mod's folder. It refuses while an editor of
/// the mod still writes into it (<paramref name="busy"/>, given the mod's folder: why, or null when none does), at the check and again right before the restore.
/// With <paramref name="hold"/> the restore holds the mod's editors instead of that second look (why it can't, or null once held), until
/// <paramref name="release"/>, so nothing else writes into the mod while it runs. Once Penumbra renamed the mod's folder, the restore goes
/// where the history found the mod by its id (<see cref="HistoryUndo"/> hands over the row with its files there). A folder that holds another
/// mod by now is refused, and so is an operation one of whose kept copies is damaged. <paramref name="redraw"/> redraws the player once at the
/// end of a run or a redo that put back something only a redraw shows.
/// </summary>
internal sealed class ModBrowserUndoer(ModBackupStore store, Func<string> cacheRoot, IModReloader reloader, Action<string> flush, Action<string> recheck,
    Func<string, string?>? busy = null, Func<string, string?>? hold = null, Action<string>? release = null, Action? redraw = null) : IHistoryUndoer, IHistoryRunScope
{
    private int _redrawOwed;

    public void RunStarts() { }

    public void RunEnds()
    {
        if (Interlocked.Exchange(ref _redrawOwed, 0) != 0)
            redraw?.Invoke();
    }

    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        if (store.ReadOnly)
            throw new IOException(CacheFolderRules.UnavailableMessage);
        var operation = Operation(entry);
        var folder = Folder(operation, entry);
        // A restore into a folder that is gone would make it again.
        if (!Directory.Exists(folder))
            throw new IOException("The mod folder is missing.");
        RefuseOtherMod(operation, folder);
        var cache = CacheRoot();
        RefuseWhileBusy(folder);
        if (ModBackupStore.DamagedCopy(operation, folder, cache) is { } damaged)
            throw new IOException($"The backup of {Path.GetFileName(damaged.RelPath)} is damaged.");
        return Task.CompletedTask;
    }

    public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var operation = Operation(entry);
        var folder = Folder(operation, entry);
        RefuseOtherMod(operation, folder);
        var cache = CacheRoot();
        Finish(Held(operation, folder, () =>
        {
            var kept = store.KeepForRedo(operation, folder, cache);
            var result = store.Restore(operation.Id, folder, cache, reloader, overwrite, fromHistory: true);
            if (result is { Restored: > 0, Skipped.Count: 0 })
                store.NoteUndone(operation, kept);
            return result;
        }), warnings);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Does an undone operation again from what its undo kept (<see cref="ModBackupStore.Undone"/>), into the mod in <paramref name="folder"/>.
    /// Throws with the reason when it can't, or when only part of it could.
    /// </summary>
    public void Redo(BackupEntry redo, string folder, ICollection<string>? warnings = null)
    {
        if (store.ReadOnly)
            throw new IOException(CacheFolderRules.UnavailableMessage);
        if (!Directory.Exists(folder))
            throw new IOException("The mod folder is missing.");
        RefuseOtherMod(redo, folder);
        var cache = CacheRoot();
        if (ModBackupStore.DamagedCopy(redo, folder, cache) is { } damaged)
            throw new IOException($"The backup of {Path.GetFileName(damaged.RelPath)} is damaged.");
        try { Finish(Held(redo, folder, () => store.Redo(redo, folder, cache, reloader)), warnings); }
        finally { RunEnds(); }
    }

    /// <summary>What <see cref="PenumbraModMeta.ShownOnRedraw"/> says of the mod now, and the files at such paths; nothing when meta.json can't be read.</summary>
    private static (List<string> Shown, HashSet<string> Files) Drawn(string folder)
    {
        try
        {
            var meta = PenumbraModMeta.Load(folder);
            return (meta.ShownOnRedraw(), meta.AllFiles().Where(f => ResourceKinds.NeedsRedraw(f.GamePath)).Select(f => PathNormalizer.RelKey(f.RelPath)).ToHashSet());
        }
        catch (Exception)
        {
            return ([], []);   // never in the way of the restore
        }
    }

    /// <summary>Restores with the mod's editors saved and held, and has the mod checked again.</summary>
    private RestoreResult Held(BackupEntry operation, string folder, Func<RestoreResult> restore)
    {
        flush(folder);
        if (hold is null)
            RefuseWhileBusy(folder);
        else if (hold(folder) is { } reason)
            throw new InvalidOperationException(reason);
        RestoreResult result;
        try
        {
            var before = Drawn(folder);
            result = restore();
            var after = Drawn(folder);
            if (result.Restored > 0 && (!before.Shown.SequenceEqual(after.Shown) || operation.Files.Where(f => !result.Skipped.Contains(f.RelPath))
                    .Select(f => PathNormalizer.RelKey(f.RelPath)).Any(rel => before.Files.Contains(rel) || after.Files.Contains(rel))))
                Interlocked.Exchange(ref _redrawOwed, 1);
        }
        finally
        {
            if (hold is not null)
                release?.Invoke(folder);
        }
        recheck(folder);
        return result;
    }

    private static void Finish(RestoreResult result, ICollection<string>? warnings)
    {
        if (result.RecordError is not null)
            HistoryUndoers.Warn(warnings, ["The backup list couldn't be saved."]);
        if (result.Skipped.Count > 0)
            throw new IOException($"{Path.GetFileName(result.Skipped[0])} couldn't be restored.");
        if (result.Restored == 0)
            throw new IOException("Nothing was restored.");
        if (result.SetUpsError is { } error)
            throw new IOException($"The files are restored, but the mod's set-ups couldn't be saved: {error}");
    }

    private BackupEntry Operation(HistoryEntry entry)
        => Guid.TryParseExact(entry.Record, "N", out var id) && store.All.FirstOrDefault(operation => operation.Id == id) is { } found
            ? found
            : throw new InvalidOperationException("The backup record has expired.");

    /// <summary>The mod's folder now: the one the operation was made in, else where the row's files are (the history moves them after a rename).</summary>
    private static string Folder(BackupEntry operation, HistoryEntry entry)
        => Directory.Exists(operation.ModFolder) || entry.Files.Count == 0
            ? operation.ModFolder
            : Path.Combine(entry.Files[0].ModRoot, entry.Files[0].ModDirectory);

    /// <summary>The folder's name can have gone to another mod since (reinstalled, or renamed): that one never gets this one's files.</summary>
    private static void RefuseOtherMod(BackupEntry operation, string folder)
    {
        if (operation.ModId != Guid.Empty && ModBackupStore.IdOf(folder) is var now && now != Guid.Empty && now != operation.ModId)
            throw new IOException("This folder now holds another mod.");
    }

    private string CacheRoot() => BackupFolder.TryResolve(cacheRoot, out var problem) ?? throw new IOException(problem);

    private void RefuseWhileBusy(string modFolder)
    {
        if (busy?.Invoke(modFolder) is { } reason)
            throw new InvalidOperationException(reason);
    }
}

/// <summary>
/// A physics save into another mod, or a re-save into one of the builder's own mods, through the physics builder's own undo of its edit:
/// <paramref name="undo"/> points the mod's options back at the files they mapped before, reloads the mod and redraws the player, and gives
/// back its warnings. <paramref name="refusal"/> says why
/// that undo would refuse whatever the run undoes before it (null when nothing does): the runner checks every step first, and a newer step
/// can bring back what an older one needs. <paramref name="busy"/> says why the Physics window can't take one now (null when it can).
/// An into-mod save's undo goes by meta.json's mappings and writes no file, so overwriting a file changed since needs nothing more. A
/// re-save's undo also writes the version it replaced back from its copy when that file is gone or changed; the runner keeps a copy of a
/// changed file before it overwrites one.
/// </summary>
internal sealed class PhysicsUndoer(Func<PhysicsOwnerEdit, Task<string?>> refusal, Func<PhysicsOwnerEdit, Task<IReadOnlyList<string>>> undo,
    Func<string?>? busy = null) : IHistoryUndoer
{
    public async Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        var edit = Edit(entry);
        RefuseWhileBusy();
        if (await refusal(edit).ConfigureAwait(false) is { } reason)
            throw new IOException(reason);
    }

    public async Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        var edit = Edit(entry);
        RefuseWhileBusy();
        HistoryUndoers.Warn(warnings, await undo(edit).ConfigureAwait(false));
    }

    private static PhysicsOwnerEdit Edit(HistoryEntry entry)
        => HistoryEntries.PhysicsEditOf(entry) ?? throw new InvalidOperationException("The history entry is damaged.");

    private void RefuseWhileBusy()
    {
        if (busy?.Invoke() is { } reason)
            throw new InvalidOperationException(reason);
    }
}

/// <summary>What a Sound library save did to one file, read from its hashes.</summary>
internal enum SoundLibraryChange { Added, Overwritten, Removed, Unmapped }

/// <summary>
/// A Sound library save, taken back by meaning rather than by meta.json's bytes (Penumbra rewrites it, and later saves may have mapped
/// more since): each sound it wrote over gets its backup back, each one it removed comes back from its backup with its default-files
/// mapping, and each path it unmapped from a shared file gets its mapping back. Sounds it added stay, as other animations may play them
/// by now. <paramref name="modRoot"/> gives the library's folder as installed, null when it isn't; <paramref name="reload"/> has Penumbra
/// read the library again, once, after the undo. <paramref name="backupFolder"/> gives the Mod Browser's backup folder in the cache as
/// it is now, where a copy is named by its hash (so it is found after the cache folder moved); else the path the save recorded.
/// It refuses while the Sound library window saves the library (<paramref name="busy"/>, given its folder name: why, or null when it
/// doesn't), at the check and again right before the undo writes.
/// </summary>
internal sealed class SoundLibraryUndoer(Func<string, string?> modRoot, Action<string> reload, Func<string?>? backupFolder = null,
    Func<string, string?>? busy = null) : IHistoryUndoer
{
    /// <summary>Empty before: added. Empty after: removed. The same before and after: unmapped. Else written over.</summary>
    public static SoundLibraryChange KindOf(HistoryFile file) =>
        file.BeforeHash.Length == 0 ? SoundLibraryChange.Added
        : file.AfterHash.Length == 0 ? SoundLibraryChange.Removed
        : Same(file.BeforeHash, file.AfterHash) ? SoundLibraryChange.Unmapped
        : SoundLibraryChange.Overwritten;

    public Task CheckAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token)
    {
        RefuseWhileBusy(entry);
        _ = Steps(entry, overwrite);
        return Task.CompletedTask;
    }

    public Task UndoAsync(HistoryEntry entry, int? save, bool overwrite, CancellationToken token, ICollection<string>? warnings = null)
    {
        RefuseWhileBusy(entry);
        var (root, steps) = Steps(entry, overwrite);
        try
        {
            foreach (var step in steps.Where(step => step.Backup is not null))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(step.Path)!);
                Animations.AnimationJournalStore.WriteAtomic(step.Path, step.Backup!);
            }
            // In the default files, in one write of meta.json.
            var mappings = steps.Where(step => step.Map).Select(step => (step.File.GamePath, (string?)null, step.File.RelativePath)).ToList();
            if (mappings.Count > 0)
                PenumbraMods.ModMetadata.MapLibraryFiles(root, mappings);
        }
        finally
        {
            reload(entry.ModDirectory);
        }
        return Task.CompletedTask;
    }

    private void RefuseWhileBusy(HistoryEntry entry)
    {
        if (busy?.Invoke(entry.ModDirectory) is { } reason)
            throw new InvalidOperationException(reason);
    }

    /// <summary>One file the undo puts back: the backup's bytes to write (null when it holds them already), and whether its path is mapped again.</summary>
    private sealed record Step(HistoryFile File, string Path, byte[]? Backup, bool Map);

    /// <summary>
    /// What the undo writes, or the refusal: the library isn't installed or isn't FileVersion 4, the entry lists only added sounds, a file
    /// changed since the save (unless <paramref name="overwrite"/>), a backup is gone, a path the save took out is mapped to another file
    /// or holds another file, or the shared file a path was unmapped from is gone.
    /// </summary>
    private (string Root, List<Step> Steps) Steps(HistoryEntry entry, bool overwrite)
    {
        var library = entry.ModName.Length > 0 ? entry.ModName : entry.ModDirectory;
        var root = modRoot(entry.ModDirectory) ?? throw new IOException($"{library} isn't installed.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        try
        {
            lock (Studio.Services.Project.ModFiles.Gate)
                PenumbraMods.ModMetadata.LoadV4ModMetadata(root);
        }
        catch (InvalidDataException)
        {
            throw new IOException($"Open {library} in Penumbra once to update it.");
        }
        var files = entry.Files.Where(file => KindOf(file) != SoundLibraryChange.Added).ToList();
        if (files.Count == 0)
            throw new IOException("Nothing to undo.");
        var wanted = files.Select(file => Key(file.GamePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mapped = PenumbraMods.ModMetadata.MappedFilesWhere(root, path => wanted.Contains(Key(path)))
            .ToLookup(mapping => Key(mapping.GamePath), mapping => mapping.RelativePath, StringComparer.OrdinalIgnoreCase);

        var steps = new List<Step>();
        foreach (var file in files)
        {
            var kind = KindOf(file);
            var name = Path.GetFileNameWithoutExtension(file.GamePath);
            var path = Path.GetFullPath(Path.Combine(root, file.RelativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            if (!PathRules.IsPathWithin(path, root))
                throw new IOException($"{name} is outside the mod.");
            byte[]? backup = null;
            var current = HistoryImport.HashFile(path);
            if (kind != SoundLibraryChange.Unmapped && !Same(current, file.BeforeHash))
            {
                // A removed sound's file is back with other bytes (a sound added there since): that one is kept, overwrite or not.
                if (kind == SoundLibraryChange.Removed && current.Length > 0)
                    throw new IOException($"The path for {name} is already used in {library}.");
                if (!overwrite && !Same(current, file.AfterHash))
                    throw new IOException($"{name} has changed since.");
                backup = Backup(file);
            }
            var map = false;
            if (kind != SoundLibraryChange.Overwritten)
            {
                var maps = mapped[Key(file.GamePath)].ToList();
                if (maps.Any(other => !SameRelative(other, file.RelativePath)))
                    throw new IOException($"The path for {name} is already used in {library}.");
                map = maps.Count == 0;
            }
            steps.Add(new Step(file, path, backup, map));
        }
        // A path unmapped from a shared file maps back only to a file that is there, or one this undo puts back (its last path removed).
        foreach (var step in steps.Where(step => step.Map && KindOf(step.File) == SoundLibraryChange.Unmapped && !File.Exists(step.Path)))
            if (!steps.Any(other => other.Backup is not null && string.Equals(other.Path, step.Path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException($"{Path.GetFileNameWithoutExtension(step.File.GamePath)} is missing.");
        return (root, steps);
    }

    /// <summary>The backup's bytes, while they are what the file held before the save: by its hash in the cache as it is now, else where it was.</summary>
    private byte[] Backup(HistoryFile file)
    {
        string? folder = null;
        try { folder = backupFolder?.Invoke(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        foreach (var path in new[] { folder is null ? null : Path.Combine(folder, file.BeforeHash), file.BackupPath })
        {
            if (string.IsNullOrEmpty(path))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (Same(Animations.AnimationPap.Hash(bytes), file.BeforeHash))
                    return bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        throw new IOException(HistoryUndoers.NoBackup(file));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameRelative(string a, string b) =>
        string.Equals(a.Replace('\\', '/').Trim().TrimStart('/'), b.Replace('\\', '/').Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>A game path as meta.json's lookups compare it, for a lookup that ignores case.</summary>
    private static string Key(string gamePath) => gamePath.Replace('\\', '/');
}
