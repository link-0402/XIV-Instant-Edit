using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// The part of the timeline that plays again and again (Loop section), in timeline frames of the shared playhead. One for every actor,
/// held by the play group (<see cref="TimelinePlayGroup.Section"/>); playback only, so nothing of it is saved or undone.
/// </summary>
internal sealed class SectionLoop
{
    /// <summary>The shortest section, in frames.</summary>
    public const int MinFrames = 2;

    // How far back the time goes when a clip started over by itself, in seconds: less is the clock's own jitter.
    private const float StartedOver = .1f;
    // Times this near count as the same, in seconds.
    private const float Rounding = .001f;
    // The most a jump looks ahead, in seconds, so a hitch doesn't cut the section short.
    private const float MaxAhead = .05f;

    /// <summary>The section's frames, kept while it is off; null when none is set.</summary>
    public (int From, int To)? Span { get; private set; }

    /// <summary>Whether playback loops the section.</summary>
    public bool On { get; private set; }

    /// <summary>The section's first frame while it loops, which Back to the start goes to; null while it is off.</summary>
    public int? Start => On ? Span?.From : null;

    /// <summary>
    /// Sets the section between two frames in any order, inside a timeline <paramref name="length"/> frames long, at least
    /// <see cref="MinFrames"/> long, and turns it on. Nothing on a timeline too short for one.
    /// </summary>
    public void Set(int a, int b, int length)
    {
        if (length < MinFrames)
            return;
        var from = Math.Clamp(Math.Min(a, b), 0, length - MinFrames);
        Span = (from, Math.Clamp(Math.Max(a, b), from + MinFrames, length));
        On = true;
    }

    /// <summary>Starts the section at <paramref name="frame"/>; it keeps its end when that lies after it, else goes on to the timeline's end.</summary>
    public void SetFrom(int frame, int length) => Set(frame, Span is { } span && span.To >= frame + MinFrames ? span.To : length, length);

    /// <summary>Ends the section at <paramref name="frame"/>; it keeps its start when that lies before it, else begins with the timeline.</summary>
    public void SetTo(int frame, int length) => Set(Span is { } span && span.From <= frame - MinFrames ? span.From : 0, frame, length);

    /// <summary>
    /// Turns the loop on or off. Turned on with no section set, it takes <paramref name="fallback"/> (the selected layer's frames), else
    /// about a second round <paramref name="playhead"/>.
    /// </summary>
    public void Toggle(int length, int playhead, (int From, int To)? fallback)
    {
        if (On)
        {
            On = false;
            return;
        }
        if (Span is { } known && known.From <= length - MinFrames)
        {
            Set(known.From, known.To, length);
            return;
        }
        const int half = TimelineDocument.Fps / 2;
        var (from, to) = fallback is { } picked && Math.Min(picked.To, length) - Math.Max(picked.From, 0) >= MinFrames ? picked
            // Near an end the second moves inside the timeline whole.
            : (Math.Clamp(playhead - half, 0, Math.Max(0, length - 2 * half)), Math.Clamp(playhead - half, 0, Math.Max(0, length - 2 * half)) + 2 * half);
        Set(from, to, length);
    }

    public void Clear()
    {
        Span = null;
        On = false;
    }

    /// <summary>Puts back a section as it was, for a cancelled drag.</summary>
    public void Restore((int From, int To)? span, bool on) => (Span, On) = (span, on && span != null);

    /// <summary>
    /// Where playback goes on from (seconds) when it leaves the section: past its end, or started over by the clip itself from inside it;
    /// null to play on. <paramref name="before"/> and <paramref name="now"/> are the last update's time and this one's, <paramref name="step"/>
    /// what an update plays: a jump comes an update early, so a section that ends with the clip never shows the clip's first frame.
    /// Before the section it plays in. A section over everything that plays (<paramref name="end"/>) is the clip's own loop.
    /// </summary>
    public float? Jump(float before, float now, float step, float end)
    {
        if (!On || Span is not { } span || !float.IsFinite(now))
            return null;
        var from = span.From / (float)TimelineDocument.Fps;
        var to = Math.Min(span.To / (float)TimelineDocument.Fps, end);
        if (to - from < 1f / TimelineDocument.Fps || span.From == 0 && to >= end - PlayGroupRules.Drift)
            return null;
        // Never so far ahead that the jump would land past the end again.
        var ahead = Math.Clamp(step, 0, Math.Min(MaxAhead, (to - from) / 2));
        if (now + ahead >= to - Rounding)
            return from;
        return now < from && before >= from && before - now > StartedOver ? from : null;
    }
}
