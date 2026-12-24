namespace InstantEdit.Ui.Tours;

/// <summary> A window that has a tour, for its hint: the tour, the window's name in the hint, its Tour button and whether it's open. </summary>
internal sealed record TourWindow(string TourKey, string Name, string Target, Func<bool> Open)
{
    public string Body { get; init; } = "A tour makes your first edit with you.";
}

/// <summary>
/// The hint a window that has a tour shows as it opens, pointing at its Tour button: only while hints are on, its tour isn't done
/// and the hint wasn't answered before; never over a running tour, the tours card or another hint. It goes again once any of that
/// changes or the window closes, and shows at the window's next opening. Either answer, and the Tour button itself, keep it from
/// showing again. One hint at a time. A hint whose control isn't drawn (its window closed, or folded into a menu) doesn't
/// hold the others back, and goes unanswered once it has been missing <see cref="DropAfterMs"/>. Dalamud-free; ticked once a
/// frame, after the windows drew and before the overlay draws.
/// </summary>
internal sealed class TourWindowHints
{
    /// <summary> How long a hint's control may go undrawn before the hint goes. </summary>
    public const long DropAfterMs = 2_000;

    private readonly IReadOnlyList<TourWindow> _windows;
    private readonly bool[] _wasOpen;
    private readonly Func<bool> _hintsOn;
    private readonly Func<IList<string>> _completed;
    private readonly Func<IList<string>> _hinted;
    private readonly Action _save;
    private readonly Func<bool> _blocked;
    private readonly Func<TourHint?> _current;
    private readonly Action<TourHint> _show;
    private readonly Action _dismiss;
    private readonly Action<string> _start;
    private readonly Func<string, bool> _marked;
    private readonly Func<long> _now;
    private TourHint? _shown;
    private int _shownIndex = -1;
    // The hint whose control went undrawn, and since when.
    private TourHint? _missing;
    private long _missingSince;

    /// <param name="hintsOn"> The setting that turns hints off, read every frame. </param>
    /// <param name="completed"> The finished tours' keys. </param>
    /// <param name="hinted"> The keys of the tours whose hint was answered; <paramref name="save"/> saves them. </param>
    /// <param name="blocked"> A tour runs, or the tours card or first-time setup shows. </param>
    /// <param name="current"> The overlay's hint, which <paramref name="show"/> sets and <paramref name="dismiss"/> clears. </param>
    /// <param name="start"> Starts a tour by key. </param>
    /// <param name="marked"> The control with this id was drawn this frame or just before. </param>
    /// <param name="now"> The clock, in milliseconds. </param>
    public TourWindowHints(IReadOnlyList<TourWindow> windows, Func<bool> hintsOn, Func<IList<string>> completed, Func<IList<string>> hinted,
        Action save, Func<bool> blocked, Func<TourHint?> current, Action<TourHint> show, Action dismiss, Action<string> start,
        Func<string, bool> marked, Func<long> now)
    {
        _windows = windows;
        _wasOpen = new bool[windows.Count];
        _hintsOn = hintsOn;
        _completed = completed;
        _hinted = hinted;
        _save = save;
        _blocked = blocked;
        _current = current;
        _show = show;
        _dismiss = dismiss;
        _start = start;
        _marked = marked;
        _now = now;
    }

    /// <summary> The tour whose window's hint shows; null for none. </summary>
    public string? Showing => _shown is null ? null : _windows[_shownIndex].TourKey;

    /// <summary> Once a frame: a window that just opened gets its hint, and one shown goes once it shouldn't show. </summary>
    public void Tick()
    {
        var current = _current();
        var drawn = current is null || _marked(current.Target);
        if (drawn)
        {
            _missing = null;
        }
        else if (!ReferenceEquals(current, _missing))
        {
            _missing = current;
            _missingSince = _now();
        }
        else if (_now() - _missingSince >= DropAfterMs)
        {
            _dismiss();
            _missing = current = null;
            drawn = true;
        }
        // Put away by its answer, or taken over by another hint.
        if (_shown is not null && !ReferenceEquals(current, _shown))
            _shown = null;
        var free = current is null || _shown is not null || !drawn;
        var allowed = _hintsOn() && !_blocked();
        for (var i = 0; i < _windows.Count; i++)
        {
            var window = _windows[i];
            var open = window.Open();
            var opened = open && !_wasOpen[i];
            _wasOpen[i] = open;
            if (_shown is not null && _shownIndex == i && !(open && allowed && Due(window)))
            {
                _dismiss();
                _shown = null;
            }
            if (opened && free && _shown is null && allowed && Due(window))
            {
                _shownIndex = i;
                _shown = Hint(window);
                _show(_shown);
            }
        }
    }

    /// <summary> The window's Tour button: starts its tour, which answers its hint too. </summary>
    public void Start(string key) => Answer(key, start: true);

    private bool Due(TourWindow window) => !_completed().Contains(window.TourKey) && !_hinted().Contains(window.TourKey);

    private TourHint Hint(TourWindow window) =>
        new(window.Target, $"New to the {window.Name}?", window.Body, "Start the tour", () => Answer(window.TourKey, start: true))
        {
            Secondary = "Not now",
            OnSecondary = () => Answer(window.TourKey, start: false),
        };

    private void Answer(string key, bool start)
    {
        if (_shown is not null && _windows[_shownIndex].TourKey == key)
        {
            if (ReferenceEquals(_current(), _shown))
                _dismiss();
            _shown = null;
        }
        var hinted = _hinted();
        if (!hinted.Contains(key))
        {
            hinted.Add(key);
            _save();
        }
        if (start)
            _start(key);
    }
}
