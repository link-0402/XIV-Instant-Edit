using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>Another actor whose clip can be mirrored along: its workspace, its actor's name and its own Mirror animation.</summary>
internal readonly record struct MirrorSide(WorkspaceKey Key, string Name, MirrorControl Control);

/// <summary>
/// Mirror animation for one workspace's body clip: turning it on (once its motion is read, on a task) and off, whether what it shows is
/// mirrored, and the notes on what stayed as it was. Mirroring with the partners goes through every actor's own control
/// (<see cref="ITimelineHost.Mirror"/>). Framework thread only.
/// </summary>
internal sealed class MirrorControl(TimelineSession session, MotionDecode decode, BlenderMotionPanel motion, ITimelineHost host, WorkspaceKey key,
    Func<TimelineEditor?> body, Func<TimelineEvent, (AtchEntry Base, TimelinePropPlace Place)?> attach)
{
    // Asked for and not started: the state wanted, on the clip it was asked on.
    private (bool State, string Clip)? wanted;
    private readonly MirrorState state = new();
    private (string Skeleton, MotionFlip Flip)? flip;
    private (TimelineDocument Document, IReadOnlyList<StayedProp> Props)? stayed;

    /// <summary>Mirror animation is on here.</summary>
    public bool On => body() is { } current && MirrorEdits.On(current.Document);

    /// <summary>What this clip shows is the mirror of what it showed when it was opened, saved since or not.</summary>
    public bool State => body() is { } current && session.Source is { } source &&
        state.Of(TimelineSession.ClipKey(source), current.Document, source.MotionTarget.BaseHash ?? source.MotionTarget.Resource.Hash);

    /// <summary>A body clip is open here.</summary>
    public bool Open => body() != null;

    /// <summary>A change of <see cref="State"/> asked for here isn't in yet.</summary>
    public bool Busy => wanted != null || motion.Mirroring;

    private string? Clip => session.Source is { } source ? TimelineSession.ClipKey(source) : null;

    /// <summary>Why Mirror animation can't be switched now; null when it can.</summary>
    public string? Unavailable => body() is not { } current ? "This timeline has no body motion."
        : Busy ? "Wait for the motion to finish loading."
        : On ? session.Busy ? "Wait for the timeline to finish." : FlipNow() == null ? "Choose the skeleton first." : null
        : motion.MirrorUnavailable(current) is { } why && !Loading(current) ? why : null;

    // The motion is on its way: asking for the mirror waits for it.
    private bool Loading(TimelineEditor current) => session.Source is { } source && motion.MirrorUnavailable(current) == BlenderMotionPanel.MotionLoading && !decode.FailedFor(source);

    /// <summary>Makes what the clip shows mirrored or not (<see cref="State"/>), as one undo step, now or once its motion is read.</summary>
    public void Set(bool mirrored)
    {
        if (Clip is not { } clip || body() == null || State == mirrored)
            return;
        wanted = (mirrored, clip);
        Start();
    }

    /// <summary>Every framework update: starts what waited for the motion, and follows what the clip plays.</summary>
    public void Poll()
    {
        _ = State;
        Start();
    }

    private void Start()
    {
        if (wanted is not { } want)
            return;
        if (body() is not { } current || Clip != want.Clip || State == want.State)
        {
            wanted = null;
            return;
        }
        if (session.Busy || current.Gesture != TimelineGesture.None || current.History.InGesture)
            return;
        if (On)
        {
            // Its layers are mirrored back too, which waits for the skeleton.
            if (FlipNow() is not { } back)
                return;
            wanted = null;
            current.Unmirror(back);
        }
        else if (motion.MirrorUnavailable(current) is not { } why)
        {
            wanted = null;
            motion.Mirror(current);
        }
        else if (!Loading(current))
        {
            wanted = null;
            motion.Say(why);
        }
    }

    /// <summary>Forgets a mirror asked for and not started: its clip or the window closes.</summary>
    public void Forget() => wanted = null;

    /// <summary>The mirror of the skeleton the clip is edited on; null while that isn't known.</summary>
    public MotionFlip? FlipNow()
    {
        if (session.EditingSkeleton() is not { } skeleton)
            return null;
        if (flip is not { } made || made.Skeleton != skeleton.Fingerprint)
            flip = made = (skeleton.Fingerprint, new MotionFlip(skeleton));
        return made.Flip;
    }

    /// <summary>What a mirrored clip left as it was, each with a button that brings it along: its props first, then the other actors' clips.</summary>
    public IEnumerable<StatusNote> Notes()
    {
        if (body() is not { } current || !On)
            yield break;
        var enabled = !session.ReadOnly;
        if (Stayed(current) is { Count: > 0 } props)
            yield return new StatusNote("mirror-prop", StatusKind.Warning, TimelineWindowViews.MirrorPropStayed(props), TimelineWindowViews.MirrorPropButton(props),
                () => current.MirrorProps(props), ButtonEnabled: enabled);
        var others = host.MirrorWith(key);
        foreach (var other in others)
            if (other.Control.State != State && !other.Control.Busy)
            {
                var why = other.Control.Unavailable;
                var (text, button) = TimelineWindowViews.MirrorOther(other.Key.IsSelf, others.Count > 1 ? other.Name : null);
                yield return new StatusNote("mirror-partner:" + other.Key.Id, StatusKind.Warning, text, button, () => host.Mirror([other.Key], State),
                    ButtonTooltip: why, ButtonEnabled: why == null);
            }
    }

    // Asked for every frame, worked out once per document. A prop placed for the first time teaches its attach point, so none found is asked again.
    private IReadOnlyList<StayedProp> Stayed(TimelineEditor current)
    {
        if (stayed is not { } known || !ReferenceEquals(known.Document, current.Document) || known.Props.Count == 0)
            stayed = known = (current.Document, FlipNow() is { } now ? MirrorEdits.Stayed(current.Document, now, attach) : []);
        return known.Props;
    }
}
