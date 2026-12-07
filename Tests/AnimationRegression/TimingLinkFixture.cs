using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Linked timing across actors' clips: undo steps carry the id of the linked edit that made them, through undo, redo, amends and gestures.
/// </summary>
internal static class TimingLinkFixture
{
    public static void Run(Action<bool, string> check)
    {
        HistoryLinks(check);
        Groups(check);
        Edits(check);
        Gestures(check);
        Undo(check);
    }

    private static int Parts(TimelineEditor editor) => CutEdits.CutsOf(editor.Document).Parts.Length;

    private static void Undo(Action<bool, string> check)
    {
        var (a, b, _) = Linked(Clip(), Clip());
        a.CutAt(40);
        check(a.Undo() && Parts(a) == 1 && Parts(b) == 1 && a.History.RedoLink != 0 && a.History.RedoLink == b.History.RedoLink,
            "undoing a linked cut undoes it on the linked clip too");
        check(a.Redo() && Parts(a) == 2 && Parts(b) == 2 && b.History.UndoCount == 1, "redoing it redoes it on the linked clip too");

        (a, b, _) = Linked(Clip(), Clip());
        a.CutAt(40);
        b.Commit(b.Document with { Events = [b.Document.Events[0] with { Start = 10 }] });
        check(a.Undo() && Parts(a) == 1 && Parts(b) == 1 && b.Document.Events[0].Start == 60 && a.LastNotice?.Contains("Partner") == true,
            "undoing a linked cut also takes back a later edit on the linked clip, and says so");
        b.Redo();
        check(Parts(b) == 2 && b.Document.Events[0].Start == 60, "the linked clip's redo brings the cut back first");
        b.Redo();
        check(b.Document.Events[0].Start == 10, "then its later edit");

        // A synced layer edited after a linked cut: its undo reaches the partner as a new step there, which the linked undo takes back too.
        var synced = Clip() with { Motion = [Layer with { Sync = "s1" }] };
        (a, b, _) = Linked(synced, synced);
        var sync = new LayerSync();
        void Sync() => sync.Update([new SyncSide(You, a, true), new SyncSide(Partner, b, true)], You);
        Sync();
        a.CutAt(40);
        Sync();
        a.Commit(MotionEdits.Replace(a.Document, a.Document.Motion[0] with { Amount = .5f }));
        Sync();
        check(b.Document.Motion[0].Amount == .5f, "the layer edit after the cut reached the partner");
        a.Undo();
        Sync();
        a.Undo();
        var undos = (a.History.UndoCount, b.History.UndoCount);
        Sync();
        check(Parts(a) == 1 && Parts(b) == 1 && a.Document.Motion[0].Amount == b.Document.Motion[0].Amount &&
              (a.History.UndoCount, b.History.UndoCount) == undos && undos == (0, 0),
            "a linked cut undone after synced layer edits leaves both clips at the start, and layer sync sends nothing more");

        (a, b, _) = Linked(Clip(), Clip());
        a.CutAt(40);
        b.Reset(b.Document);
        check(a.Undo() && Parts(a) == 1 && Parts(b) == 2 && a.LastNotice != null, "a linked clip read again since keeps its cut, and the undo says it was here only");

        var links = default(TimingLinks);
        (a, b, links) = Linked(Clip(), Clip());
        a.CutAt(40);
        links.Update([Side(You, a), Side(Partner, b, settled: false)]);
        check(!a.Undo() && Parts(a) == 2 && Parts(b) == 2 && a.LastNotice?.Contains("Partner") == true, "a busy linked clip refuses the undo on both");

        (a, b, links) = Linked(Clip(), Clip());
        a.CutAt(40);
        links.Unlink(b);
        check(a.Undo() && Parts(a) == 1 && Parts(b) == 2, "an unlinked clip keeps its cut when the other undoes");
    }

    private static void Gestures(Action<bool, string> check)
    {
        var (a, b, _) = Linked(Clip(), Clip());
        a.Snap = false;
        a.SetWidth(440);
        a.Press(new TimelineHit(TimelinePart.LengthHandle, 100));
        a.Drag(120);
        check(b.Document.Length == 100 && b.History.UndoCount == 0, "a length drag previews on the edited clip only");
        a.Release();
        check(Carried(a, b) && a.Document.Length == 120 && a.History.UndoCount == 1, "a length drag lands on the linked clip when released, one step each");

        (a, b, _) = Linked(CutEdits.CutAt(Clip(), 40), CutEdits.CutAt(Clip(), 40));
        a.Snap = false;
        a.SetWidth(440);
        a.Press(new TimelineHit(TimelinePart.ClipRight, 40, Cut: 0));
        a.Drag(30);
        a.Release();
        check(a.Document.Length < 100 && Carried(a, b), "a trimmed part's edge lands on the linked clip when released");

        (a, b, _) = Linked(Clip(), Clip(), partnerSettled: false);
        a.Snap = false;
        a.SetWidth(440);
        a.Press(new TimelineHit(TimelinePart.LengthHandle, 100));
        a.Drag(120);
        check(a.Document.Length == 100 && a.LastNotice?.Contains("Partner") == true, "a drag a linked clip refuses holds, naming the actor");
        a.Release();
        check(a.History.UndoCount == 0 && b.History.UndoCount == 0, "a held drag leaves no step on either clip");

        (a, b, _) = Linked(Clip(), Clip());
        a.BeginFieldEdit();
        a.SetPartLength(0, 50);
        a.SetPartLength(0, 55);
        check(b.Document.Length == 100, "a typed part length previews on the edited clip only");
        a.EndFieldEdit();
        check(Carried(a, b) && b.Document.Length == 55 && a.History.UndoCount == 1, "a typed part length lands on the linked clip as one step when the field is left");

        (a, b, _) = Linked(Clip(), Clip());
        a.Snap = false;
        a.SetWidth(440);
        a.Press(new TimelineHit(TimelinePart.LengthHandle, 100));
        a.Drag(120);
        a.Cancel();
        a.Release();
        check(a.Document.Length == 100 && b.History.UndoCount == 0, "a cancelled drag carries nothing");
        check(a.CutAt(40) && Carried(a, b), "after a cancelled drag the next edit carries as usual");

        (a, b, _) = Linked(Clip(), Clip());
        a.BeginFieldEdit();
        a.SetPartLength(0, 55);
        a.Press(new TimelineHit(TimelinePart.None, 10));
        a.Release();
        check(Carried(a, b) && b.Document.Length == 55, "a click on the timeline that ends a typed part length lands it on the linked clip");

        var joined = CutEdits.SetJoin(CutEdits.CutAt(Clip(), 40), 0, new MotionJoin(6, JoinPlacement.Centered));
        (a, b, _) = Linked(joined, joined);
        a.BeginFieldEdit();
        a.SetJoin(0, new MotionJoin(8, JoinPlacement.Centered));
        a.SetJoin(0, new MotionJoin(6, JoinPlacement.Centered));
        check(CutEdits.CutsOf(a.Document).Joins[0].Frames == 6 && a.LastNotice == null, "a typed join blend taken back to where it began is accepted");
        a.EndFieldEdit();
        check(a.History.UndoCount == 0 && b.History.UndoCount == 0, "and leaves no step on either clip");
        a.BeginFieldEdit();
        a.SetJoin(0, new MotionJoin(8, JoinPlacement.Centered));
        a.SetJoin(0, new MotionJoin(7, JoinPlacement.Centered));
        a.EndFieldEdit();
        check(Carried(a, b) && CutEdits.CutsOf(b.Document).Joins[0].Frames == 7, "a typed join blend lands its last value on the linked clip");
    }

    private static readonly MotionLayer Layer = new("m1", MotionLayerKind.Offset, "Offset 1", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear);

    /// <summary>A 100-frame clip with a sound at frame 60 and a bone layer over the whole clip.</summary>
    private static TimelineDocument Clip(int length = 100) => Doc(length) with
    {
        Events = [new TimelineEvent("s1", "C063", TimelineLane.Sound, 60, 0, false, "", TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty)],
        Motion = [Layer with { End = length }], NextMotionKey = 2,
    };

    /// <summary>You and Partner with linked clips; <paramref name="partnerSettled"/> false makes Partner's clip busy.</summary>
    private static (TimelineEditor A, TimelineEditor B, TimingLinks Links) Linked(TimelineDocument a, TimelineDocument b, bool partnerSettled = true)
    {
        var you = new TimelineEditor(a);
        var partner = new TimelineEditor(b);
        var links = new TimingLinks();
        links.Update([Side(You, you), Side(Partner, partner, settled: partnerSettled)]);
        you.Timing = links;
        partner.Timing = links;
        return (you, partner, links);
    }

    private static bool Carried(TimelineEditor a, TimelineEditor b, int steps = 1) =>
        TimingMatch.Same(a.Document, b.Document) && b.History.UndoCount == steps && a.History.TopLink != 0 && a.History.TopLink == b.History.TopLink;

    private static void Edits(Action<bool, string> check)
    {
        var (a, b, _) = Linked(Clip(), Clip());
        check(a.CutAt(40) && Carried(a, b) && CutEdits.CutsOf(b.Document).Parts.Length == 2, "a cut on one clip lands on the linked clip as one undo step");

        (a, b, _) = Linked(Clip(), Clip());
        a.RemoveRange(20, 30);
        check(Carried(a, b) && b.Document.Length == 90 && b.Document.Events[0].Start == 50 && b.Document.Motion[0].End == 90,
            "a removed range moves the linked clip's events and layers as it moves the edited clip's");

        (a, b, _) = Linked(Clip(), Clip());
        check(a.SetPartLength(0, 60) && Carried(a, b) && b.Document.Length == 60, "a part's new length lands on the linked clip");

        (a, b, _) = Linked(CutEdits.CutAt(CutEdits.CutAt(Clip(), 30), 60), CutEdits.CutAt(CutEdits.CutAt(Clip(), 30), 60));
        a.SelectCut(new TimelineCutSelection(TimelineCutTarget.Part, 1));
        check(a.ToggleSelectedBlend() && Carried(a, b) && CutEdits.CutsOf(b.Document).Parts[1].Blend, "a blend part lands on the linked clip");

        (a, b, _) = Linked(CutEdits.CutAt(Clip(), 40), CutEdits.CutAt(Clip(), 40));
        check(a.SetJoin(0, new MotionJoin(6, JoinPlacement.Centered)) && Carried(a, b) && CutEdits.CutsOf(b.Document).Joins[0].Frames == 6,
            "a join's blend lands on the linked clip");

        (a, b, _) = Linked(Clip(), Clip());
        a.ScaleEvents = true;
        check(a.SetLength(120) && Carried(a, b) && b.Document.Length == 120 && b.Document.Events[0].Start == 72,
            "a new length lands on the linked clip with the edited clip's choice to scale events");

        (a, b, _) = Linked(Clip(), Clip());
        check(a.Repeat(0, 20, copy: true) && Carried(a, b) && b.Document.Length == 120, "a repeat lands on the linked clip");

        (a, b, _) = Linked(Clip(), Clip(), partnerSettled: false);
        check(!a.CutAt(50) && a.History.UndoCount == 0 && b.History.UndoCount == 0 && a.LastNotice?.Contains("Partner") == true,
            "a linked clip that is busy refuses the edit on both, naming the actor");

        var waiting = new TimelineEditor(Clip());
        waiting.EditMotionKeys(0);
        var keysDoc = waiting.Document;
        (a, b, _) = Linked(Clip(), keysDoc);
        check(!a.CutAt(50) && a.History.UndoCount == 0 && ReferenceEquals(b.Document, keysDoc) && a.LastNotice?.Contains("Partner") == true,
            "a linked clip whose motion keys are still being found refuses the edit on both");

        (a, b, _) = Linked(Clip(), Clip());
        a.Timing = null;
        check(a.CutAt(40) && b.History.UndoCount == 0 && a.History.TopLink == 0, "without links an edit stays on its own clip");

        (a, b, _) = Linked(Clip(100), Clip(101));
        check(a.CutAt(40) && Carried(a, b) && TimelineDocument.SameLength(a.Document.Length, b.Document.Length),
            "clips one frame apart both take the cut and stay within a frame");

        (a, b, _) = Linked(Clip(), Clip());
        a.Loops = true;
        b.Loops = true;
        check(a.SetSeam(new MotionJoin(6, JoinPlacement.Centered)) && Carried(a, b) && CutEdits.CutsOf(b.Document).Seam?.Frames == 6,
            "a loop seam lands on a linked clip that loops");

        (a, b, _) = Linked(Clip(), Clip());
        a.Loops = true;
        check(!a.SetSeam(new MotionJoin(6, JoinPlacement.Centered)) && a.History.UndoCount == 0 && b.History.UndoCount == 0 &&
              a.LastNotice?.Contains("Partner") == true, "a linked clip that doesn't loop refuses a loop seam on both");
        check(!a.SetEase(6) && a.History.UndoCount == 0 && b.History.UndoCount == 0, "and a loop ease");

        (a, b, _) = Linked(Clip(), Clip());
        a.Commit(a.Document with { Events = [a.Document.Events[0] with { Start = 10 }] });
        check(b.History.UndoCount == 0 && a.History.TopLink == 0, "an event edit stays on its own clip");
    }

    private static readonly WorkspaceKey You = new(null);
    private static readonly WorkspaceKey Partner = new(Guid.Parse("b3e8d1a4-6c2f-4f97-a015-7d9e3c84b261"));
    private static readonly WorkspaceKey Third = new(Guid.Parse("e0a97c35-1b4d-4e68-92f3-48c1d6b7a2f9"));

    private static TimingSide Side(WorkspaceKey key, TimelineEditor editor, string clip = "clip", bool settled = true) =>
        new(key, editor, settled, clip, key.IsSelf ? "You" : key == Partner ? "Partner" : "Third");

    private static bool Linked(TimingLinks links, TimelineEditor a, TimelineEditor b) =>
        links.PeersOf(a).Any(peer => peer.Editor == b) && links.PeersOf(b).Any(peer => peer.Editor == a);

    private static void Groups(Action<bool, string> check)
    {
        bool Pair(TimelineDocument x, TimelineDocument y)
        {
            var a = new TimelineEditor(x);
            var b = new TimelineEditor(y);
            var links = new TimingLinks();
            links.Update([Side(You, a), Side(Partner, b)]);
            return Linked(links, a, b);
        }

        check(Pair(Doc(100), Doc(100)), "uncut clips of the same length link");
        check(Pair(Doc(100), Doc(101)), "lengths one frame apart still link");
        check(!Pair(Doc(100), Doc(102)), "lengths two frames apart don't link");
        check(!Pair(CutEdits.CutAt(Doc(100), 40), Doc(100)), "a cut clip doesn't link with an uncut one");
        check(Pair(CutEdits.CutAt(Doc(100), 40), CutEdits.CutAt(Doc(100), 40)), "clips cut alike link");
        check(!Pair(CutEdits.CutAt(Doc(100), 40), CutEdits.CutAt(Doc(100), 42)), "cuts two frames apart don't link");
        var parts = CutEdits.CutAt(CutEdits.CutAt(Doc(100), 30), 60);
        check(!Pair(CutEdits.SetBlend(parts, 1, true), parts), "a blend part on one side only doesn't link");
        check(!Pair(Doc(100) with { Expression = true }, Doc(100) with { Expression = true }), "timelines without a clip row never link");

        var x1 = new TimelineEditor(Doc(100));
        var x2 = new TimelineEditor(Doc(100));
        var x3 = new TimelineEditor(Doc(100));
        var group = new TimingLinks();
        group.Update([Side(You, x1), Side(Partner, x2), Side(Third, x3)]);
        check(group.PeersOf(x1).Count == 2 && group.PeersOf(x3).Count == 2, "three matching clips form one group");
        check(group.PeersOf(new TimelineEditor(Doc(100))).Count == 0, "an editor that isn't a side has no peers");

        group.Unlink(x2);
        check(group.PeersOf(x2).Count == 0 && Linked(group, x1, x3), "Unlink takes one clip out of the group, the others stay linked");
        x2.Reset(Doc(100));
        group.Update([Side(You, x1), Side(Partner, x2), Side(Third, x3)]);
        check(group.PeersOf(x2).Count == 0, "the same clip read again stays unlinked");
        group.Update([Side(You, x1), Side(Partner, x2, clip: "other"), Side(Third, x3)]);
        check(Linked(group, x1, x2), "another clip opened on that actor links again");

        var a = new TimelineEditor(Doc(100));
        var b = new TimelineEditor(Doc(100));
        var links = new TimingLinks();
        links.Update([Side(You, a), Side(Partner, b)]);
        var id = links.NewStep(a, links.PeersOf(a));
        a.History.Commit(Doc(90), id);
        b.History.Commit(Doc(90), id);
        var members = links.MembersOf(id, a, out var skipped);
        check(id != 0 && members.Count == 1 && members[0].Editor == b && skipped == 0, "a link step's members are the other clips it was made on");
        check(links.NewStep(a, links.PeersOf(a)) != id, "each link step gets its own id");
        b.Reset(Doc(90));
        members = links.MembersOf(id, a, out skipped);
        check(members.Count == 0 && skipped == 1, "a member that lost the step is skipped");

        var c = new TimelineEditor(Doc(100));
        var d = new TimelineEditor(Doc(100));
        links = new TimingLinks();
        links.Update([Side(You, c), Side(Partner, d)]);
        id = links.NewStep(c, links.PeersOf(c));
        c.History.Commit(Doc(90), id);
        d.History.Commit(Doc(90), id);
        links.Update([Side(You, c), Side(Partner, d, clip: "other")]);
        check(links.MembersOf(id, c, out skipped).Count == 0 && skipped == 1, "a member that opened another clip is skipped");
        links.Update([Side(You, c), Side(Partner, d)]);
        links.Unlink(d);
        check(links.MembersOf(id, c, out skipped).Count == 0 && skipped == 1, "an unlinked member is skipped");
    }

    private static TimelineDocument Doc(int length) => new(length, length, null, [], 1);

    private static void HistoryLinks(Action<bool, string> check)
    {
        var start = Doc(100);
        var history = new TimelineHistory(start);
        var one = Doc(90);
        history.Commit(one, 7);
        check(history.TopLink == 7, "a tagged commit's step carries its link id");
        history.Undo();
        check(history.RedoLink == 7 && history.TopLink == 0, "an undone tagged step keeps its id on the redo side");
        history.Redo();
        check(history.TopLink == 7 && ReferenceEquals(history.Current, one), "a redone step gets its id back");

        history = new TimelineHistory(start);
        var a = Doc(90);
        var b = Doc(80);
        var c = Doc(70);
        history.Commit(a, 7);
        history.Commit(b);
        history.Commit(c);
        var later = history.UndoThrough(7);
        check(later == 2 && ReferenceEquals(history.Current, start), "undoing through a link step takes the later steps with it");
        check(history.RedoLink == 7, "the link step is the first to redo");
        history.Redo();
        history.Redo();
        history.Redo();
        check(ReferenceEquals(history.Current, c) && history.TopLink == 0 && history.Holds(7), "redo brings back the link step and the later steps");

        var before = history.Current;
        check(history.UndoThrough(99) == -1 && ReferenceEquals(history.Current, before), "undoing through an id it doesn't hold undoes nothing");

        history = new TimelineHistory(start);
        history.Begin();
        history.Preview(Doc(60));
        history.End(5);
        check(history.TopLink == 5, "a gesture ended with an id tags its step");
        history.Amend(Doc(55));
        check(history.TopLink == 5, "an amend keeps the step's id");

        history.Reset(Doc(40));
        check(!history.Holds(5) && history.TopLink == 0, "a reset forgets the ids with the steps");

        history = new TimelineHistory(start, capacity: 2);
        history.Commit(Doc(91), 1);
        history.Commit(Doc(92), 2);
        history.Commit(Doc(93), 3);
        check(!history.Holds(1) && history.Holds(2) && history.Holds(3), "a step trimmed off the history takes its id with it");

        history = new TimelineHistory(start);
        history.Commit(Doc(91));
        check(history.TopLink == 0 && history.RedoLink == 0, "an untagged commit carries no id");
    }
}
