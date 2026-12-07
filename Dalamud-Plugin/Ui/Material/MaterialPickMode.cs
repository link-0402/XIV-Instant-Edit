using InstantEdit.Services.Materials;

namespace InstantEdit.Ui.Material;

/// <summary>What a finished pick shows: the toast text, whether it copied a row, and the error when the pick failed.</summary>
internal sealed record MaterialPickOutcome(LookPickResult Result, bool Copied, string Text, Exception? Error = null);

/// <summary>
/// A Material window's pick mode, without ImGui: waiting for a click on the character, then the pick running. The
/// click or right click that ends it keeps the mouse, and the Escape that ends it keeps the window open, until let go.
/// </summary>
internal sealed class MaterialPickMode
{
    internal const string Missed = "Nothing to copy there. Pick gear with colour rows.";

    private Task<LookPickResult>? running;
    private object? owner;

    /// <summary>Waiting for a click on the character.</summary>
    public bool Waiting { get; private set; }

    /// <summary>A click was made and its pick hasn't finished.</summary>
    public bool Running => running != null;

    /// <summary>The mouse button that ended the mode is still down: the game must not get its release.</summary>
    public bool HoldsMouse { get; private set; }

    /// <summary>Waiting, or the Escape that ended the mode is still down: Escape must not close the window.</summary>
    public bool HoldsEscape => Waiting || escapeHeld;

    private bool escapeHeld;

    /// <summary>The pick button: starts waiting for <paramref name="session"/>, or cancels. Does nothing while a pick runs.</summary>
    public void Toggle(object session)
    {
        if (Running)
            return;
        Waiting = !Waiting;
        owner = Waiting ? session : null;
    }

    /// <summary>Ends waiting without a pick; <paramref name="mouse"/> and <paramref name="escape"/> say what ended it.</summary>
    public void Cancel(bool mouse = false, bool escape = false)
    {
        if (!Waiting)
            return;
        Waiting = false;
        owner = null;
        HoldsMouse |= mouse;
        escapeHeld |= escape;
    }

    /// <summary>Ends waiting when the window shows another material than the one it started on.</summary>
    public void Follow(object? session)
    {
        if (Waiting && !ReferenceEquals(owner, session))
            Cancel();
    }

    /// <summary>The click: ends waiting and runs the pick.</summary>
    public void Start(Task<LookPickResult> pick)
    {
        Waiting = false;
        owner = null;
        HoldsMouse = true;
        running = pick;
    }

    /// <summary>Once a frame: what was held goes once it's let go.</summary>
    public void Release(bool mouseDown, bool escapeDown)
    {
        HoldsMouse &= mouseDown;
        escapeHeld &= escapeDown;
    }

    /// <summary>The finished pick, once; null while none has finished, and for one cancelled with the plugin.</summary>
    public MaterialPickOutcome? Poll()
    {
        if (running is not { IsCompleted: true } done)
            return null;
        running = null;
        if (done.IsCanceled)
            return null;
        if (done.IsFaulted)
        {
            var error = done.Exception!.InnerExceptions.Count == 1 ? done.Exception.InnerExceptions[0] : done.Exception;
            return error is OperationCanceledException ? null : new MaterialPickOutcome(LookPickResult.Failed(LookPickFailure.Unreadable), false, Missed, error);
        }
        return Describe(done.Result);
    }

    /// <summary>A pick's toast: the row and where it came from, or the one text for every miss.</summary>
    public static MaterialPickOutcome Describe(LookPickResult result)
        => result.Failure == LookPickFailure.None && result.RowIndex >= 0
            ? new MaterialPickOutcome(result, true, $"Copied row {result.RowIndex + 1} from {result.Slot}.")
            : new MaterialPickOutcome(result, false, Missed);
}
