using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>
/// A stretch of a sound's audio a cut takes out, in seconds: from <see cref="At"/> in the audio as the
/// spans before it left it (the output's time from the sound's start), <see cref="Seconds"/> long;
/// <see cref="double.PositiveInfinity"/> cuts to the end. A negative <see cref="Seconds"/> is a repeat:
/// <c>-Seconds</c> of the sound's own audio from <see cref="From"/> play again, inserted at <see cref="At"/>.
/// </summary>
/// <param name="From">
/// Where a repeat's audio starts in the sound as its file holds it, in seconds; before 0 (the sound hadn't started there) it plays silence.
/// </param>
internal readonly record struct TimelineAudioSpan(double At, double Seconds, double From = 0);

/// <summary>
/// Which sounds play across a cut of the motion, and what of their audio the cut takes out so they
/// stay in step with it. No ImGui or Dalamud dependencies.
/// </summary>
internal static class TimelineSoundCuts
{
    /// <summary>
    /// The spans of a sound starting at output frame <paramref name="eventStart"/> whose audio lasts
    /// <paramref name="audioSeconds"/>: at each join after its start that its audio reaches, the frames
    /// the cut removed there as they played, or where the next part goes back in the source, the frames
    /// it plays again (a negative span, so the audio grows); and when the motion's end was trimmed and
    /// the audio runs past the new end, everything from there on. Empty when it crosses no cut.
    /// </summary>
    public static ImmutableArray<TimelineAudioSpan> Spans(TimelineDocument doc, int eventStart, double audioSeconds)
    {
        if (doc.Cuts is not { Whole: false } cuts || cuts.Kept <= 0 || doc.Length <= 0 || !(audioSeconds > 0))
            return [];
        var spans = ImmutableArray.CreateBuilder<TimelineAudioSpan>();
        // Output frames per normal-speed frame: removed frames had no stretch of their own.
        var speed = doc.Length / cuts.Span;
        // The source frame the sound starts on: a repeat's audio comes from the sound where the source frames it plays again were.
        var soundSource = cuts.SourceAt(eventStart, doc.Length);
        double removed = 0;
        for (var i = 0; i < cuts.Joins.Length; i++)
        {
            var at = cuts.PartEnd(i, doc.Length);
            var before = cuts.Parts[i].To;
            var frames = cuts.Parts[i + 1].From - cuts.Parts[i].To;
            if (cuts.Parts[i + 1].Blend)
            {
                // A blend's frames are only a count: with both its joins it takes out the frames between its neighbours it doesn't play.
                var gap = cuts.Parts[i + 2].From - cuts.Parts[i].To;
                frames = gap - cuts.Parts[i + 1].Frames;
                // Longer than the gap between parts in order, it plays nothing again: the sound plays on.
                if (gap >= 0)
                    frames = Math.Max(0, frames);
                i++;
            }
            if (at <= eventStart || frames == 0)
                continue;
            var start = (at - eventStart) / TimelineDocument.Fps;
            if (start >= audioSeconds - removed)
                break;
            var seconds = frames * speed / TimelineDocument.Fps;
            spans.Add(new TimelineAudioSpan(start, seconds, frames < 0 ? (before + frames - soundSource) * speed / TimelineDocument.Fps : 0));
            removed += seconds;
        }
        if (EndTrimmed(cuts) && doc.Length > eventStart)
        {
            var end = (double)(doc.Length - eventStart) / TimelineDocument.Fps;
            if (audioSeconds - removed > end)
                spans.Add(new TimelineAudioSpan(end, double.PositiveInfinity));
        }
        return spans.ToImmutable();
    }

    /// <summary>Whether <paramref name="ev"/>, playing audio <paramref name="audioSeconds"/> long, plays across a cut.</summary>
    public static bool Crosses(TimelineDocument doc, TimelineEvent ev, double audioSeconds) => !Spans(doc, ev.Start, audioSeconds).IsEmpty;

    /// <summary>Whether <paramref name="ev"/>, playing audio <paramref name="audioSeconds"/> long, plays across a repeat.</summary>
    public static bool CrossesRepeat(TimelineDocument doc, TimelineEvent ev, double audioSeconds) => Spans(doc, ev.Start, audioSeconds).Any(s => s.Seconds < 0);

    /// <summary>
    /// Whether the cuts stop before the source's end plays: no motion part reaches it. A copy appended
    /// after the whole motion doesn't trim it; a blend part's frames are only a count.
    /// </summary>
    public static bool EndTrimmed(MotionCuts cuts) => !cuts.Parts.Any(p => !p.Blend && p.To >= cuts.Source);
}
