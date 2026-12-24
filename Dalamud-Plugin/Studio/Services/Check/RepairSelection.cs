using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Services.Check;

/// <summary>What applying a selection changes: redirections added, removed and pointed elsewhere, metadata, and the files deleted with their size.</summary>
internal sealed record SelectionSummary(int Added, int Removed, int Changed, int Metadata, int Files, long Bytes)
{
    /// <summary>"3 redirections added, 1 removed, 2 files deleted, 4.1 MiB freed"; empty when nothing changes.</summary>
    public string Text { get; } = Describe(Added, Removed, Changed, Metadata, Files, Bytes);

    private static string Describe(int added, int removed, int changed, int metadata, int files, long bytes)
    {
        var parts = new List<string>();
        foreach (var (count, what) in new[] { (added, "added"), (removed, "removed"), (changed, "changed") })
            if (count > 0)
                parts.Add(parts.Count > 0 ? $"{count} {what}" : $"{count} redirection{(count == 1 ? string.Empty : "s")} {what}");
        if (metadata > 0)
            parts.Add($"{metadata} metadata {(metadata == 1 ? "entry" : "entries")}");
        if (files > 0)
            parts.Add($"{files} file{(files == 1 ? string.Empty : "s")} deleted, {Nodes.FileSceneBuilder.SizeText(bytes)} freed");
        return string.Join(", ", parts);
    }
}

/// <summary>Which of a report's repairs are ticked, and which candidate each repair with a choice uses. Starts with the report's own ticks.</summary>
internal sealed class RepairSelection
{
    private readonly ModCheckReport _report;
    private readonly HashSet<string> _ticked;
    private readonly Dictionary<string, string> _choices = new(StringComparer.Ordinal);
    private bool _deleteReleased;
    private IReadOnlyList<Repair>? _effective;
    private SelectionSummary? _summary;

    public RepairSelection(ModCheckReport report)
    {
        _report = report;
        _ticked = new HashSet<string>(StringComparer.Ordinal);
        Reset();
    }

    /// <summary>Goes up with every change, so what is drawn from the ticks is worked out once per change.</summary>
    public int Revision { get; private set; }

    private void Changed()
    {
        Revision++;
        _effective = null;
        _summary = null;
    }

    /// <summary>Back to the report's own ticks, and to its first candidate everywhere.</summary>
    public void Reset()
    {
        _ticked.Clear();
        _ticked.UnionWith(_report.Repairs.Where(repair => repair.Preselected).Select(repair => repair.Id));
        _choices.Clear();
        Changed();
    }

    /// <summary>Also delete the files a removed or redirected mapping leaves unused (off unless asked for).</summary>
    public bool DeleteReleasedFiles
    {
        get => _deleteReleased;
        set
        {
            _deleteReleased = value;
            Changed();
        }
    }

    public bool IsTicked(string id) => _ticked.Contains(id);

    /// <summary>Ticks or unticks a repair; ticking one of several alternatives unticks the others.</summary>
    public void Set(string id, bool ticked)
    {
        if (!ticked)
            _ticked.Remove(id);
        else
        {
            if (_report.Find(id)?.ExclusiveGroup is { } group)
                _ticked.ExceptWith(_report.Repairs.Where(other => other.ExclusiveGroup == group).Select(other => other.Id));
            _ticked.Add(id);
        }
        Changed();
    }

    /// <summary>The title of the first repair this one waits for that isn't ticked (or waits itself), or null. Its own tick stays, and counts again once that one is ticked.</summary>
    public string? MissingPrerequisite(Repair repair)
    {
        foreach (var id in repair.DependsOn)
        {
            var needed = _report.Find(id);
            if (needed is null || !_ticked.Contains(id))
                return needed?.Title ?? id;
            if (MissingPrerequisite(needed) is { } deeper)
                return deeper;
        }
        return null;
    }

    /// <summary>
    /// Ticks or unticks several repairs at once. Ticking skips a repair whose exclusive group already has another one
    /// ticked, so of two alternatives only the first is ticked.
    /// </summary>
    public void SetMany(IEnumerable<string> ids, bool ticked)
    {
        foreach (var id in ids)
        {
            if (!ticked)
            {
                _ticked.Remove(id);
                continue;
            }
            if (_report.Find(id) is not { } repair)
                continue;
            if (repair.ExclusiveGroup is { } group
                && _report.Repairs.Any(other => other.Id != id && other.ExclusiveGroup == group && _ticked.Contains(other.Id)))
                continue;
            _ticked.Add(id);
        }
        Changed();
    }

    /// <summary>The ids from <paramref name="from"/> to <paramref name="to"/> in the order shown, both included; just <paramref name="to"/> when either isn't shown.</summary>
    public static IReadOnlyList<string> Range(IReadOnlyList<string> shown, string from, string to)
    {
        var start = IndexOf(shown, from);
        var end = IndexOf(shown, to);
        if (start < 0 || end < 0)
            return new[] { to };
        if (start > end)
            (start, end) = (end, start);
        return shown.Skip(start).Take(end - start + 1).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static int IndexOf(IReadOnlyList<string> list, string id)
    {
        for (var i = 0; i < list.Count; ++i)
            if (string.Equals(list[i], id, StringComparison.Ordinal))
                return i;
        return -1;
    }

    public string? Choice(string id) => _choices.GetValueOrDefault(id);

    public void Choose(string id, string label)
    {
        _choices[id] = label;
        Changed();
    }

    /// <summary>The ticked repairs whose prerequisites are ticked too, one per exclusive group.</summary>
    public IReadOnlyList<Repair> Effective() => _effective ??= FindEffective();

    private Repair[] FindEffective()
    {
        var chosen = _report.Repairs.Where(repair => _ticked.Contains(repair.Id)).ToList();
        bool removed;
        do
        {
            var ids = chosen.Select(repair => repair.Id).ToHashSet(StringComparer.Ordinal);
            removed = chosen.RemoveAll(repair => repair.DependsOn.Any(dependency => !ids.Contains(dependency))) > 0;
        }
        while (removed);
        return chosen.GroupBy(repair => repair.ExclusiveGroup ?? repair.Id).Select(group => group.First()).ToArray();
    }

    /// <summary>How many repairs applying would make.</summary>
    public int Count => Effective().Count;

    /// <summary>What applying would change.</summary>
    public SelectionSummary Summary => _summary ??= Summarize(Effective());

    /// <summary>
    /// What applying these repairs would change, with the chosen candidates. A file the edits leave without any redirection counts
    /// only while <see cref="DeleteReleasedFiles"/> is on, and one an edit points at stays, as in <see cref="RepairApplier"/>.
    /// </summary>
    public SelectionSummary Summarize(IEnumerable<Repair> repairs)
    {
        var chosen = repairs.ToArray();
        var edits = chosen.SelectMany(repair => repair.EditsFor(Choice(repair.Id))).Distinct().ToArray();
        var used = edits.Select(edit => edit switch { AddFileEdit add => add.RelPath, RetargetFileEdit retarget => retarget.NewRelPath, _ => null })
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var deletion in chosen.SelectMany(repair => repair.Deletions))
            if (!used.Contains(deletion.RelPath))
                deleted.TryAdd(deletion.RelPath, deletion.Size);
        if (DeleteReleasedFiles)
            foreach (var released in edits.Select(edit => edit switch { RemoveFileEdit remove => remove.ExpectedRelPath, RetargetFileEdit retarget => retarget.OldRelPath, _ => null })
                         .OfType<string>().GroupBy(path => path, StringComparer.OrdinalIgnoreCase))
                if (!used.Contains(released.Key) && _report.MappedFiles.TryGetValue(released.Key, out var file) && released.Count() >= file.Uses)
                    deleted.TryAdd(released.Key, file.Size);
        return new SelectionSummary(edits.Count(edit => edit is AddFileEdit), edits.Count(edit => edit is RemoveFileEdit), edits.Count(edit => edit is RetargetFileEdit or RekeyFileEdit),
            edits.Count(edit => edit is AddManipulationEdit or RemoveManipulationEdit), deleted.Count, deleted.Values.Sum());
    }

    /// <summary>A copy of the ticks and choices as they are now, for an apply on a worker while the view stays editable.</summary>
    public RepairSelection Snapshot()
    {
        var copy = new RepairSelection(_report) { DeleteReleasedFiles = DeleteReleasedFiles };
        copy._ticked.Clear();
        copy._ticked.UnionWith(_ticked);
        foreach (var (id, label) in _choices)
            copy._choices[id] = label;
        copy.Changed();
        return copy;
    }
}
