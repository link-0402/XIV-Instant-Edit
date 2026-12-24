using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Loop section's own rules and its handles, keys and drags on the ruler. How clips play round it is in <see cref="PlayGroupFixture"/>.
/// </summary>
internal static class SectionLoopFixture
{
    public static void Run(Action<bool, string> check)
    {
        Rules(check);
        Ruler(check);
    }

    private static void Rules(Action<bool, string> check)
    {
        var section = new SectionLoop();
        check(section is { Span: null, On: false, Start: null }, "loop section: none is set at first");
        section.Set(90, 40, 160);
        check(section is { Span: (40, 90), On: true, Start: 40 },
            "loop section: marked right to left it still runs forward, and marking it turns it on");
        section.Set(159, 160, 160);
        check(section.Span == (158, 160), "loop section: it is never shorter than two frames, also at the end");
        section.Set(-5, 400, 160);
        check(section.Span == (0, 160), "loop section: it stays inside the timeline");
        section.Clear();
        section.Set(0, 1, 1);
        check(section.Span == null, "loop section: a timeline too short for one gets none");

        section.SetFrom(40, 160);
        check(section.Span == (40, 160), "loop section: from here runs to the end while no end is set");
        section.SetTo(90, 160);
        section.SetFrom(60, 160);
        check(section.Span == (60, 90), "loop section: from and to each keep the other end");
        section.SetFrom(100, 160);
        check(section.Span == (100, 160), "loop section: a start past the end drops the old end");
        section.SetTo(50, 160);
        check(section.Span == (0, 50), "loop section: an end before the start drops the old start");

        section.Toggle(160, 0, null);
        check(section is { On: false, Span: (0, 50), Start: null },
            "loop section: turned off it keeps its frames");
        section.Toggle(160, 100, (20, 30));
        check(section is { On: true, Span: (0, 50) }, "loop section: turned on again it takes the frames it had");
        section.Clear();
        section.Toggle(160, 100, (20, 300));
        check(section.Span == (20, 160), "loop section: with none set the selected layer's frames loop");
        section.Clear();
        section.Toggle(160, 100, null);
        check(section.Span == (85, 115), "loop section: with nothing selected about a second round the playhead loops");
        section.Clear();
        section.Toggle(160, 158, null);
        check(section.Span == (130, 160), "loop section: near the end that second fits before it");
        section.Clear();
        section.Toggle(12, 5, null);
        check(section.Span == (0, 12), "loop section: a clip shorter than a second loops whole");

        var (from, on) = (section.Span, section.On);
        section.Clear();
        section.Restore(from, on);
        check(section is { On: true, Span: (0, 12) }, "loop section: a cancelled drag puts it back");
        section.Restore(null, true);
        check(!section.On, "loop section: nothing set never loops");

        section.Set(30, 60, 120);
        check(section.Jump(.2f, .25f, .016f, 4) == null, "loop section: before it, playback plays in");
        check(section.Jump(1.5f, 1.52f, .016f, 4) == null, "loop section: inside it, playback plays on");
        check(section.Jump(1.97f, 1.99f, .016f, 4) == 1, "loop section: an update before its end it starts over");
        check(section.Jump(3, 3.01f, .016f, 4) == 1, "loop section: started past its end it goes to its start");
        check(section.Jump(1.9f, .01f, .016f, 4) == 1, "loop section: a clip that started over from inside it goes back in");
        check(section.Jump(.5f, .01f, .016f, 4) == null, "loop section: a clip played from the start on purpose plays in");
        check(section.Jump(1.2f, float.NaN, .016f, 4) == null && section.Jump(0, .2f, .016f, .5f) == null,
            "loop section: no time or a clip that ends before it changes nothing");
        section.Set(0, 120, 120);
        check(section.Jump(3.9f, 3.99f, .016f, 4) == null, "loop section: the whole clip is the clip's own loop");
        section.Set(30, 32, 120);
        check(section.Jump(1, 1.01f, .25f, 4) == null, "loop section: a hitch in a two-frame section doesn't jump from its start");
    }

    private static void Ruler(Action<bool, string> check)
    {
        var editor = new TimelineEditor(LayerWeightFixture.Doc(LayerWeightFixture.Offset() with { Start = 10, End = 50 }));
        editor.SetWidth(440);
        editor.Snap = false;
        var length = editor.Document.Length;
        var geometry = new TimelineGeometry(Legend: 100, Ruler: 24, Row: 20, Edge: 5, Marker: 9, Layout: editor.Layout);
        TimelineHit Hit(float frame, float y) => editor.HitTest(geometry, new Vector2(100 + editor.View.X(frame), y));
        var undo = editor.History.UndoCount;

        editor.Press(Hit(20, 6), shift: true);
        editor.Drag(36);
        editor.Release();
        check(editor.Section is { On: true, Span: (20, 36) } && editor.Playhead == 0, "loop section: Shift and a drag on the ruler marks it, the playhead stays");
        check(Hit(20, 18) is { Part: TimelinePart.LoopStart } && Hit(36, 18) is { Part: TimelinePart.LoopEnd } && Hit(36, 6) is { Part: TimelinePart.Ruler } &&
              Hit(28, 18) is { Part: TimelinePart.Ruler }, "loop section: its ends are grabbed on the ruler's lower half, the rest still scrubs");

        editor.Press(Hit(36, 18));
        editor.Drag(44);
        check(editor.Section.Span == (20, 44), "loop section: its end drags");
        editor.Drag(3);
        check(editor.Section.Span == (20, 22), "loop section: an end dragged past the other stops beside it");
        editor.Cancel();
        check(editor.Section is { On: true, Span: (20, 36) }, "loop section: Escape puts a dragged end back");

        editor.ToggleLoop();
        editor.Press(Hit(20, 18));
        editor.Drag(12);
        editor.Release();
        check(editor.Section is { On: false, Span: (12, 36) }, "loop section: while it is off its ends still move, and it stays off");

        editor.Press(Hit(30, 6), shift: true);
        editor.Release();
        check(editor.Section is { On: false, Span: (12, 36) } && editor.Playhead == 30, "loop section: Shift and a click only moves the playhead");
        editor.LoopFrom();
        check(editor.Section is { On: true, Span: (30, 36) }, "loop section: I starts it at the playhead");
        editor.LoopTo(length);
        check(Hit(length, 18) is { Part: TimelinePart.LoopEnd } && Hit(length, 6) is { Part: TimelinePart.LengthHandle },
            "loop section: ending with the clip, its end and the length handle share the ruler's height");

        check(editor.SelectedLayerSpan == null, "loop section: with no layer selected there is no layer to loop");
        editor.SelectLayer("m1");
        editor.LoopSelectedLayer();
        check(editor.Section.Span == (10, 50), "loop section: Loop selected layer takes the layer's frames");
        check(editor.History.UndoCount == undo, "loop section: none of it is an edit");
    }
}
