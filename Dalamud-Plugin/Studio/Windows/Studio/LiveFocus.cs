using System;
using System.Linq;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// What the centre of an open mod's window shows: the entry picked on the left, the item picked there as its set-up, every
/// file of the mod, or what the option picked there changes in the items.
/// </summary>
internal enum LiveCanvas { Root, ItemSetUp, Files, OptionSetUp }

/// <summary>Which pick the window lets go of this frame.</summary>
[Flags]
internal enum LiveClear { None = 0, Item = 1, Root = 2 }

/// <summary>
/// Follows what is picked on the left of an open mod's window: one of its items (its set-up in the
/// centre) or an entry of the mod (its nodes). Picking one lets go of the other. The Files half shows
/// the whole mod whatever is picked, and the pick only marks its files there. Dalamud-free, so the
/// suites can drive it.
/// </summary>
internal sealed class LiveFocus
{
    private uint _lastItem;
    private string? _lastRoot;

    /// <summary>The item shown, or 0 while an entry or nothing is.</summary>
    public uint Item { get; private set; }

    /// <summary>The "Set-up | Files" switch: every file of the mod instead of what is picked on the left.</summary>
    public bool Files { get; set; }

    /// <summary>The node picked in the Files half. It is a pick of its own: the item or entry picked on the left stays.</summary>
    public string? File { get; set; }

    /// <summary>Whether an option the items can be placed in is picked on the left: Set-up then shows what it changes in the items.</summary>
    public bool OptionPicked { get; set; }

    public LiveCanvas Canvas
        => Files ? LiveCanvas.Files : Item != 0 ? LiveCanvas.ItemSetUp : OptionPicked ? LiveCanvas.OptionSetUp : LiveCanvas.Root;

    /// <summary>
    /// Whether a picked option's view shows the option's own files instead of what it changes in the items: it changes nothing
    /// there (<paramref name="changesItems"/>), so files of its own would show nowhere. Not while the items are still
    /// <paramref name="reading"/>: its files may turn out to be theirs.
    /// </summary>
    public static bool ShowsOwnFiles(bool changesItems, bool reading, ResourceRoot? carried)
        => !changesItems && !reading && carried is { Nodes.Count: > 0 };

    /// <summary>The item set-up's pick, as <see cref="Track"/> takes it: none while the part picked is one seen from an option's view.</summary>
    public static uint PickedItem(uint selected, string? selectedIn) => selectedIn != null ? 0 : selected;

    /// <summary>
    /// Called once per frame with the item and the entry picked (0 and null for none); says which of
    /// the two picks the window should let go of.
    /// </summary>
    public LiveClear Track(uint pickedItem, string? pickedRoot, ModItems read)
    {
        var clear = LiveClear.None;
        if (pickedItem != 0 && pickedItem != _lastItem)
        {
            Item  = pickedItem;
            clear = LiveClear.Root;
        }
        else if (pickedRoot != null && !string.Equals(pickedRoot, _lastRoot, StringComparison.OrdinalIgnoreCase))
        {
            Item  = 0;
            clear = LiveClear.Item;
        }

        // An item the mod no longer has (its files were removed) is let go.
        if (Item != 0 && !read.Items.Any(i => i.Key == Item))
        {
            Item   = 0;
            clear |= LiveClear.Item;
        }

        _lastItem = clear.HasFlag(LiveClear.Item) ? 0 : pickedItem;
        _lastRoot = clear.HasFlag(LiveClear.Root) ? null : pickedRoot;
        return clear;
    }
}
