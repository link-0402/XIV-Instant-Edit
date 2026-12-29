using System.Globalization;

namespace InstantEdit.Services.History;

internal enum HistoryVerdict { Ready, NeedsChain, ChangedOutside, Refused, Expired, AlreadyUndone }

/// <summary>
/// What an undo of an entry takes: its <see cref="Steps"/> newest first, the last the entry asked for, and beside each in
/// <see cref="StepSaves"/> the save a texture row goes back to before (null for any other row); the files something else wrote since
/// (<see cref="Changed"/>); why it can't run (<see cref="Reason"/>); and the save asked for. <see cref="Operations"/> is the order the
/// undo runs in, newest first: a texture row whose saves fall around another step's write is taken back once per run of its saves.
/// </summary>
internal sealed record HistoryPlan(HistoryVerdict Verdict, IReadOnlyList<HistoryEntry> Steps, IReadOnlyList<int?> StepSaves,
    IReadOnlyList<HistoryUndoOp> Operations, IReadOnlyList<HistoryFile> Changed, string? Reason, int? Save);

/// <summary>One undo the runner does: the entry, and for a texture row the save to go back to before (null for any other row).</summary>
internal sealed record HistoryUndoOp(HistoryEntry Entry, int? Save);

/// <summary>Decides whether a history entry can be undone, and what else has to be undone first. Only reads, through its delegates. Dalamud-free.</summary>
internal static class HistoryPlanner
{
    /// <summary>
    /// The plan to undo entry <paramref name="id"/> of <paramref name="entries"/>; for a texture row, back to before its save
    /// <paramref name="save"/> (null: the original, before the first). <paramref name="hashOf"/> hashes a file by its full path, "" when
    /// it is absent. <paramref name="backupExists"/> says whether a step's file still has its backup; which store it looks in for each
    /// source is the caller's. Never throws on a missing file or backup: those read as a hash of "" or Expired.
    /// </summary>
    public static HistoryPlan Plan(IReadOnlyList<HistoryEntry> entries, Guid id, int? save, Func<string, string> hashOf,
        Func<HistoryEntry, HistoryFile, bool> backupExists)
    {
        if (entries.FirstOrDefault(entry => entry.Id == id) is not { } asked)
            return new HistoryPlan(HistoryVerdict.Refused, [], [], [], [], "Not in the history.", save);

        // A texture row goes back to before one of its saves: that save's before-hash and backup, and only what was written after it.
        Step first;
        if (asked.Source == HistorySource.TextureSession)
        {
            var index = save ?? 0;
            if (asked.Files.Count == 0 || index < 0 || index >= asked.Saves.Count)
                return new HistoryPlan(HistoryVerdict.Refused, [asked], [save], [], [], "That save isn't in the history.", save);
            first = TextureStep(asked, index);
        }
        else
            first = new Step(asked, asked.Files, asked.LastAt, null);
        if (asked.State == HistoryState.Undone)
            return new HistoryPlan(HistoryVerdict.AlreadyUndone, [asked], [first.Save], [], [], null, save);

        // Every Done entry written after a step that shares one of its files joins, until none does. A texture row joins from its first
        // save after that step, and goes further back when a step that joins later is older.
        var steps = new List<Step> { first };
        for (var joined = true; joined;)
        {
            joined = false;
            foreach (var entry in entries)
            {
                if (entry.State != HistoryState.Done || entry.Id == asked.Id)
                    continue;
                var paths = entry.Files.SelectMany(Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var sharing = steps.Where(step => step.Entry.Id != entry.Id && step.Files.SelectMany(Paths).Any(paths.Contains)).ToList();
                var listed = steps.FindIndex(step => step.Entry.Id == entry.Id);
                if (entry.Source == HistorySource.TextureSession)
                {
                    var from = entry.Saves.FindIndex(s => sharing.Any(step => s.At > step.Since));
                    if (from < 0 || entry.Files.Count == 0 || listed >= 0 && steps[listed].Save <= from)
                        continue;
                    if (listed >= 0)
                        steps[listed] = TextureStep(entry, from);
                    else
                        steps.Add(TextureStep(entry, from));
                    joined = true;
                }
                else if (listed < 0 && sharing.Any(step => entry.LastAt > step.Since))
                {
                    steps.Add(new Step(entry, entry.Files, entry.LastAt, null));
                    joined = true;
                }
            }
        }
        var ordered = steps.Skip(1).OrderByDescending(step => step.Entry.LastAt).Append(steps[0]).ToList();
        var result = ordered.Select(step => step.Entry).ToList();
        var stepSaves = ordered.Select(step => step.Save).ToList();

        // The undo order: every write newest first, a texture row's saves each at its time. A row's saves join the row's last operation
        // while nothing taken back since touched its file; else the row is taken back again, to before the older run.
        var operations = new List<(Step Step, int? Save)>();
        foreach (var (step, at, writeSave) in ordered.SelectMany(step => Writes(step).Select(write => (step, write.At, write.Save))).OrderByDescending(write => write.At))
        {
            var last = operations.FindLastIndex(op => op.Step.Entry.Id == step.Entry.Id);
            var paths = step.Files.SelectMany(Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (writeSave is not null && last >= 0 && !operations.Skip(last + 1).Any(op => op.Step.Files.SelectMany(Paths).Any(paths.Contains)))
                operations[last] = (step, writeSave);
            else
                operations.Add((step, writeSave));
        }
        var undoOps = operations.Select(op => new HistoryUndoOp(op.Step.Entry, op.Save)).ToList();

        // Every operation needs its backup: a texture row's of the save it goes back to before, each of any other row's files.
        foreach (var (step, opSave) in operations)
            foreach (var file in opSave is { } index ? TextureStep(step.Entry, index).Files : step.Files)
                if (file.BeforeHash.Length > 0 && HasBackup(step.Entry, file) && !backupExists(step.Entry, file))
                    return new HistoryPlan(HistoryVerdict.Expired, result, stepSaves, undoOps, [], "Backup expired", save);

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Current(string path) => hashes.TryGetValue(path, out var hash) ? hash : hashes[path] = hashOf(path);

        // A file the entry asked for left as it was (a restore point over an unchanged model) says nothing about whether it was undone.
        var told = first.Files.SelectMany(Effects).Where(effect => !Same(effect.Before, effect.After)).ToList();
        if (told.Count > 0 && told.All(effect => Same(Current(effect.Path), effect.Before)))
            return new HistoryPlan(HistoryVerdict.AlreadyUndone, result, stepSaves, undoOps, [], null, save);

        // "" is an absent file for every source, imported rows too. Two cases read as changed and are left so: a Mod Browser delete still
        // pending (the file is there, its after is absent), and a texture row after the editor's own Restore (its after-hash is stale).
        var changed = new List<HistoryFile>();
        var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? reason = null;
        void Change(Step step, HistoryFile file, string path)
        {
            if (step.Entry.Source is HistorySource.Animation or HistorySource.AnimationBatch)
                reason ??= $"{Path.GetFileName(path)} was changed outside Instant Edit.";
            if (changedPaths.Add(path))
                changed.Add(file);
        }
        // Each path's writes newest first, by when they were made: a texture row's saves each where they fall among the other steps.
        var byPath = ordered.SelectMany(step => Touches(step).Select(touch => (Step: step, touch.At, touch.File, touch.Effect)))
            .OrderByDescending(touch => touch.At)
            .GroupBy(touch => touch.Effect.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in byPath)
        {
            var touches = path.ToList();
            // A batch undo that stopped part-way leaves the files it reached as they were before the batch; the undo skips those saves.
            var takenBack = touches[0].Step.Entry.Source == HistorySource.AnimationBatch && Same(Current(path.Key), touches[0].Effect.Before);
            if (!takenBack && !Leaves(touches[0].Step, touches[0].Effect, Current(path.Key)))
                Change(touches[0].Step, touches[0].File, path.Key);
            // Neighbouring writes that don't meet: something wrote between them, and undoing the older one overwrites it.
            for (var i = 0; i + 1 < touches.Count; i++)
                if (!Leaves(touches[i + 1].Step, touches[i + 1].Effect, touches[i].Effect.Before))
                    Change(touches[i + 1].Step, touches[i].File, path.Key);
        }

        var verdict = reason is not null ? HistoryVerdict.Refused
            : changed.Count > 0 ? HistoryVerdict.ChangedOutside
            : result.Count > 1 ? HistoryVerdict.NeedsChain
            : HistoryVerdict.Ready;
        return new HistoryPlan(verdict, result, stepSaves, undoOps, changed, reason, save);
    }

    /// <summary>"skin.mtrl was changed again at 14:40. Undo both?" for a chain; "" for a plan with one step.</summary>
    public static string ChainQuestion(HistoryPlan plan)
    {
        if (plan.Steps.Count < 2)
            return string.Empty;
        var newer = plan.Steps[^2];
        var asked = plan.Steps[^1].Files.SelectMany(Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var file = newer.Files.FirstOrDefault(f => Paths(f).Any(asked.Contains)) ?? newer.Files.FirstOrDefault();
        var name = file is null ? newer.Label : FileName(file);
        var at = newer.LastAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return plan.Steps.Count == 2 ? $"{name} was changed again at {at}. Undo both?" : $"{name} was changed again at {at}. Undo all {plan.Steps.Count}?";
    }

    /// <summary>"skin.mtrl was changed outside Instant Edit. Overwrite it?" for the first changed file; "" when none is.</summary>
    public static string ChangedQuestion(HistoryPlan plan)
        => plan.Changed.Count == 0 ? string.Empty : $"{FileName(plan.Changed[0])} was changed outside Instant Edit. Overwrite it?";

    /// <summary>One entry of the undo: the files it checks (a texture row's with the backup and before-hash of the save it goes back to before).</summary>
    private sealed record Step(HistoryEntry Entry, IReadOnlyList<HistoryFile> Files, DateTimeOffset Since, int? Save);

    /// <summary>What a write did to a path; <paramref name="MovedAway"/> for where a moved file was.</summary>
    private readonly record struct Effect(string Path, string Before, string After, bool MovedAway = false);

    /// <summary>
    /// Whether a step's write leaves <paramref name="hash"/> at its path. An animation save to a fresh file keeps the old one, as it was,
    /// while the mod maps it elsewhere (another race's or emote's path), and its undo takes the old file there or gone.
    /// </summary>
    private static bool Leaves(Step step, Effect effect, string hash)
        => Same(hash, effect.After) ||
           effect.MovedAway && step.Entry.Source is (HistorySource.Animation or HistorySource.AnimationBatch) && Same(hash, effect.Before);

    private static Step TextureStep(HistoryEntry entry, int save)
    {
        var target = entry.Saves[save];
        return new Step(entry, [entry.Files[0] with { BeforeHash = target.BeforeHash, BackupTargetId = target.BackupTargetId, BackupName = target.BackupName }],
            target.At, save);
    }

    /// <summary>What a step wrote and when: a texture row's saves from the one it goes back to before, each at its time; any other row's files at its last time.</summary>
    private static IEnumerable<(DateTimeOffset At, HistoryFile File, Effect Effect)> Touches(Step step) => step.Save is { } from
        ? step.Entry.Saves.Skip(from).SelectMany(s => Effects(step.Files[0] with { BeforeHash = s.BeforeHash, AfterHash = s.AfterHash })
            .Select(effect => (s.At, step.Files[0], effect)))
        : step.Files.SelectMany(file => Effects(file).Select(effect => (step.Entry.LastAt, file, effect)));

    /// <summary>When a step wrote: a texture row at each of its saves from the one it goes back to before, any other row once at its last time.</summary>
    private static IEnumerable<(DateTimeOffset At, int? Save)> Writes(Step step) => step.Save is { } from
        ? Enumerable.Range(from, step.Entry.Saves.Count - from).Select(index => (step.Entry.Saves[index].At, (int?)index))
        : [(step.Entry.LastAt, null)];

    /// <summary>What a file's save did to each path: a move emptied where it was and filled where it went.</summary>
    private static IEnumerable<Effect> Effects(HistoryFile file)
    {
        var after = Full(file.FullPath);
        var before = file.PreviousRelativePath is { } previous ? Full(Path.Combine(file.ModRoot, file.ModDirectory, previous)) : after;
        return Same(before, after)
            ? [new Effect(after, file.BeforeHash, file.AfterHash)]
            : [new Effect(before, file.BeforeHash, string.Empty, MovedAway: true), new Effect(after, string.Empty, file.AfterHash)];
    }

    /// <summary>The full paths a file's save touched: where it is, and where it was for a move.</summary>
    internal static IEnumerable<string> Paths(HistoryFile file) => Effects(file).Select(effect => effect.Path);

    /// <summary>A backup is kept for the file: a store's (by name), a full path, or the Mod Browser's content store (by hash). The race file has none.</summary>
    private static bool HasBackup(HistoryEntry entry, HistoryFile file)
        => entry.Source == HistorySource.ModBrowser || file.BackupName.Length > 0 || file.BackupPath.Length > 0;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string FileName(HistoryFile file) => Path.GetFileName(Full(file.FullPath));

    /// <summary>A full path with either separator; the path as given when it can't be made full.</summary>
    private static string Full(string path)
    {
        var normal = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        try { return Path.GetFullPath(normal); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return normal; }
    }
}
