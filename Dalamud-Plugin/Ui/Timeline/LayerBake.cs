using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// A clip with some layers baked over it for the draw thread (<see cref="BonePosing"/>), or why it can't be, kept for those layers, the
/// clip, the partner tracks and whether a Close loop follows. A bake that left a Fix clipping layer out (no pass worked out yet, see
/// <see cref="ClipFix.Apply"/>) is kept too, until <see cref="ClipFix.Version"/> says a pass has been kept since.
/// </summary>
internal sealed class LayerBake
{
    private (MotionLayer[] Before, MotionClip Clip, MotionLinkSet? Links, bool Closes, int Passes, MotionClip? Baked, string? Problem)? cached;

    /// <summary>
    /// <paramref name="clip"/> with <paramref name="before"/> baked over it, link layers following <paramref name="links"/>, as Live and the
    /// save bake them, a smooth reading the seam as <paramref name="closes"/> says (<see cref="MotionEvaluator.Apply"/>'s closesLoop). Read
    /// only. Throws for a layer naming a bone the skeleton lacks. A Motion keys layer takes only keys a search already found, and a Fix
    /// clipping layer only a pass already worked out, unless <paramref name="search"/> (for a one-off ask, never every frame).
    /// <paramref name="complete"/> is false when either was left out; a bake still waiting for its keys isn't kept. Through a drag
    /// (<paramref name="dragging"/>) the last bake of as many layers stands, so dragging an earlier layer doesn't bake the clip every frame.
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
        MotionClip? baked = null;
        string? problem = null;
        var keys = true;
        var leftOut = false;
        // Read before the bake: a pass kept while it runs makes the next ask bake again.
        var passes = ClipFix.Version;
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
        var made = (before, clip, links, closes, leftOut ? passes : -1, baked, problem);
        // A bake still waiting for its keys isn't kept: the next frame tries again.
        if (keys)
            cached = made;
        return baked ?? throw new InvalidDataException(problem);
    }
}
