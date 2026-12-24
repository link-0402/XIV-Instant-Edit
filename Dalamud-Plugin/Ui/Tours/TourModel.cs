namespace InstantEdit.Ui.Tours;

/// <summary> How a tour step goes on. </summary>
internal enum TourStepKind
{
    /// <summary> Back and Next buttons. </summary>
    Next,
    /// <summary> The user does the step ("Your turn: X", with Skip unless <see cref="TourStep.NoSkip"/>); it goes on once its check passes, or with Next where that was so already. </summary>
    YourTurn,
    /// <summary> Waits for something outside the plugin (GPose, Blender) and goes on by itself. </summary>
    Gate,
    /// <summary> Only points: no Next, it goes on once its check passes. </summary>
    Pointer,
}

/// <summary> What a tour needs to run. A tour whose need is unmet still starts: its first step waits for it. </summary>
[Flags]
internal enum TourNeeds
{
    None = 0,
    Blender = 1,
    GPose = 2,
}

/// <summary> A tour's icon in the Tours window. </summary>
internal enum TourIcon
{
    Eye,
    Bolt,
    History,
    Image,
    Cube,
    Palette,
    Running,
    Layers,
    Hammer,
    Cut,
    Bone,
    Music,
    Loop,
    People,
    Wave,
    Sliders,
    Ruler,
    Link,
}

/// <summary> One step: the control it points at, what it says and how it goes on. </summary>
/// <param name="Target"> A <see cref="TourTargetIds"/> id, or null for a bubble in the middle of the game window. </param>
internal sealed record TourStep(string? Target, string Title, string Body, TourStepKind Kind = TourStepKind.Next)
{
    /// <summary> The "Your turn" bar's text after "Your turn: ". </summary>
    public string? YourTurnLabel { get; init; }

    /// <summary>
    /// Runs when the step is entered (again after Back) and returns the step's check, so baselines such as an event
    /// count are taken then. Null for a step that has no check.
    /// </summary>
    public Func<Func<bool>>? Arm { get; init; }

    /// <summary> Runs when the step is entered, before <see cref="Arm"/>: switches a tab or opens a window. </summary>
    public Action? Prepare { get; init; }

    /// <summary> True passes the step by, on entry and while it shows. </summary>
    public Func<bool>? SkipIf { get; init; }

    /// <summary>
    /// What the bubble says and points at once the target has been missing for a while; null keeps the body, in the middle of the
    /// game window.
    /// </summary>
    public Func<TourLost?>? Lost { get; init; }

    /// <summary> While it gives text, the bubble says that in place of the body: what to change before the step can go on. </summary>
    public Func<string?>? Warning { get; init; }

    /// <summary> The step shows over a menu or popup: text only, since a click would close it. </summary>
    public bool InPopup { get; init; }

    /// <summary> A step shown only when needed (a gate, a way around): not counted in "n of N". </summary>
    public bool Extra { get; init; }

    /// <summary>
    /// The steps after it need what this one does: it shows no Skip, and Skip doesn't pass it. It goes on only once its check passes,
    /// or the tour is closed.
    /// </summary>
    public bool NoSkip { get; init; }

    /// <summary> True lets a <see cref="NoSkip"/> step be skipped after all: what the steps after it need is there already. </summary>
    public Func<bool>? SkipWhen { get; init; }

    /// <summary> The step can be skipped now. </summary>
    public bool Skippable => !NoSkip || SkipWhen?.Invoke() == true;

    /// <summary> The step to show in place of this one now, such as the menu entry under the mouse; null shows this one. </summary>
    public Func<TourStep?>? Shows { get; init; }

    /// <summary> Once its check passes the step stays, with Next: what the user did is worth a look first. </summary>
    public bool Linger { get; init; }

    /// <summary> The game isn't dimmed: the step has the user watch or drag something on the character. </summary>
    public bool Clear { get; init; }

    /// <summary> A gate's line while it waits, and once its check passed. </summary>
    public string? Waiting { get; init; }
    public string? Met { get; init; }

    /// <summary>
    /// The window the step shows in is open. Closed for <see cref="TourRunner.PauseAfterMs"/> while the step shows, the tour pauses.
    /// Null for a step in the main window, and for the step that waits for its window to open.
    /// </summary>
    public Func<bool>? Window { get; init; }
}

/// <summary>
/// A step's way back while its target is missing: <paramref name="Text"/> in place of its body, pointing at <paramref name="Target"/>
/// (the control that brings the target back; null for none, the bubble then shows alone in the middle). <paramref name="Show"/>
/// runs once as the target goes missing, to bring that control up.
/// </summary>
internal sealed record TourLost(string Text, string? Target = null, Action? Show = null);

/// <summary> One tour: a real job done on the real windows, a step at a time. </summary>
internal sealed record TourDefinition(string Key, string Title, TourIcon Icon, int Minutes, TourNeeds Needs, IReadOnlyList<TourStep> Steps)
{
    /// <summary> The heading it stands under in the Tours window. </summary>
    public string Group { get; init; } = TourCatalog.GeneralGroup;

    /// <summary> Runs when the tour starts from the top, not when it goes on after a pause: resets what its steps keep. </summary>
    public Action? Started { get; init; }

    /// <summary> Maps the step the tour paused on to the step it goes on from. Null goes on from the same step. </summary>
    public Func<int, int>? ResumeAt { get; init; }

    /// <summary> This run's Include vanilla step saw the user tick it: as the tour ends, it offers to untick it again. </summary>
    public Func<bool>? TickedVanilla { get; init; }
}

/// <summary> A bubble that points at a control without a tour or a dim, with its answers. </summary>
internal sealed record TourHint(string Target, string Title, string Body, string Primary, Action? OnPrimary = null)
{
    public string? Secondary { get; init; }
    public Action? OnSecondary { get; init; }
}
