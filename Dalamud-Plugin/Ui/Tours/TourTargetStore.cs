using System.Numerics;

namespace InstantEdit.Ui.Tours;

/// <summary>
/// Where a control was drawn: its screen rectangle, the viewport it is in and the frame; the popup or modal window it
/// is in, null when it is in neither, which the bubble keeps off; and whether its window shows it, not scrolled away.
/// </summary>
internal readonly record struct TourMark(Vector2 Min, Vector2 Max, uint Viewport, int Frame, TourRect? Popup = null, bool Shown = true);

/// <summary>
/// The controls tours point at, as the windows drew them. Each id keeps the first mark of a frame, so a row drawn
/// many times points at its first copy. Dalamud-free; <see cref="TourTargets"/> fills it from ImGui.
/// </summary>
internal sealed class TourTargetStore
{
    private readonly Dictionary<string, TourMark> _marks = new(StringComparer.Ordinal);

    public void Mark(string id, Vector2 min, Vector2 max, uint viewport, int frame, TourRect? popup = null, bool shown = true)
    {
        if (Has(id, frame))
            return;
        _marks[id] = new TourMark(min, max, viewport, frame, popup, shown);
    }

    /// <summary> The id was marked in <paramref name="frame"/> already. </summary>
    public bool Has(string id, int frame) => _marks.TryGetValue(id, out var kept) && kept.Frame == frame;

    /// <summary> The id's mark, when it was drawn at most <paramref name="maxAge"/> frames before <paramref name="frame"/>. </summary>
    public bool TryGet(string id, int frame, int maxAge, out TourMark mark)
        => _marks.TryGetValue(id, out mark) && frame - mark.Frame <= maxAge && frame >= mark.Frame;

    /// <summary> As <see cref="TryGet"/>, and its window shows it: what a tour can point at. </summary>
    public bool TryGetShown(string id, int frame, int maxAge, out TourMark mark)
        => TryGet(id, frame, maxAge, out mark) && mark.Shown;

    // ---- Scrolling the controls a tour wants into view ----

    /// <summary> Milliseconds after the mouse wheel last turned during which no window is scrolled for a tour: the user is scrolling. </summary>
    public const long WheelQuietMs = 1200;

    private string? _wanted;
    private string? _wantedToo;
    private long _wheelAt = long.MinValue / 2;

    /// <summary> The controls the running tour points at now, or would once its target goes missing; null for none. </summary>
    public void Want(string? target, string? lost)
    {
        _wanted = target;
        _wantedToo = lost;
    }

    public bool Wants(string id) => string.Equals(id, _wanted, StringComparison.Ordinal) || string.Equals(id, _wantedToo, StringComparison.Ordinal);

    /// <summary> The mouse wheel turned at <paramref name="now"/>. </summary>
    public void Wheel(long now) => _wheelAt = now;

    /// <summary>
    /// A wanted control <paramref name="height"/> tall, hidden in a view <paramref name="view"/> tall, is scrolled into view: not while
    /// the user scrolls, and not when it can't fit.
    /// </summary>
    public bool MayScroll(string id, float height, float view, long now) => Wants(id) && height <= view && now - _wheelAt >= WheelQuietMs;

    /// <summary>
    /// A control from <paramref name="top"/> to <paramref name="bottom"/> shows in a view from <paramref name="viewTop"/> to
    /// <paramref name="viewBottom"/>: all of it, or as much as the view holds of one taller than it.
    /// </summary>
    public static bool ShowsIn(float top, float bottom, float viewTop, float viewBottom)
    {
        var seen = Math.Min(bottom, viewBottom) - Math.Max(top, viewTop);
        return seen >= Math.Min(bottom - top, viewBottom - viewTop) - 1;
    }

    /// <summary> Every id marked at most <paramref name="maxAge"/> frames before <paramref name="frame"/>. </summary>
    public IEnumerable<(string Id, TourMark Mark)> Recent(int frame, int maxAge)
        => _marks.Where(pair => frame - pair.Value.Frame <= maxAge && frame >= pair.Value.Frame).Select(pair => (pair.Key, pair.Value));

    // ---- The marked menu item under the mouse ----

    private string? _hovered;
    private int _hoveredFrame;

    /// <summary> The mouse is over the id's control in <paramref name="frame"/>. </summary>
    public void Hover(string id, int frame)
    {
        _hovered = id;
        _hoveredFrame = frame;
    }

    /// <summary> The id the mouse was over at most <paramref name="maxAge"/> frames before <paramref name="frame"/>; null for none. </summary>
    public string? Hovered(int frame, int maxAge) => _hovered is not null && frame - _hoveredFrame <= maxAge && frame >= _hoveredFrame ? _hovered : null;

    // ---- Recording for tests ----

    /// <summary> The longest a test may have marks taken without a tour, in milliseconds. </summary>
    public const long MaxRecordMs = 600_000;

    // The clock time recording for a test ends at; 0 when it is off.
    private long _recordUntil;

    /// <summary>
    /// Marks are taken without a tour or hint until <paramref name="ms"/> after <paramref name="now"/>, for XIV Bridge's
    /// tour_targets tool. It ends by itself, so a test that never turns it off can't leave it on; calling again extends it.
    /// </summary>
    public void RecordFor(long now, long ms) => Interlocked.Exchange(ref _recordUntil, now + Math.Clamp(ms, 1, MaxRecordMs));

    public void StopRecording() => Interlocked.Exchange(ref _recordUntil, 0);

    /// <summary> The milliseconds recording for a test has left at <paramref name="now"/>; 0 when it is off. </summary>
    public long RecordingLeft(long now) => Math.Max(0, Interlocked.Read(ref _recordUntil) - now);
}
