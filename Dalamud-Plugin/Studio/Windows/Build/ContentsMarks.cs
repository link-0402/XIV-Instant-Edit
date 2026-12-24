using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>What F2, Delete and the Ctrl shortcuts do to the picked row of the left pane.</summary>
internal enum ContentsCommand { Rename, Remove, Duplicate, Copy, Cut, Paste }

/// <summary>
/// The rows of the left pane marked together with Ctrl or Shift and a click: several options, or several items, never both. A row
/// that is no longer listed is no longer marked, so nothing out of sight is acted on. Dalamud-free.
/// </summary>
internal sealed class ContentsMarks
{
    private readonly HashSet<string> _marked = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ContentsRow> _rows = [];
    private string? _anchor;

    /// <summary>What a row is marked by, or null for one that can't be marked (a group, the default files, a heading).</summary>
    public static string? KeyOf(ContentsRow row) => row switch
    {
        { Kind: ContentsRowKind.Item, Item: { } item }                         => $"item:{item.Key}",
        { Kind: ContentsRowKind.Place, Place: { IsDefault: false } place }     => $"place:{place.Option?.Serialize() ?? place.Place}",
        _                                                                      => null,
    };

    /// <summary>The rows listed now.</summary>
    public void Show(IReadOnlyList<ContentsRow> rows)
    {
        if (ReferenceEquals(rows, _rows))
            return;
        _rows = rows;
        if (_marked.Count > 0)
            _marked.IntersectWith(rows.Select(KeyOf).OfType<string>());
    }

    /// <summary>
    /// A click on a row. With Ctrl it marks the row or takes its mark back, with Shift it marks every row of its kind from the last one
    /// clicked: true then. A plain click only takes the marks back, and opens the row.
    /// </summary>
    public bool Click(ContentsRow row, bool ctrl, bool shift)
    {
        var key = KeyOf(row);
        if (key == null || !ctrl && !shift)
        {
            _marked.Clear();
            _anchor = key;
            return false;
        }

        var from = _rows.FirstOrDefault(r => KeyOf(r) is { } k && k == _anchor && r.Kind == row.Kind);
        if (_marked.Count > 0 && Marked[0].Kind != row.Kind)
            _marked.Clear();
        if (shift && from != null)
        {
            var kind = _rows.Where(r => r.Kind == row.Kind && KeyOf(r) != null).ToList();
            int a = kind.FindIndex(r => KeyOf(r) == _anchor), b = kind.FindIndex(r => KeyOf(r) == key);
            _marked.Clear();
            _marked.UnionWith(kind.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).Select(r => KeyOf(r)!));
            return true;
        }
        // The row that was open counts as the first one.
        if (_marked.Count == 0 && from != null && _anchor != key)
            _marked.Add(_anchor!);
        if (!_marked.Remove(key))
            _marked.Add(key);
        _anchor = key;
        return true;
    }

    public void Clear() => _marked.Clear();

    public bool Has(ContentsRow row) => _marked.Count > 0 && KeyOf(row) is { } key && _marked.Contains(key);

    /// <summary>The marked rows, in the order they are listed.</summary>
    public IReadOnlyList<ContentsRow> Marked => _marked.Count == 0 ? [] : _rows.Where(Has).ToList();

    /// <summary>What an action on a row covers: every marked row when it is one of several, else the row alone.</summary>
    public IReadOnlyList<ContentsRow> With(ContentsRow row) => Has(row) && Marked is { Count: > 1 } all ? all : [row];
}
