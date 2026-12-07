using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>A timing edit run on one clip: the document it made, what the frames that went took, which limit stopped it and why it was refused.</summary>
internal readonly record struct TimingResult(TimelineDocument Doc, CutRemoval Removed = default, CutLimit Limit = CutLimit.None, string? Refused = null);

/// <summary>A timing edit that can run again on another linked clip <paramref name="on"/>: its document and its Motion keys plan.</summary>
internal delegate TimingResult TimingStep(TimelineEditor on, TimelineDocument doc, MotionKeyPlan? keys);

/// <summary>
/// Linked timing: a timing edit (a cut, a length, a part's speed, a blend) made here runs on every clip linked with this one
/// (<see cref="Timing"/>), or on none when one of them refuses it.
/// </summary>
internal sealed partial class TimelineEditor
{
    /// <summary>The clips linked with this one; null keeps every edit on this clip.</summary>
    public ITimingPeers? Timing { get; set; }

    /// <summary>The link id the step being committed carries (<see cref="Commit"/>, <see cref="Change"/>); 0 outside a linked edit.</summary>
    private long pendingLink;

    /// <summary>The timing edit the running drag or field edit last previewed, carried to the linked clips when it ends.</summary>
    private TimingStep? gestureTiming;

    /// <summary>
    /// <paramref name="next"/>, this clip's result of <paramref name="step"/> from <paramref name="from"/>, landed by <paramref name="land"/>
    /// and carried to every linked clip. Nothing is carried when it changed nothing here. When a linked clip refuses it nothing lands anywhere
    /// and <see cref="LastNotice"/> says why. During a drag or field edit only this clip previews it, and the linked clips take it when that
    /// ends.
    /// </summary>
    private bool Carry(TimelineDocument from, TimelineDocument next, TimingStep step, Func<bool> land)
    {
        if (ReferenceEquals(next, from) || Timing?.PeersOf(this) is not { Count: > 0 } peers)
            return land();
        if (!PeersAccept(peers, step, next, out var results))
            return false;
        if (History.InGesture)
        {
            gestureTiming = step;
            return land();
        }
        var id = Timing.NewStep(this, peers);
        pendingLink = id;
        bool landed;
        try { landed = land(); }
        finally { pendingLink = 0; }
        if (landed)
            foreach (var (peer, doc) in results)
                peer.Editor.CommitLinked(doc, id);
        return landed;
    }

    /// <summary>
    /// Runs <paramref name="step"/> on each linked clip's document with its own Motion keys plan; false, saying why in
    /// <see cref="LastNotice"/>, when one is busy, its keys are still found, it refuses, or it would come out with other timing than
    /// <paramref name="own"/>.
    /// </summary>
    private bool PeersAccept(IReadOnlyList<TimingPeer> peers, TimingStep step, TimelineDocument own, out List<(TimingPeer Peer, TimelineDocument Next)> results)
    {
        results = [];
        foreach (var peer in peers)
        {
            if (!peer.Settled)
                return Declined(TimelineWindowViews.TimingBusy(peer.Name));
            var doc = peer.Editor.Document;
            var keys = peer.Editor.KeyPlan;
            if (keys == null && MotionEdits.MotionKeysLayer(doc) != null)
                return Declined(TimelineWindowViews.TimingKeysUnknown(peer.Name));
            var result = step(peer.Editor, doc, keys);
            if ((LimitNotice(result.Limit) ?? result.Refused ?? result.Removed.Refused) is { } reason)
                return Declined(TimelineWindowViews.TimingRefusedOn(peer.Name, reason));
            if (ReferenceEquals(result.Doc, doc) || !TimingMatch.Same(own, result.Doc))
                return Declined(TimelineWindowViews.TimingMismatch(peer.Name));
            results.Add((peer, result.Doc));
        }
        return true;
    }

    /// <summary>
    /// During a drag: whether a linked clip refuses <paramref name="step"/>, which made <paramref name="next"/> from <paramref name="start"/>,
    /// so the drag holds where it last could be (<see cref="LastNotice"/> says why); otherwise the step is kept for when the drag ends.
    /// </summary>
    private bool PeersHold(TimelineDocument start, TimelineDocument next, TimingStep step)
    {
        if (ReferenceEquals(next, start) || Timing?.PeersOf(this) is not { Count: > 0 } peers)
            return false;
        if (!PeersAccept(peers, step, next, out _))
            return true;
        gestureTiming = step;
        return false;
    }

    /// <summary>
    /// A drag or field edit ends: the timing edit it last showed lands on the linked clips, and its step here takes the same link id.
    /// When a linked clip refuses it now, this clip goes back to where the drag began and <see cref="LastNotice"/> says why.
    /// </summary>
    private void FinishTiming()
    {
        var step = gestureTiming;
        gestureTiming = null;
        if (step == null || History.GestureStart is not { } start || ReferenceEquals(start, Document) || Timing?.PeersOf(this) is not { Count: > 0 } peers)
            return;
        if (!PeersAccept(peers, step, Document, out var results))
        {
            History.Cancel();
            return;
        }
        var id = Timing.NewStep(this, peers);
        History.End(id);
        foreach (var (peer, doc) in results)
            peer.Editor.CommitLinked(doc, id);
    }

    /// <summary>
    /// Undo. A linked edit's step is undone on every clip it was made on that can still follow, each going back to just before it with any
    /// later steps there (their redo brings them back); <see cref="LastNotice"/> says what came along, or that it was here only. A busy
    /// linked clip refuses it on all.
    /// </summary>
    private bool LinkedUndo()
    {
        // A step still open (a gizmo drag) ends first, so the step undone here is the one the linked clips undo.
        EndOpenEdit();
        var link = History.TopLink;
        if (link == 0 || Timing == null)
            return History.Undo();
        var members = Timing.MembersOf(link, this, out var skipped);
        foreach (var member in members)
            if (!member.Settled)
                return Declined(TimelineWindowViews.TimingBusy(member.Name));
        string? notice = null;
        foreach (var member in members)
            if (member.Editor.History.UndoThrough(link) is > 0 and var later)
                notice ??= TimelineWindowViews.TimingAlsoUndid(member.Name, later);
        if (!History.Undo())
            return false;
        LastNotice = notice ?? (skipped > 0 ? TimelineWindowViews.TimingUndoneHereOnly : null);
        return true;
    }

    /// <summary>Redo. A linked edit's step is redone on every clip it was made on whose next redo is that step; a busy one refuses it on all.</summary>
    private bool LinkedRedo()
    {
        EndOpenEdit();
        var link = History.RedoLink;
        if (link == 0 || Timing == null)
            return History.Redo();
        var members = Timing.MembersOf(link, this, out var skipped);
        foreach (var member in members)
            if (!member.Settled)
                return Declined(TimelineWindowViews.TimingBusy(member.Name));
        if (!History.Redo())
            return false;
        foreach (var member in members)
            if (member.Editor.History.RedoLink == link)
                member.Editor.History.Redo();
        LastNotice = skipped > 0 ? TimelineWindowViews.TimingRedoneHereOnly : null;
        return true;
    }

    /// <summary>Ends a drag's or field edit's step here, carrying its timing edit to the linked clips first.</summary>
    private void EndOpenEdit()
    {
        FinishTiming();
        History.End();
    }

    /// <summary><paramref name="edit"/>'s result on linked clip <paramref name="on"/>, which refuses a loop seam or ease when it doesn't loop.</summary>
    private static TimingResult OnLoop(TimelineEditor on, TimelineDocument doc, Func<TimelineDocument> edit) =>
        on.Loops ? new(edit()) : new(doc, Refused: TimelineWindowViews.CloseLoopNoLoop);

    private bool Declined(string notice)
    {
        LastNotice = notice;
        return false;
    }

    /// <summary>A linked clip's step of a timing edit made on another clip, carrying its link id; false during a drag or when it changes nothing.</summary>
    internal bool CommitLinked(TimelineDocument next, long link)
    {
        if (gesture != TimelineGesture.None || History.InGesture || ReferenceEquals(next, Document))
            return false;
        History.Commit(TimelineEdits.ReleasePack(Document, next, ResidentMotions), link);
        return true;
    }

    /// <summary><paramref name="next"/>, a repeat of <paramref name="doc"/>, with copied props from mods on Summon 0 as on the edited clip.</summary>
    private static TimingResult Repeated(TimelineDocument doc, TimelineDocument next, CutRemoval removed, CutLimit limit, bool copy)
    {
        if (!copy)
            return new(next, removed, limit);
        var slotted = TimelineEdits.ModPropSlots(doc, next, out var error);
        return error == null ? new(slotted, removed, limit) : new(doc, removed, limit, error);
    }
}
