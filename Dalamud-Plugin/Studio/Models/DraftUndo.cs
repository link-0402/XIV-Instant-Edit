using System;
using System.Collections.Generic;

namespace InstantEdit.Studio.Models;

/// <summary>
/// The build window's Undo and Redo, in memory only: the draft modpack as the settings keep it, one snapshot
/// per step (see <see cref="DraftStore.Snapshot"/>), dropped when the plugin unloads. An edit opens a step under
/// the widget ImGui holds then, and the step closes on the first frame nothing is held, or another widget is: a drag
/// or a box typed into is one step, and two clicks, or a box and the next one tabbed to, are two. A change the plugin
/// makes on its own (a load, a group made for new variant files) moves where the next step starts without making one;
/// one made while a step is open goes into that step.
/// </summary>
internal sealed class DraftUndo
{
    /// <summary>The most steps kept; the oldest goes first.</summary>
    public const int Capacity = 100;

    /// <summary>The most text the kept snapshots hold together (64 MB as UTF-16); the oldest undo steps go first, then the oldest redo ones.</summary>
    public const long DefaultMaxChars = 32L * 1024 * 1024;

    private readonly long _maxChars;
    private readonly List<string> _undo = new();
    private readonly List<string> _redo = new();
    private long _chars;
    private string? _settled;
    private bool _edited;
    private bool _followedUp;

    // The ImGui item the open step goes on under; 0 until a tick sees it held.
    private uint _stepItem;

    public DraftUndo(long maxChars = DefaultMaxChars) => _maxChars = maxChars;

    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>The draft as the last step left it; null until <see cref="Settle"/>.</summary>
    public string? Settled => _settled;

    /// <summary>Whether a step can be undone: one is kept, or an edit is open (it is closed first).</summary>
    public bool CanUndo => _settled != null && (_undo.Count > 0 || _edited);

    /// <summary>Whether a step can be redone. An open edit would clear the steps to redo, so none can be while one is.</summary>
    public bool CanRedo => _settled != null && _redo.Count > 0 && !_edited;

    /// <summary>The user changed the draft: a step is open until <see cref="Tick"/> closes it.</summary>
    public void Edited() => _edited = true;

    /// <summary>The plugin changed the draft on its own: no step of its own.</summary>
    public void FollowedUp() => _followedUp = true;

    /// <summary>The draft as it is now is where the next step starts, with nothing recorded (after a load).</summary>
    public void Settle(string now)
    {
        _settled = now;
        _edited = _followedUp = false;
        _stepItem = 0;
    }

    /// <summary>
    /// Called once per frame with the id of the item ImGui holds (0 for none): closes an open step once nothing is
    /// held or another item is than the one it went on under, or takes in a change the plugin made on its own.
    /// <paramref name="capture"/> reads the draft as it is now.
    /// </summary>
    public void Tick(uint activeItem, Func<string> capture)
    {
        if (_settled == null || !(_edited || _followedUp))
            return;
        if (_edited && activeItem != 0)
        {
            // An item held when the edit came (a slider clicked, a box typed into) carries the step until it is let go.
            if (_stepItem == 0)
                _stepItem = activeItem;
            if (activeItem == _stepItem)
                return;
        }
        Close(capture());
    }

    /// <summary>
    /// The draft to go back to, the draft now kept for Redo; null when there is none. An open step is closed first, and
    /// the draft is read again before it is kept, so what changed since the last step comes back with Redo.
    /// </summary>
    public string? Undo(Func<string> capture) => Step(capture, _undo, _redo);

    /// <summary>The draft to go forward to, the draft now kept for Undo; null when there is none. As <see cref="Undo"/>.</summary>
    public string? Redo(Func<string> capture) => Step(capture, _redo, _undo);

    private string? Step(Func<string> capture, List<string> from, List<string> to)
    {
        if (_settled == null)
            return null;
        Close(capture());
        if (from.Count == 0)
            return null;
        var state = from[^1];
        Take(from, from.Count - 1);
        Push(to, _settled);
        _settled = state;
        return state;
    }

    /// <summary>Ends what is open: a user's edit that changed the draft becomes a step, and a change of the plugin's moves the start.</summary>
    private void Close(string now)
    {
        bool step = _edited;
        _edited = _followedUp = false;
        _stepItem = 0;
        if (now == _settled)
            return;
        if (step)
        {
            Push(_undo, _settled!);
            while (_redo.Count > 0)
                Take(_redo, 0);
        }
        _settled = now;
    }

    private void Push(List<string> stack, string state)
    {
        stack.Add(state);
        _chars += state.Length;
        if (stack.Count > Capacity)
            Take(stack, 0);
        while (_chars > _maxChars && (_undo.Count > 0 || _redo.Count > 0))
            Take(_undo.Count > 0 ? _undo : _redo, 0);
    }

    private void Take(List<string> stack, int index)
    {
        _chars -= stack[index].Length;
        stack.RemoveAt(index);
    }
}
