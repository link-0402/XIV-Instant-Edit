namespace InstantEdit.Ui.Timeline;

/// <summary>Where a key works: <see cref="Everywhere"/> is the Timeline, the Bones window and the posed character after a click on it.</summary>
internal enum KeyMapPlace : byte
{
    Everywhere,
    Timeline,
    Bones,
    Game,
}

/// <summary>One row of the key map: the keys, what they do and where.</summary>
internal readonly record struct KeyMapRow(string Keys, string Action, KeyMapPlace Place);

/// <summary>A group of the key map's rows under a heading.</summary>
internal readonly record struct KeyMapSection(string Heading, KeyMapRow[] Rows);

/// <summary>The Timeline's keys, as the key map behind the title bar's info button shows them.</summary>
internal static class TimelineKeyMap
{
    public static readonly KeyMapSection[] Sections =
    [
        new("Playback",
        [
            new("Space", "Play or pause", KeyMapPlace.Everywhere),
            new("Left / Right", "Step a frame", KeyMapPlace.Everywhere),
            new("Shift+Left / Right", "Step 10 frames", KeyMapPlace.Everywhere),
            new("Home / End", "First or last frame", KeyMapPlace.Timeline),
            new("I / O", "Loop from or to here", KeyMapPlace.Timeline),
            new("Shift+Drag the ruler", "Loop a section", KeyMapPlace.Timeline),
        ]),
        new("Editing",
        [
            new("Ctrl+Z", "Undo", KeyMapPlace.Everywhere),
            new("Ctrl+Y / Ctrl+Shift+Z", "Redo", KeyMapPlace.Everywhere),
            new("Ctrl+C / Ctrl+V", "Copy or paste", KeyMapPlace.Timeline),
            new("Ctrl+D", "Duplicate", KeyMapPlace.Timeline),
            new("Ctrl+A", "Select all", KeyMapPlace.Timeline),
            new("Delete", "Delete selection", KeyMapPlace.Timeline),
            new("Alt+Left / Right", "Nudge keys or a layer", KeyMapPlace.Timeline),
            new("S", "Scale timing", KeyMapPlace.Timeline),
            new("B", "Blend on or off", KeyMapPlace.Timeline),
            new("Esc", "Cancel a drag", KeyMapPlace.Timeline),
        ]),
        new("View",
        [
            new("Shift+F", "Fit", KeyMapPlace.Timeline),
            new("Wheel", "Pan", KeyMapPlace.Timeline),
            new("Ctrl+Wheel", "Zoom", KeyMapPlace.Timeline),
            new("Shift+Wheel", "Scroll rows", KeyMapPlace.Timeline),
            new("Alt+Drag", "No snapping", KeyMapPlace.Timeline),
        ]),
        new("Bones",
        [
            new("Ctrl+Click", "Add or remove a bone", KeyMapPlace.Bones),
            new("Shift+Click", "Select a bone and all below it", KeyMapPlace.Bones),
        ]),
        new("Free camera",
        [
            new("W A S D", "Fly", KeyMapPlace.Game),
            new("E / Q", "Up or down", KeyMapPlace.Game),
            new("Shift", "Faster", KeyMapPlace.Game),
            new("Wheel", "Speed", KeyMapPlace.Game),
            new("Space", "Play or pause", KeyMapPlace.Game),
        ]),
    ];

    /// <summary>The place's label in the key map.</summary>
    public static string Label(KeyMapPlace place) => place switch
    {
        KeyMapPlace.Everywhere => "Everywhere",
        KeyMapPlace.Timeline => "Timeline",
        KeyMapPlace.Bones => "Bones",
        _ => "Game view",
    };

    /// <summary>The key map's note under its rows.</summary>
    public const string Note = "Everywhere: also works after clicking the character while the Bones window is open. In GPose, Space works on the character even when Bones is closed.";
}
