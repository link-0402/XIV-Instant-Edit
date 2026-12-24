namespace InstantEdit.Ui.Tours;

/// <summary>
/// The offer to untick Include vanilla again, after a tour asked the user to tick it: a hint at the tick as the tour finishes or
/// is closed, never as it pauses. It waits while the main window doesn't show On Screen, or another hint shows, and goes for good
/// once answered, unticked by other means or a tour starts. Not a window's hint: it doesn't touch the hinted tours. Dalamud-free;
/// ticked once a frame, after the windows drew and before the overlay draws.
/// </summary>
internal sealed class TourVanillaOffer
{
    private readonly Func<bool> _includeVanilla;
    private readonly Action _untick;
    private readonly Action _save;
    private readonly Func<bool> _running;
    private readonly Func<bool> _onScreen;
    private readonly Func<TourHint?> _current;
    private readonly Action<TourHint> _show;
    private readonly Action _dismiss;
    private TourHint? _hint;

    /// <param name="includeVanilla"> On Screen's Include vanilla is ticked. </param>
    /// <param name="untick"> Unticks it, as the tick does; <paramref name="save"/> saves the settings. </param>
    /// <param name="running"> A tour runs. </param>
    /// <param name="onScreen"> The main window is open on On Screen, where the tick is. </param>
    /// <param name="current"> The overlay's hint, which <paramref name="show"/> sets and <paramref name="dismiss"/> clears. </param>
    public TourVanillaOffer(Func<bool> includeVanilla, Action untick, Action save, Func<bool> running, Func<bool> onScreen,
        Func<TourHint?> current, Action<TourHint> show, Action dismiss)
    {
        _includeVanilla = includeVanilla;
        _untick = untick;
        _save = save;
        _running = running;
        _onScreen = onScreen;
        _current = current;
        _show = show;
        _dismiss = dismiss;
    }

    /// <summary> The offer waits for its answer. </summary>
    public bool Pending => _hint is not null;

    /// <summary> A tour finished or was closed: when its own step saw Include vanilla ticked and it still is, the offer waits. </summary>
    public void Ended(TourDefinition tour)
    {
        if (tour.TickedVanilla?.Invoke() == true && _includeVanilla())
            _hint = new TourHint(TourTargetIds.OnScreenVanilla, "Include vanilla", "The tour ticked it. Untick it again?", "Untick", () => Answer(untick: true))
            {
                Secondary = "Keep it",
                OnSecondary = () => Answer(untick: false),
            };
    }

    /// <summary> Once a frame: shows the offer while On Screen shows and no other hint does; drops it once it shouldn't show. </summary>
    public void Tick()
    {
        if (_hint is not { } hint)
            return;
        var current = _current();
        var mine = ReferenceEquals(current, hint);
        if (_running() || !_includeVanilla())
        {
            if (mine)
                _dismiss();
            _hint = null;
        }
        else if (!_onScreen())
        {
            if (mine)
                _dismiss();
        }
        else if (current is null)
        {
            _show(hint);
        }
    }

    // The overlay puts the hint away before it runs an answer.
    private void Answer(bool untick)
    {
        _hint = null;
        if (!untick)
            return;
        _untick();
        _save();
    }
}
