using System;
using System.Linq;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>What the centre of an open mod's window shows: the entry picked on the left, or the item picked there as its set-up or its files.</summary>
internal enum LiveCanvas { Root, ItemSetUp, ItemFiles }

/// <summary>Which pick the window lets go of this frame.</summary>
[Flags]
internal enum LiveClear { None = 0, Item = 1, Root = 2 }

/// <summary>
/// Follows what is picked on the left of an open mod's window: one of its items (its set-up in the
/// centre) or an entry of the mod (its tree). Picking one lets go of the other, except an entry the
/// item is made of, which shows as the item's files. Dalamud-free, so the suites can drive it.
/// </summary>
internal sealed class LiveFocus
{
    private uint _lastItem;
    private string? _lastRoot;

    /// <summary>The item shown, or 0 while an entry or nothing is.</summary>
    public uint Item { get; private set; }

    /// <summary>The "Set-up | Files" switch: the item's own entries instead of its set-up.</summary>
    public bool Files { get; set; }

    public LiveCanvas Canvas => Item == 0 ? LiveCanvas.Root : Files ? LiveCanvas.ItemFiles : LiveCanvas.ItemSetUp;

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
            Files = false;
            clear = LiveClear.Root;
        }
        else if (pickedRoot != null && !string.Equals(pickedRoot, _lastRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (Item != 0 && read.RootsByItem.TryGetValue(Item, out var roots) && roots.Contains(pickedRoot, StringComparer.OrdinalIgnoreCase))
            {
                Files = true;
            }
            else
            {
                Item  = 0;
                clear = LiveClear.Item;
            }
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
