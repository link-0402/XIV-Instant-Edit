using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// A clip with some layers baked over it for the draw thread (<see cref="BonePosing"/>), or why it can't be, kept for those layers, the
/// clip, the partner tracks and whether a Close loop follows. A bake that left a Fix clipping layer out (no pass worked out yet, see
/// <see cref="ClipFix.Apply"/>) is kept too, until <see cref="ClipFix.Version"/> says a pass has been kept since, and one without its motion
/// keys (no search has found them yet) until <see cref="MotionKeyMarkers.Version"/> says keys have been found since.
/// </summary>
internal sealed class LayerBake
{
    private (MotionLayer[] Before, MotionClip Clip, MotionLinkSet? Links, bool Closes, int Passes, MotionClip? Baked, string? Problem)? cached;
    // The last bake without its motion keys, and the versions before it. Apart from cached, which a drag goes on showing.
    private (MotionLayer[] Before, MotionClip Clip, MotionLinkSet? Links, bool Closes, int Passes, int Keys, MotionClip Baked)? waiting;

    /// <summary>
    /// <paramref name="clip"/> with <paramref name="before"/> baked over it, link layers following <paramref name="links"/>, as Live and the
    /// save bake them, a smooth reading the seam as <paramref name="closes"/> says (<see cref="MotionEvaluator.Apply"/>'s closesLoop). Read
    /// only. Throws for a layer naming a bone the skeleton lacks. A Motion keys layer takes only keys a search already found, and a Fix
    /// clipping layer only a pass already worked out, unless <paramref name="search"/> (for a one-off ask, never every frame).
    /// <paramref name="complete"/> is false when either was left out; such a bake never answers a one-off ask. Through a drag
    /// (<paramref name="dragging"/>) the last bake of as many layers stands, so dragging an earlier layer doesn't bake the clip every frame;
    /// one without its motion keys only stands for the layers it was baked with.
    /// </summary>
    public MotionClip Get(MotionClip clip, MotionLayer[] before, MotionLinkSet? links, bool closes, bool dragging, out bool complete, bool search = false)
    {
        if (cached is { } kept && ReferenceEquals(kept.Clip, clip) &&
            (kept.Before.SequenceEqual(before, ReferenceEqualityComparer.Instance) && ReferenceEquals(kept.Links, links) && kept.Closes == closes ||
             dragging && kept.Before.Length == before.Length) &&
            // A bake that left a Fix clipping layer out never answers a one-off ask, which works the pass out.
            (kept.Passes < 0 || kept.Passes == ClipFix.Version && !search))
        {
            complete = kept.Passes < 0;
            return kept.Baked ?? throw new InvalidDataException(kept.Problem);
        }
        if (!search && waiting is { } last && ReferenceEquals(last.Clip, clip) &&
            last.Before.SequenceEqual(before, ReferenceEqualityComparer.Instance) && ReferenceEquals(last.Links, links) && last.Closes == closes &&
            last.Keys == MotionKeyMarkers.Version && (last.Passes < 0 || last.Passes == ClipFix.Version))
        {
            complete = false;
            return last.Baked;
        }
        MotionClip? baked = null;
        string? problem = null;
        var keys = true;
        var leftOut = false;
        // Read before the bake: a pass kept or keys found while it runs make the next ask bake again.
        var passes = ClipFix.Version;
        var found = MotionKeyMarkers.Version;
        try
        {
            baked = new MotionClip(clip.Skeleton, clip.Duration, clip.Samples) { Loops = clip.Loops, SourceTracks = clip.SourceTracks, HipsOnHara = clip.HipsOnHara };
            baked.CopyFrom(clip);
            // The draw thread never searches for motion keys: until a search has found them, the bake has no retime. Nor does it work
            // out a Fix clipping pass: until Live or the marks search has, the bake leaves the layer out.
            keys = MotionEvaluator.Apply(baked, before, links: links, searchMarkers: search, clipOnlyCached: !search, clippingLeftOut: _ => leftOut = true,
                closesLoop: closes);
        }
        catch (InvalidDataException e)
        {
            // Kept too, so a broken layer isn't baked again every frame.
            baked = null;
            problem = e.Message;
        }
        complete = keys && !leftOut;
        // Without its keys (never a broken layer, which leaves keys true) it waits apart, so a drag still shows the last bake that had them.
        if (keys)
            (cached, waiting) = ((before, clip, links, closes, leftOut ? passes : -1, baked, problem), null);
        else
            waiting = (before, clip, links, closes, leftOut ? passes : -1, found, baked!);
        return baked ?? throw new InvalidDataException(problem);
    }
}
