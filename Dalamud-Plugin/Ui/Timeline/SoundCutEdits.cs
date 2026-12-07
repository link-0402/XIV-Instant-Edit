using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// What cutting a sound short does to the document (<see cref="SoundTrim"/>): the sound's edit takes the cut, which every event
/// playing that sound shares, and a cut start dragged on the canvas moves those events so the audio after it stays where it was.
/// No ImGui or Dalamud dependencies.
/// </summary>
internal static class SoundCutEdits
{
    /// <summary>
    /// What a sound bar's edge drag works from: the sound, its edit at the press, each alternative's length before any cut, and the
    /// alternative the grabbed event is pinned to (its bar is that one's length), null for none.
    /// </summary>
    internal sealed record SoundCut(TimelineSoundKey Key, TimelineSoundEdit Edit, ImmutableArray<double> Full, int? Alternative = null);

    /// <summary>Whole frames, rounded, for <paramref name="seconds"/>.</summary>
    public static int Frames(double seconds) => (int)Math.Round(seconds * TimelineDocument.Fps);

    /// <summary>
    /// How many frames <paramref name="cut"/>'s sound plays with <paramref name="edit"/>, as its bar shows: the pinned alternative after the
    /// cut, else the longest.
    /// </summary>
    public static int PlayedFrames(SoundCut cut, TimelineSoundEdit edit)
    {
        if (cut.Full.IsDefaultOrEmpty)
            return 0;
        var seconds = SoundTrim.Seconds(cut.Full, edit);
        return TimelineWindowViews.SoundFrames((float)(cut.Alternative is { } at && at >= 0 && at < seconds.Length ? seconds[at] : seconds.Max()));
    }

    /// <summary>
    /// <paramref name="doc"/> with <paramref name="edit"/> for <paramref name="key"/>; with <paramref name="moveStarts"/>, every event playing
    /// that sound moves later by as much as the cut start grew (earlier as it shrank), in whole frames, so its audio stays in place. When the
    /// events can't move that far (the clip's start or end), the cut start changes only as far as they move.
    /// </summary>
    public static TimelineDocument Cut(TimelineDocument doc, TimelineSoundKey key, TimelineSoundEdit edit, bool moveStarts)
    {
        if (!moveStarts || doc.Events.IsDefault)
            return TimelineEdits.SetSound(doc, key, edit);
        var before = doc.SoundEdits.GetValueOrDefault(key)?.PlayFrom ?? 0;
        var shift = Frames((edit.PlayFrom ?? 0) - before);
        var playing = doc.Events.Where(ev => TimelineSoundKey.Of(ev) == key).Select(ev => ev.Key).ToList();
        var applied = shift == 0 ? 0 : TimelineEdits.ClampMoveDelta(doc, playing, shift);
        if (applied != shift)
        {
            var from = before + (double)applied / TimelineDocument.Fps;
            edit = edit with { PlayFrom = (float)from <= 0 ? null : (float)from };
        }
        var next = TimelineEdits.SetSound(doc, key, edit);
        return applied == 0 ? next : TimelineEdits.Move(next, playing, applied);
    }

    /// <summary>
    /// The end dragged to <paramref name="endFrame"/> on the timeline, for the event starting at <paramref name="start"/>: the cut's end in the
    /// file, clamped (<see cref="SoundTrim.Clamp"/>).
    /// </summary>
    public static TimelineSoundEdit EndAt(SoundCut cut, int start, int endFrame) =>
        SoundTrim.Clamp(cut.Edit with { PlayTo = (float)((cut.Edit.PlayFrom ?? 0) + (double)(endFrame - start) / TimelineDocument.Fps) }, cut.Full);

    /// <summary>The start of the cut moved by <paramref name="delta"/> frames from where it was at the press, clamped; it stops before a cut end.</summary>
    public static TimelineSoundEdit StartBy(SoundCut cut, int delta)
    {
        var from = (cut.Edit.PlayFrom ?? 0) + (double)delta / TimelineDocument.Fps;
        if (cut.Edit.PlayTo is { } to)
            from = Math.Min(from, to - SoundTrim.MinSeconds);
        return SoundTrim.Clamp(cut.Edit with { PlayFrom = (float)from }, cut.Full);
    }

    /// <summary>The cut ending at <paramref name="playhead"/> for sound <paramref name="ev"/>; null when the playhead isn't inside what it plays.</summary>
    public static TimelineSoundEdit? EndAtPlayhead(SoundCut cut, TimelineEvent ev, int playhead) =>
        playhead > ev.Start && playhead < ev.Start + PlayedFrames(cut, cut.Edit) ? EndAt(cut, ev.Start, playhead) : null;
}
