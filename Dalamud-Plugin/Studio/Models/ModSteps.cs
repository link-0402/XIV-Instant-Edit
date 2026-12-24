using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Backups;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Models;

/// <summary>One item in a <see cref="SetUpStep"/>: its set-up on either side, and the fingerprints that tell them apart.</summary>
internal sealed record SetUpChange(uint Key, PortItem Before, string BeforePrint, PortItem After, string AfterPrint);

/// <summary>One replacement in a <see cref="ReplacementStep"/> on either side; null where there was none.</summary>
internal sealed record ReplacementChange(ResourceReplacement? Before, ResourceReplacement? After)
{
    public OptionRef Option => OptionRef.Parse((After ?? Before)!.Option);
    public string GamePath => (After ?? Before)!.GamePath;
    public string Key => WriteConflict.KeyFor(Option, GamePath);
}

/// <summary>What undoing or redoing a <see cref="ModStep"/> came to: done, nothing left to take back, or refused as what it changed changed since.</summary>
internal enum StepOutcome { Done, Nothing, Changed }

/// <summary>One change made in an open mod's window that the save history has no row for.</summary>
internal abstract record ModStep(DateTimeOffset At, string Label);

/// <summary>One save of set-ups edited in an open mod's window.</summary>
internal sealed record SetUpStep(DateTimeOffset At, string Label, IReadOnlyList<SetUpChange> Changes) : ModStep(At, Label);

/// <summary>One edit of the mod's replacements in its files: a material, a model's mesh materials, a texture path.</summary>
internal sealed record ReplacementStep(DateTimeOffset At, string Label, IReadOnlyList<ReplacementChange> Changes) : ModStep(At, Label);

/// <summary>
/// What an open mod's window undoes and redoes besides the save history's rows, in memory only: the set-ups edited on its
/// items, the replacements edited in its files, and what puts an undone row back. The rows and the steps are undone newest
/// first, by when they were made, and redone the other way round. The history's events come from other threads.
/// </summary>
internal sealed class ModSteps
{
    /// <summary>The most steps kept each way; the oldest goes first.</summary>
    public const int Capacity = 100;

    private readonly object _lock = new();
    private readonly List<ModStep> _undo = new();

    // Each a ModStep, or the BackupEntry that puts an undone history row back; the last is redone first.
    private readonly List<object> _redo = new();
    private bool _redoing;

    /// <summary>The newest step to undo, or null.</summary>
    public ModStep? Newest
    {
        get { lock (_lock) return _undo.Count > 0 ? _undo[^1] : null; }
    }

    /// <summary>What Redo does next: a <see cref="ModStep"/>, a <see cref="BackupEntry"/>, or null.</summary>
    public object? Next
    {
        get { lock (_lock) return _redo.Count > 0 ? _redo[^1] : null; }
    }

    /// <summary>The user changed set-ups or replacements: a step to undo, with nothing to redo any more.</summary>
    public void Edited(ModStep step)
    {
        lock (_lock)
        {
            Add(_undo, step);
            _redo.Clear();
        }
    }

    /// <summary>The mod was changed some other way (a history row, or set-ups saved with files from outside the mod): nothing to redo any more.</summary>
    public void Changed()
    {
        lock (_lock)
            if (!_redoing)
                _redo.Clear();
    }

    /// <summary>A history row was undone: the steps made after it went with it, and <paramref name="redo"/> puts it back.</summary>
    public void RowUndone(BackupEntry undone, BackupEntry? redo)
    {
        lock (_lock)
        {
            _undo.RemoveAll(step => step.At.UtcDateTime > undone.At);
            if (redo != null)
                Add(_redo, redo);
        }
    }

    /// <summary>Takes the newest step off to undo it; it can be redone then, unless it is <paramref name="dropped"/>.</summary>
    public void Undone(ModStep step, bool dropped = false)
    {
        lock (_lock)
            if (_undo.Remove(step) && !dropped)
                Add(_redo, step);
    }

    /// <summary>Something else changed these items since: every step on them goes, as putting one back would take that change out.</summary>
    public void Forget(IReadOnlySet<uint> items)
    {
        lock (_lock)
        {
            _undo.RemoveAll(On);
            _redo.RemoveAll(On);
        }
        bool On(object next) => next is SetUpStep step && step.Changes.Any(c => items.Contains(c.Key));
    }

    /// <summary><see cref="Forget(IReadOnlySet{uint})"/> for replacements, by their keys (<see cref="ReplacementChange.Key"/>).</summary>
    public void Forget(IReadOnlySet<string> replacements)
    {
        lock (_lock)
        {
            _undo.RemoveAll(On);
            _redo.RemoveAll(On);
        }
        bool On(object next) => next is ReplacementStep step && step.Changes.Any(c => replacements.Contains(c.Key));
    }

    /// <summary>Options left the mod or changed address: the steps on replacements in those that went go, the others follow.</summary>
    public void Readdress(IReadOnlyCollection<OptionRef> gone, IReadOnlyDictionary<OptionRef, OptionRef> moved)
    {
        lock (_lock)
        {
            _undo.RemoveAll(Went);
            _redo.RemoveAll(Went);
            for (int i = 0; i < _undo.Count; i++)
                _undo[i] = (ModStep)Follow(_undo[i]);
            for (int i = 0; i < _redo.Count; i++)
                _redo[i] = Follow(_redo[i]);
        }

        bool Went(object next) => next is ReplacementStep step && step.Changes.Any(c => gone.Contains(c.Option));
        object Follow(object next) => next is ReplacementStep step && step.Changes.Any(c => moved.ContainsKey(c.Option))
            ? step with { Changes = step.Changes.Select(c => new ReplacementChange(At(c.Before), At(c.After))).ToList() }
            : next;
        ResourceReplacement? At(ResourceReplacement? replacement)
        {
            if (replacement == null || !moved.TryGetValue(OptionRef.Parse(replacement.Option), out var to))
                return replacement;
            var copy = replacement.Clone();
            copy.Option = to.Serialize();
            return copy;
        }
    }

    /// <summary>Takes a step off to redo it; it can be undone again, as the newest change.</summary>
    public void Redone(ModStep step, DateTimeOffset now)
    {
        lock (_lock)
            if (_redo.Remove(step))
                Add(_undo, step with { At = now });
    }

    /// <summary>
    /// Takes a row off to redo it. The rest stays to be redone while it runs, though the row it makes counts as a change;
    /// <see cref="EndRow"/> ends that.
    /// </summary>
    public void BeginRow(BackupEntry row)
    {
        lock (_lock)
        {
            _redo.Remove(row);
            _redoing = true;
        }
    }

    /// <summary>A row was redone; one that couldn't be leaves nothing to redo, as what follows builds on it.</summary>
    public void EndRow(bool done)
    {
        lock (_lock)
        {
            _redoing = false;
            if (!done)
                _redo.Clear();
        }
    }

    private static void Add<T>(List<T> steps, T step)
    {
        steps.Add(step);
        if (steps.Count > Capacity)
            steps.RemoveRange(0, steps.Count - Capacity);
    }
}
