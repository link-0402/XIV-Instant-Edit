using System.Collections.Immutable;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// A sound cut short on the canvas: its bar's right edge cuts the end, its left edge the start (moving every event that plays the sound
/// so the rest stays in place), each drag one undo step; the cut is shared by those events, and lips follow it in the same edit.
/// </summary>
internal static class SoundCutEditsFixture
{
    private const string Path = "sound/test/ring.scd";
    private static readonly TimelineSoundKey Key = new(Path, 0);
    private static readonly ImmutableArray<double> Full = [10.0];
    private static readonly TimelineSoundEdit Initial = new([new TimelineSoundAlternative("o0", 0, null, 100, 0, 0, null, null)], false);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Edits(check);
        EndDrag(check);
        StartDrag(check);
        Modifiers(check);
        Lips(check);
        Shown(check);
        ShorterAdded(check);
        Pasted(check);
    }

    /// <summary>A changed sound pasted into another clip brings its changes in the same undo step, unless that clip already plays the sound.</summary>
    private static void Pasted(Action<bool, string> check)
    {
        static TimelineDocument With(TimelineDocument doc, TimelineSoundEdit edit) => doc with { SoundEdits = doc.SoundEdits.Add(Key, edit) };
        static void Copy(TimelineSoundEdit edit)
        {
            var from = Editor(With(Doc(Sound("t1", 30)), edit));
            from.Select("t1");
            from.Copy();
        }
        var edit = Initial with { PlayTo = 4f, FadeOut = 1f, VolumeDb = -6f };
        Copy(edit);
        var to = Editor(Doc());
        check(to.Paste() && to.Document.SoundEdits.GetValueOrDefault(Key) == edit && to.LastNotice == null && to.History.UndoCount == 1,
            "a pasted sound brings its cut, fade and volume, as one undo step");
        check(to.Undo() && to.Document.Events.IsEmpty && to.Document.SoundEdits.IsEmpty, "undo takes the sound and its changes away");
        var plays = Editor(Doc(Sound("t1", 100)));
        check(plays.Paste() && plays.Document.Events.Length == 2 && plays.Document.SoundEdits.IsEmpty && plays.LastNotice != null,
            "a clip that already plays the sound keeps it as it is there, and a notice says so");
        var other = Initial with { VolumeDb = 3f };
        var edited = Editor(With(Doc(Sound("t1", 100)), other));
        check(edited.Paste() && edited.Document.SoundEdits[Key] == other && edited.LastNotice != null, "a clip's own changes to the sound stay");
        var alike = Editor(With(Doc(Sound("t1", 100)), edit));
        check(alike.Paste() && alike.LastNotice == null, "the same changes there already need no notice");
        Copy(edit with { Alternatives = [.. edit.Alternatives, new TimelineSoundAlternative("a1", 0, "sound/test/added.scd", 50, 0, 0, null, null)] });
        var added = Editor(Doc());
        check(added.Paste() && added.Document.Events.Length == 1 && added.Document.SoundEdits.IsEmpty && added.LastNotice != null,
            "changes that add a sound stay behind, as its file isn't copied, and a notice says so");
        Copy(edit);
        var plain = Editor(Doc(Sound("t1", 30)));
        plain.Select("t1");
        plain.Copy();
        var unchanged = Editor(Doc());
        check(unchanged.Paste() && unchanged.Document.SoundEdits.IsEmpty && unchanged.LastNotice == null, "a later copy of an unchanged sound brings none");
    }

    /// <summary>A start cut set before a shorter sound came into the set stops short of that sound's end when written.</summary>
    private static void ShorterAdded(Action<bool, string> check)
    {
        var set = ScdModelFixture.RandomSet(2);
        var read = ScdModel.Read(set);
        var lengths = read.Sounds[0].Entries.Select(e => read.Audio[e.Audio].Seconds).ToArray();
        var edit = TimelineSoundEdits.Initial(read, 0) with { PlayFrom = (float)(lengths.Max() - .01) };
        var written = TimelineSoundEdits.ApplyModel(set, 0, edit, _ => null).Model;
        check(lengths.Min() < lengths.Max() - .01 && written.Sounds[0].Entries.All(e => written.Audio[e.Audio].Seconds > 0),
            "a start cut past a shorter sound's end still writes, leaving every sound some audio");
    }

    private static void Shown(Action<bool, string> check)
    {
        var before = new SoundFiles.SoundShown(null, [], Initial, [], ["o0"], null, null) { Seconds = [10.0], FullSeconds = [10.0] };
        var cut = Initial with { PlayTo = 4f };
        check(SoundFiles.Reworks(cut, before) && !SoundFiles.Reworks(Initial, before) && SoundFiles.Reworks(Initial with { VolumeDb = 3 }, before) &&
              SoundFiles.Reworks(Initial with { Gain = 2 }, before), "a new cut or dB reworks the audio (a percent-era gain too), chances alone don't");
        check(!SoundFiles.Reworks(cut, before with { Edit = cut }) && SoundFiles.CutChanged(cut with { FadeOut = 1f }, cut),
            "the same cut again doesn't, a new fade does");
        var held = SoundFiles.Waiting(before, cut, Initial, held: true);
        check(held is { Pending: true, Working: false, Cutting: true } && held.Seconds.SequenceEqual([4.0]) && ReferenceEquals(held.Edit, cut),
            "while a cut is dragged the sound shows the cut length at once, waiting, not working");
        var working = SoundFiles.Waiting(before, cut, Initial, held: false);
        check(working is { Working: true, Pending: false } && working.Seconds.SequenceEqual([4.0]), "while it is written, the cut length shows too");
        var other = SoundFiles.Waiting(before, cut with { Alternatives = [] }, Initial, held: false);
        check(other.Seconds.SequenceEqual([10.0]), "a change besides the cut keeps the lengths it had until written");
        check(SoundFiles.Waiting(before, Initial with { VolumeDb = 3 }, Initial, held: false) is { Working: true, Cutting: false } louder &&
              louder.Seconds.SequenceEqual([10.0]), "a new dB waits as a volume change and keeps the lengths");
        var shown = before with { Edit = cut };
        check(SoundFilePanel.MatchMs(shown, null!, 0, 0) == 10000, "Match length after a cut stores the length before it, so the wait follows later cuts");
        check(SoundFiles.WithFull(before with { Edit = null, Seconds = [7.0] }, null, 0, _ => null).FullSeconds.SequenceEqual([7.0]),
            "without a cut the full lengths are the lengths");
        check(SoundFiles.WithFull(shown with { Seconds = [4.0] }, before with { Edit = Initial with { PlayTo = 6f } }, 0, _ => null).FullSeconds.SequenceEqual([10.0]),
            "a new cut keeps the full lengths it knew");
    }

    private static TimelineEvent Sound(string key, int start) =>
        new(key, "C063", TimelineLane.Sound, start, 0, false, Path, TimelineAccess.Editable, null, false,
            ImmutableDictionary<string, double>.Empty.Add("SoundIndex", 0).Add("Loop", 1));

    private static TimelineDocument Doc(params TimelineEvent[] events) => new(600, 600, null, [.. events], 1);

    private static TimelineEvent Get(TimelineDocument doc, string key) => doc.Events.Single(ev => ev.Key == key);

    private static TimelineEditor Editor(TimelineDocument doc)
    {
        var editor = new TimelineEditor(doc);
        editor.SoundCutOf = ev => ev.Magic == "C063" ? new SoundCutEdits.SoundCut(Key, editor.Document.SoundEdits.GetValueOrDefault(Key) ?? Initial, Full) : null;
        return editor;
    }

    private static TimelineHit Edge(TimelinePart part, float frame, string key) => new(part, frame, TimelineLane.Sound, key);

    private static void Edits(Action<bool, string> check)
    {
        var cut = new SoundCutEdits.SoundCut(Key, Initial, Full);
        check(SoundCutEdits.PlayedFrames(cut, Initial) == 300 && SoundCutEdits.EndAt(cut, 30, 180).PlayTo == 5f,
            "the end dragged to a frame cuts the file there, counted from the sound's start");
        check(SoundCutEdits.EndAt(cut, 30, 400).PlayTo == null && SoundCutEdits.StartBy(cut, 0).PlayFrom == null,
            "an edge at the file's own end or start stores no cut");
        check(SoundCutEdits.StartBy(cut, 600).PlayFrom is { } far && far < 10f && far >= 9.8f, "the start cut stops short of the sound's end");
        check(SoundCutEdits.EndAtPlayhead(cut, Sound("t1", 30), 90)?.PlayTo == 2f && SoundCutEdits.EndAtPlayhead(cut, Sound("t1", 30), 20) == null &&
              SoundCutEdits.EndAtPlayhead(cut, Sound("t1", 30), 400) == null,
            "End at playhead cuts where the playhead is, only inside the sound");

        var doc = Doc(Sound("t1", 30), Sound("t2", 200));
        var moved = SoundCutEdits.Cut(doc, Key, Initial with { PlayFrom = 1f }, moveStarts: true);
        check(Get(moved, "t1").Start == 60 && Get(moved, "t2").Start == 230 && moved.SoundEdits[Key].PlayFrom == 1f,
            "a start cut moves every event playing the sound by as much");
        var typed = SoundCutEdits.Cut(doc, Key, Initial with { PlayFrom = 1f }, moveStarts: false);
        check(Get(typed, "t1").Start == 30 && Get(typed, "t2").Start == 200 && typed.SoundEdits[Key].PlayFrom == 1f,
            "a typed start cut leaves the events where they are");
        var back = SoundCutEdits.Cut(moved, Key, Initial, moveStarts: true);
        check(Get(back, "t1").Start == 30 && Get(back, "t2").Start == 200, "taking the start cut back moves them back");

        // Events that can't move as far (the clip's end) take the cut start only as far as they move, so the audio stays in place.
        var late = Doc(Sound("t1", 595));
        var clamped = SoundCutEdits.Cut(late, Key, Initial with { PlayFrom = 1f }, moveStarts: true);
        check(Get(clamped, "t1").Start == 599 && clamped.SoundEdits[Key].PlayFrom is { } partial && Math.Abs(partial - 4f / 30) < 1e-4,
            "a start cut whose events can't move that far cuts only as far as they move");
        var early = Doc(Sound("t1", 2), Sound("t2", 60));
        var cutEarly = SoundCutEdits.Cut(early, Key, Initial with { PlayFrom = 1f }, moveStarts: false);
        var backEarly = SoundCutEdits.Cut(cutEarly, Key, Initial with { PlayFrom = 1f - 10f / 30 }, moveStarts: true);
        check(Get(backEarly, "t1").Start == 0 && Get(backEarly, "t2").Start == 58 &&
              backEarly.SoundEdits[Key].PlayFrom is { } less && Math.Abs(less - (1f - 2f / 30)) < 1e-4,
            "taking a start cut back stops where the first event reaches frame 0");
        check(SoundCutEdits.StartBy(cut with { Edit = Initial with { PlayTo = 3f } }, 150).PlayFrom is { } before && before <= 2.9f + 1e-4,
            "the start cut stops before a cut end instead of pushing it later");

        // A pinned event's bar is its alternative's length: its end is dragged from there.
        var set = new SoundCutEdits.SoundCut(Key, Initial, [5.0, 20.0], Alternative: 0);
        check(SoundCutEdits.PlayedFrames(set, Initial) == 150 && SoundCutEdits.PlayedFrames(set with { Alternative = null }, Initial) == 600,
            "a pinned bar ends where its own sound does");
        check(TimelineWindowViews.SoundFrames(5.001f) == 150 && TimelineWindowViews.SoundFrames(5.01f) == 151,
            "a block's padding past a frame doesn't add one");
    }

    private static void EndDrag(Action<bool, string> check)
    {
        var editor = Editor(Doc(Sound("t1", 30), Sound("t2", 200)));
        editor.Press(Edge(TimelinePart.RightEdge, 330, "t1"));
        check(editor.Gesture == TimelineGesture.SoundCutEnd && editor.CuttingSound?.Key == Key, "a sound bar's right edge starts an end cut");
        editor.Drag(180, alt: true);
        editor.Drag(200, alt: true);
        editor.Drag(180, alt: true);
        editor.Release();
        check(editor.Document.SoundEdits.GetValueOrDefault(Key)?.PlayTo == 5f && Get(editor.Document, "t1").Start == 30 && editor.CuttingSound == null,
            "dragging the end cuts the sound and leaves its start");
        check(editor.Undo() && !editor.Document.SoundEdits.ContainsKey(Key) && !editor.Undo(), "the whole drag is one undo step");
    }

    private static void StartDrag(Action<bool, string> check)
    {
        var editor = Editor(Doc(Sound("t1", 30), Sound("t2", 200)));
        editor.Press(Edge(TimelinePart.LeftEdge, 30, "t1"));
        check(editor.Gesture == TimelineGesture.SoundCutStart, "a sound bar's left edge starts a start cut");
        editor.Drag(60, alt: true);
        editor.Release();
        check(editor.Document.SoundEdits.GetValueOrDefault(Key)?.PlayFrom == 1f && Get(editor.Document, "t1").Start == 60 && Get(editor.Document, "t2").Start == 230,
            "dragging the start cuts the file and moves the events playing it, so the rest stays in place");
        check(editor.Undo() && Get(editor.Document, "t1").Start == 30 && Get(editor.Document, "t2").Start == 200 && !editor.Document.SoundEdits.ContainsKey(Key),
            "one undo takes back the cut and the moves");
    }

    private static void Modifiers(Action<bool, string> check)
    {
        var editor = Editor(Doc(Sound("t1", 30)));
        editor.Press(Edge(TimelinePart.RightEdge, 330, "t1"), ctrl: true);
        check(editor.Gesture != TimelineGesture.SoundCutEnd, "Ctrl on a sound's edge selects instead of cutting");
        editor.Release();
        var uncuttable = new TimelineEditor(Doc(Sound("t1", 30))) { SoundCutOf = _ => null };
        uncuttable.Press(Edge(TimelinePart.RightEdge, 330, "t1"));
        check(uncuttable.Gesture is not (TimelineGesture.SoundCutEnd or TimelineGesture.SoundCutStart), "a sound that can't be cut has no edges to drag");
        uncuttable.Release();
    }

    private static void Lips(Action<bool, string> check)
    {
        var doc = LipSyncLinks.Add(Doc(Sound("t1", 30)), Sound("t1", 30), 300, out var lips);
        var editor = Editor(doc);
        // As the workspace's: the sound's length as the document being settled leaves it.
        editor.History.SoundFrames = sound =>
            (editor.History.Settling ?? editor.Document).SoundEdits.GetValueOrDefault(Key) is { } edit
                ? TimelineWindowViews.SoundFrames((float)SoundTrim.Seconds(Full, edit).Max()) : 300;
        editor.Press(Edge(TimelinePart.RightEdge, 330, "t1"));
        editor.Drag(180, alt: true);
        check(Get(editor.Document, lips!).Duration == 150, "lips take the cut length while the end is dragged");
        editor.Release();
        check(Get(editor.Document, lips!).Duration == 150 && editor.History.Settling == null, "and keep it once the drag ends");
    }
}
