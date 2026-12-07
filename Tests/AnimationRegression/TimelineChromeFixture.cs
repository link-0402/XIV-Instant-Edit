using System.Collections.Immutable;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The Timeline and Bones windows' chrome rules that need no game: which status notes show and in what order, the Animations
/// button's tooltip, the dock's tabs and width, the header's frame and time, the layer menu's order, which selection the side
/// panel shows, the Bones window's kept line, the layer settings' summary line, the Bones window's layer strip and which layers
/// get its breakdown row.
/// How they look is checked in game.
/// </summary>
internal static class TimelineChromeFixture
{
    /// <summary> Runs every chrome check. </summary>
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Status(check);
        Unfinished(check);
        Dock(check);
        Header(check);
        Follow(check);
        Menu(check);
        Selection(check);
        SideViews(check);
        Kept(check);
        Summary(check);
        Strip(check);
        Breakdown(check);
        FreeCamera(check);
    }

    /// <summary>
    /// The free camera's motion: its pose from the game camera's spot and look-at, turns, moves and the wheel's speed steps.
    /// The hook and the keys are checked in game.
    /// </summary>
    private static void FreeCamera(Action<bool, string> check)
    {
        static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-4f;
        var at = new Vector3(1, 2, 3);
        var look = Vector3.Normalize(new Vector3(-2, 1, -4));
        var pose = FreeCameraMotion.From(at, at + look * 3);
        check(pose.Position == at && Near(FreeCameraMotion.Forward(pose), look), "Free camera: looks where the game camera looked");
        check(Near(FreeCameraMotion.LookAt(pose), at + look), "Free camera: its look-at is a metre ahead");
        check(FreeCameraMotion.From(at, at) == new FreeCameraPose(at, 0, 0), "Free camera: a look-at on the spot looks level along +Z");
        var level = pose with { Pitch = 0 };
        check(Near(FreeCameraMotion.Right(level), Vector3.Normalize(Vector3.Cross(FreeCameraMotion.Forward(level), Vector3.UnitY))),
            "Free camera: right is forward × up, as on the game's camera");
        var up = FreeCameraMotion.Up(pose);
        check(MathF.Abs(up.Length() - 1) < 1e-4f && MathF.Abs(Vector3.Dot(up, FreeCameraMotion.Forward(pose))) < 1e-4f && up.Y > 0,
            "Free camera: up is square to the look and above it");
        check(MathF.Abs(Vector3.Cross(FreeCameraMotion.Forward(pose), up).Y) < 1e-4f, "Free camera: pitched, the view doesn't roll");
        check(Near(FreeCameraMotion.Up(level), Vector3.UnitY), "Free camera: level, up is straight up");

        var turned = FreeCameraMotion.Turn(pose, 0.5f, 0.1f);
        check(MathF.Abs(turned.Yaw - pose.Yaw - 0.5f) < 1e-5f && MathF.Abs(turned.Pitch - pose.Pitch - 0.1f) < 1e-5f, "Free camera: turns as the game's angles do");
        check(FreeCameraMotion.Turn(pose, 0, 10).Pitch == FreeCameraMotion.MaxPitch && FreeCameraMotion.Turn(pose, 0, -10).Pitch == -FreeCameraMotion.MaxPitch,
            "Free camera: never looks straight up or down");
        check(MathF.Abs(FreeCameraMotion.Turn(pose with { Yaw = 3 }, 1, 0).Yaw - (4 - MathF.Tau)) < 1e-5f, "Free camera: the yaw stays within a turn");
        check(FreeCameraMotion.Turn(pose, float.NaN, 0) == pose, "Free camera: a broken turn is ignored");
        // The game's DirV sits above the view's pitch by a gap (0.2 rad measured): its limits stop where the pose stops, both ways.
        var (dirVMin, dirVMax) = FreeCameraMotion.GameLimits(0.11f, -0.09f);
        check(MathF.Abs(dirVMax - 0.11f - (FreeCameraMotion.MaxPitch + 0.09f)) < 1e-5f && MathF.Abs(0.11f - dirVMin - (FreeCameraMotion.MaxPitch - 0.09f)) < 1e-5f,
            "Free camera: the game's turn stops where its look stops");

        var ahead = FreeCameraMotion.Step(pose, new FreeCameraInput(1, 0, 0, false), 2, 1);
        check(Near(ahead.Position, at + look * 2), "Free camera: W flies where it looks");
        check(Near(FreeCameraMotion.Step(pose, new FreeCameraInput(1, 0, 0, true), 2, 1).Position, at + look * 2 * FreeCameraMotion.FastFactor), "Free camera: Shift goes faster");
        check(Near(FreeCameraMotion.Step(pose, new FreeCameraInput(0, 0, -1, false), 2, 0.5f).Position, at - Vector3.UnitY), "Free camera: Q goes straight down");
        var slant = FreeCameraMotion.Step(pose, new FreeCameraInput(1, 1, 1, false), 2, 1);
        check(MathF.Abs(Vector3.Distance(slant.Position, at) - 2) < 1e-4f, "Free camera: a slant isn't faster");
        check(FreeCameraMotion.Step(pose, new FreeCameraInput(1, 0, 0, false), 2, -1) == pose, "Free camera: no time, no move");

        check(MathF.Abs(FreeCameraMotion.Speed(2, 1) - 2 * FreeCameraMotion.WheelStep) < 1e-5f && FreeCameraMotion.Speed(2, 0) == 2, "Free camera: a wheel notch steps the speed");
        check(FreeCameraMotion.Speed(40, 10) == FreeCameraMotion.MaxSpeed && FreeCameraMotion.Speed(0.2f, -10) == FreeCameraMotion.MinSpeed, "Free camera: the speed keeps to its limits");
        check(!TimelineToolbar.FreeCameraTip(1.5f).Contains("...") && !TimelineToolbar.FreeCameraTip(1.5f).Contains('…'), "Free camera: no ellipsis in its tooltip");

        InputId[] taken = [InputId.MOVE_FORE, InputId.MOVE_STRIFE_R, InputId.MOVE_AND_STEER, InputId.JUMP, InputId.PAD_JUMPANDCANCELCAST,
            InputId.MOVE_DESCENT, InputId.MOVE_RETENTION, InputId.MOVE_ANGLE_DESCENT];
        check(taken.All(id => FreeCameraMotion.TakesControl((int)id)), "Free camera: moving and jumping are kept from the game");
        InputId[] kept = [InputId.CAMERA_LEFT, InputId.CAMERA_ZOOMIN, InputId.CAMERA_MOUSE_OK, InputId.CAM_TILT_UP, InputId.CAMERA_LOOKING,
            InputId.ESC, InputId.CANCEL, InputId.MOUSE_OK, InputId.MENU_MAIN, InputId.CMD_CHAT, InputId.HOTBAR_SET_1, InputId.HIDE_GUI,
            InputId.KEY_SCREENSHOT, InputId.GROUP_POSE, InputId.PAD_CAMERA_LOCK_ON_ONLY, InputId.AUTORUN_KEY, InputId.AUTORUN_PAD, InputId.NotFound,
            InputId.FACE, InputId.SWARD, InputId.ATTACK, InputId.WALK, InputId.REST, InputId.HOTBAR_1_1, InputId.HOTBAR_EX_B, InputId.HOT_PAD_LL,
            InputId.HOT_PAD_RD_R, InputId.TARGET_NEXT, InputId.CIRCLE_ENEMY, InputId.BUDDY_TARGET, InputId.PAD_LOCKANDSIT, InputId.PAD_DRAWN_SWORD,
            InputId.PAD_MACRO_99, InputId.PAD_DISMOUNT];
        check(!kept.Any(id => FreeCameraMotion.TakesControl((int)id)),
            "Free camera: skills, the weapon, targeting, the camera's controls, menus, chat, Escape and autorun stay the game's");

        const byte left = (byte)MouseButtonFlags.LBUTTON, right = (byte)MouseButtonFlags.RBUTTON, middle = (byte)MouseButtonFlags.MBUTTON;
        check(FreeCameraMotion.DragButtons(left | right) == left && FreeCameraMotion.DragButtons(left | right | middle) == (left | middle),
            "Free camera: with both mouse buttons down the game sees a left drag, so the character doesn't walk");
        check(FreeCameraMotion.DragButtons(left) == left && FreeCameraMotion.DragButtons(right) == right && FreeCameraMotion.DragButtons(0) == 0,
            "Free camera: one mouse button alone is the game's as ever");

        // Space from the game: flying or in GPose, the UI hidden or no bones on the character, something to play, the game has the keyboard.
        check(TimelineWorkspace.GameSpacePlays(true, false, false, true, true), "Free camera: Space plays the Timeline while it flies or in GPose, wherever the mouse is");
        check(!TimelineWorkspace.GameSpacePlays(true, false, true, true, true), "Free camera: with the bones on the character, Space is theirs");
        check(TimelineWorkspace.GameSpacePlays(true, true, true, true, true), "Free camera: with the UI hidden, Space plays with the bones on the character too");
        check(!TimelineWorkspace.GameSpacePlays(true, false, false, false, true), "Free camera: with nothing to play, Space stays the free camera's");
        check(!TimelineWorkspace.GameSpacePlays(true, true, false, true, false), "Free camera: a window or a text field with the keyboard keeps Space");
        check(!TimelineWorkspace.GameSpacePlays(false, true, false, true, true), "Free camera: off outside GPose, Space doesn't play from the game");
    }

    /// <summary> The Bones window's breakdown row shows only for the layers whose keys it reads. </summary>
    private static void Breakdown(Action<bool, string> check)
    {
        check(BoneEditor.ShowsBreakdown(MotionLayerKind.Offset) && BoneEditor.ShowsBreakdown(MotionLayerKind.Pose) && !BoneEditor.ShowsBreakdown(MotionLayerKind.Pin) && !BoneEditor.ShowsBreakdown(MotionLayerKind.LookAt), "Breakdowns only for offset and pose layers");
    }

    /// <summary> The Bones window's layer strip: its arrows step between keys, and a click near a key picks it. </summary>
    private static void Strip(Action<bool, string> check)
    {
        var layer = Offset() with
        {
            Keys = [.. new[] { 10, 20, 40 }.Select(frame =>
                new MotionKey(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", new(Vector3.Zero, Quaternion.Identity, Vector3.One))))],
        };
        check(LayerStrip.Previous(layer, 20) == 10 && LayerStrip.Next(layer, 20) == 40, "Strip: steps around a key");
        check(LayerStrip.Previous(layer, 10) == null && LayerStrip.Next(layer, 40) == null, "Strip: nothing past the ends");
        check(LayerStrip.KeyNear(layer, 22, 3) == 20, "Strip: a click near a key picks it");
        check(LayerStrip.KeyNear(layer, 30, 3) == null, "Strip: a click between keys picks none");
        check(LayerStrip.KeyNear(layer, 15, 5) == 10, "Strip: a tie picks the earlier key");
    }

    /// <summary> The layer settings' line on a layer's bones, by kind; one bone or pin reads singular. </summary>
    private static void Summary(Action<bool, string> check)
    {
        check(LayerPanel.Summary(Kind(MotionLayerKind.Amplitude, bones: ["a", "b"])) == "Limited to 2 bones", "Summary: amplitude");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Amplitude)) == "All bones", "Summary: amplitude without a list");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Offset, keyed: ["a", "b", "c", "a"])) == "3 bones keyed", "Summary: offset counts keyed bones once");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Symmetry, bones: ["a", "b"])) == "Copies 2 bones", "Summary: symmetry");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Pin, pins: 3)) == "3 pins", "Summary: pins");
        check(LayerPanel.Summary(Kind(MotionLayerKind.LookAt, bones: ["a", "b", "c"])) == "Turns 3 bones", "Summary: look at");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Noise, bones: ["a"])) == "Wobbles 1 bone", "Summary: noise, one bone");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Swing)) == "Swings no bones", "Summary: swing without a list");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Smooth)) == "Smooths every bone", "Summary: smooth without a list");
        check(LayerPanel.Summary(Kind(MotionLayerKind.Repeat)) == "Repeats every bone" && LayerPanel.Summary(Kind(MotionLayerKind.Repeat, bones: ["a"])) == "Repeats 1 bone",
            "Summary: repeat, with and without a list");
    }

    /// <summary>
    /// A layer of <paramref name="kind"/> shaped like <see cref="Offset"/>: <paramref name="bones"/> as its bones, each
    /// <paramref name="keyed"/> name a one-bone key at frames 0, 1, 2 and so on, and <paramref name="pins"/> pins.
    /// </summary>
    private static MotionLayer Kind(MotionLayerKind kind, string[]? bones = null, string[]? keyed = null, int pins = 0) =>
        new("m1", kind, "Layer 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Bones: bones is null ? default : [.. bones],
            Keys: keyed is null ? default : [.. keyed.Select((bone, frame) =>
                new MotionKey(frame, ImmutableDictionary<string, BoneTransform>.Empty.Add(bone, new(Vector3.Zero, Quaternion.Identity, Vector3.One))))],
            Pins: [.. Enumerable.Range(0, pins).Select(i => new MotionPin($"p{i}"))]);

    /// <summary> The clip view's Bones kept line: all or some kept, then the highest index when one is known. </summary>
    private static void Kept(Action<bool, string> check)
    {
        check(BonesKeptPage.KeptText(40, 40, 103) == "All 40 kept · highest index 103", "Bones kept: all");
        check(BonesKeptPage.KeptText(37, 40, 103) == "37 of 40 kept · highest index 103", "Bones kept: some");
        check(BonesKeptPage.KeptText(37, 40, -1) == "37 of 40 kept", "Bones kept: no index known");
    }

    private static readonly ImmutableDictionary<string, double> NoValues = ImmutableDictionary<string, double>.Empty;

    /// <summary> An event shaped like TimelineEditorFixture's. </summary>
    private static TimelineEvent Ev(string key, TimelineLane lane, int start, int duration = 0, bool resizable = false,
        TimelineAccess access = TimelineAccess.Editable, string? group = null, string magic = "C063", string path = "") =>
        new(key, magic, lane, start, duration, resizable, path, access, access == TimelineAccess.Editable ? null : "Kept as is", false, NoValues, group);

    /// <summary> An offset layer "m1" over frames 0 to 60 with one key, as LayerWeightFixture's. </summary>
    private static MotionLayer Offset() =>
        new("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", new(Vector3.Zero, Quaternion.Identity, Vector3.One)))]);

    /// <summary> A 100-frame document with <paramref name="events"/> on the lanes and <paramref name="layers"/> as its bone layers. </summary>
    internal static TimelineDocument Doc(TimelineEvent[] events, params MotionLayer[] layers) =>
        new TimelineDocument(100, 100, null, [.. events], 1) { Motion = [.. layers], NextMotionKey = 2 };

    /// <summary> The Edit menu shows the selection's items: a cut first, then a bone layer, then events, else nothing. </summary>
    private static void Selection(Action<bool, string> check)
    {
        var doc = Doc([Ev("e1", TimelineLane.Sound, 10, 20, true)], Offset());
        var editor = new TimelineEditor(doc);
        check(TimelineCanvas.SelectionMenuOf(editor) == SelectionMenu.None, "Edit menu: nothing selected");
        editor.Select("e1");
        check(TimelineCanvas.SelectionMenuOf(editor) == SelectionMenu.Events, "Edit menu: an event");
        editor.SelectLayer("m1");
        check(TimelineCanvas.SelectionMenuOf(editor) == SelectionMenu.Layer, "Edit menu: a bone layer");
        editor.SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
        check(TimelineCanvas.SelectionMenuOf(editor) == SelectionMenu.Cut, "Edit menu: the loop seam");
        editor.ClearSelection();
        check(TimelineCanvas.SelectionMenuOf(editor) == SelectionMenu.None, "Edit menu: cleared");
    }

    /// <summary> The side panel's view: a cut first, then a bone layer, then one event or one group, then several, else the clip. </summary>
    private static void SideViews(Action<bool, string> check)
    {
        var doc = Doc([Ev("e1", TimelineLane.Sound, 10, 20, true), Ev("e2", TimelineLane.Sound, 40, 10, true, group: "g"),
            Ev("e3", TimelineLane.Sound, 60, 10, true, group: "g")], Offset());
        var editor = new TimelineEditor(doc);
        check(SidePanel.ViewFor(editor) == SideView.Clip, "Side panel: nothing selected shows the clip");
        editor.Select("e1");
        check(SidePanel.ViewFor(editor) == SideView.Event, "Side panel: one event");
        editor.Select("e2", ctrl: true);
        check(SidePanel.ViewFor(editor) == SideView.Several, "Side panel: events from different groups");
        // Selecting one event of a group selects the whole group: e2 and e3.
        editor.Select("e2");
        check(editor.Selected.Count == 2 && SidePanel.ViewFor(editor) == SideView.Event, "Side panel: one group counts as one event");
        editor.SelectLayer("m1");
        check(SidePanel.ViewFor(editor) == SideView.Layer, "Side panel: a bone layer");
        editor.SelectCut(new TimelineCutSelection(TimelineCutTarget.Seam, -1));
        check(SidePanel.ViewFor(editor) == SideView.Cut, "Side panel: the seam");
    }


    /// <summary> The main window's Animations button's tooltip names the unfinished edits. </summary>
    private static void Unfinished(Action<bool, string> check)
    {
        check(TimelineWindowViews.UnfinishedText(1) == "1 edit didn't finish. Undo it in the History tab.", "One unfinished edit");
        check(TimelineWindowViews.UnfinishedText(3) == "3 edits didn't finish. Undo them in the History tab.", "Several unfinished edits");
    }

    /// <summary> The dock's tabs, its width within its limits and beside the timeline's room, and a partner's initials when folded. </summary>
    private static void Dock(Action<bool, string> check)
    {
        check(TimelineDock.Tabs.SequenceEqual([DockTab.Animations, DockTab.Blender]), "Dock: Animations, Blender");
        check(WindowLayout.Dock(0, 1240, 566, 1) == WindowLayout.DefaultDock, "Dock: starts at its default width");
        check(WindowLayout.Dock(1000, 1240, 566, 1) == WindowLayout.MaximumDock, "Dock: no wider than its limit");
        check(WindowLayout.Dock(300, 800, 566, 1) == 234, "Dock: gives way to the timeline in a narrow window");
        check(WindowLayout.Dock(300, 700, 566, 1) == WindowLayout.MinimumDock, "Dock: never narrower than its narrowest");
        check(WindowLayout.Dock(0, 2480, 1132, 2) == WindowLayout.DefaultDock * 2, "Dock: scales with the UI");
        check(TimelineWindowViews.Initials("Partner One") == "PO" && TimelineWindowViews.Initials("Partner") == "Pa" && TimelineWindowViews.Initials(" ") == "?",
            "Dock: a folded partner shows its initials");
    }

    /// <summary> The header's frame and time: hundredths of a second while paused, whole seconds while it plays. </summary>
    private static void Header(Action<bool, string> check)
    {
        check(TimelineWindowViews.TimePair(37, 200, false) == ("37", "200", "1.23s", "6.67s"), "Header: paused, the time has hundredths");
        check(TimelineWindowViews.TimePair(37, 200, true) == ("37", "200", "1s", "6.67s"), "Header: playing, the time has whole seconds");
        check(TimelineWindowViews.TimePair(0, 30, true) == ("0", "30", "0s", "1.00s"), "Header: the start and a one-second clip");
    }

    /// <summary> The view following a playing playhead: still at first, then moving with it, stopping where the end shows, back for a restart. </summary>
    private static void Follow(Action<bool, string> check)
    {
        check(TimelineFollow.First(0, 30, 100, 300) == 0, "Follow: the view keeps still while the playhead is in its first part");
        check(Math.Abs(TimelineFollow.First(0, 50, 100, 300) - 10) < 1e-4, "Follow: then it moves with the playhead, holding it at 40%");
        check(Math.Abs(TimelineFollow.First(10, 50.5f, 100, 300) - 10.5f) < 1e-4, "Follow: a fraction of a frame moves it a fraction");
        check(TimelineFollow.First(150, 290, 100, 300) == 200, "Follow: it stops where the end shows");
        check(TimelineFollow.First(150, 2, 100, 300) == 0, "Follow: a loop starting over brings it back to the start");
        check(TimelineFollow.First(0, 150, 300, 200) == 0, "Follow: a clip that fits doesn't scroll");
        check(TimelineFollow.First(250, 260, 100, 300) == 250, "Follow: a view scrolled past the end stays");
        check(TimelineFollow.First(0, float.NaN, 100, 300) == 0 && TimelineFollow.First(5, 50, 0, 300) == 5, "Follow: no width or no time changes nothing");

        // A 100-frame clip with a sound starting at 200, the view 150 frames wide: the clip fits, so playing doesn't scroll.
        var editor = new TimelineEditor(Doc([Ev("e1", TimelineLane.Sound, 200)])) { View = new TimelineView(0, 2, 300) };
        editor.Follow(80);
        check(editor.View.First == 0, "Follow: a clip that fits doesn't scroll for events past its end");
        var narrow = new TimelineEditor(Doc([Ev("e1", TimelineLane.Sound, 200)])) { View = new TimelineView(0, 2, 100) };
        narrow.Follow(80);
        check(Math.Abs(narrow.View.First - 50) < 1e-4, "Follow: a clip wider than the view stops where its end shows");
    }

    /// <summary> The layer menu: posing kinds first, the motion kinds, Link, then the fixes; a face's starts with Neutral face and has no body-only kinds. </summary>
    private static void Menu(Action<bool, string> check)
    {
        var body = LayerMenu.Items(false);
        check(body[0] == LayerMenuItem.Pose && body.IndexOf(LayerMenuItem.Offset) < body.IndexOf(LayerMenuItem.Amplitude) &&
              body.IndexOf(LayerMenuItem.Amplitude) < body.IndexOf(LayerMenuItem.Link) && body.IndexOf(LayerMenuItem.Penetration) == body.IndexOf(LayerMenuItem.Link) + 1 &&
              body[^1] == LayerMenuItem.Fix && !body.Contains(LayerMenuItem.NeutralFace), "Layer menu: posing first, then motion, Link, Penetration, and Fix last");
        var face = LayerMenu.Items(true);
        check(face[0] == LayerMenuItem.NeutralFace && face[^1] == LayerMenuItem.Fix &&
              !face.Any(item => item is LayerMenuItem.Pin or LayerMenuItem.LookAt or LayerMenuItem.HandShape or LayerMenuItem.MotionKeys or LayerMenuItem.Idle or LayerMenuItem.CopyMotion or LayerMenuItem.Link or
                  LayerMenuItem.Penetration),
            "Layer menu: a face's starts with Neutral face and leaves out what a face can't take");
        check(face.Select(LayerMenu.KindOf).OfType<MotionLayerKind>().All(kind => TimelineFace.Allows(kind, null)) &&
              TimelineWindowViews.FaceLayerKinds.SequenceEqual(face.Select(LayerMenu.KindOf).OfType<MotionLayerKind>()),
            "Layer menu: a face's kinds are the kinds a face takes, in the menu's order");
        var prop = LayerMenu.Items(false, true);
        check(prop.SequenceEqual([LayerMenuItem.Pose, LayerMenuItem.Offset, LayerMenuItem.MotionKeys, LayerMenuItem.AddMotionKey, LayerMenuItem.Separator,
                  LayerMenuItem.Swing, LayerMenuItem.Noise, LayerMenuItem.Smooth, LayerMenuItem.Separator, LayerMenuItem.Link]) &&
              LayerMenu.Items(true, true) == prop,
            "Layer menu: a prop's view offers the seven kinds a prop holds, in their groups, and no other entry");
        check(LayerMenu.Items(false).SequenceEqual(body) && LayerMenu.Items(true).SequenceEqual(face) && body.Contains(LayerMenuItem.Pin) && !prop.Contains(LayerMenuItem.Pin),
            "Layer menu: a clip's and a face's menus are as they were");
    }

    /// <summary> The status line: notes sort by kind, a dismissed note stays hidden until its text changes, work running never hides. </summary>
    private static void Status(Action<bool, string> check)
    {
        var work = new StatusNote("decode", StatusKind.Working, "Reading the motion 40%");
        var error = new StatusNote("error", StatusKind.Error, "Nothing to paste.");
        var warn = new StatusNote("effects", StatusKind.Warning, "2 effects stop after the first loop.");
        var note = new StatusNote("notice", StatusKind.Notice, "Copied 3 bones.");
        var shown = StatusLine.Shown([note, warn, error, work], new Dictionary<string, string>());
        check(shown.Select(n => n.Key).SequenceEqual(["decode", "error", "effects", "notice"]), "Status notes order: working, errors, warnings, notices");
        var two = StatusLine.Shown([new StatusNote("a", StatusKind.Notice, "A"), new StatusNote("b", StatusKind.Notice, "B")], new Dictionary<string, string>());
        check(two.Select(n => n.Key).SequenceEqual(["a", "b"]), "Status notes keep their order within a kind");
        check(StatusLine.Shown([note], new Dictionary<string, string> { ["notice"] = "Copied 3 bones." }).IsEmpty, "A dismissed note stays hidden while its text is the same");
        check(StatusLine.Shown([note with { Text = "Copied 4 bones." }], new Dictionary<string, string> { ["notice"] = "Copied 3 bones." }).Length == 1, "A dismissed note comes back when its text changes");
        check(StatusLine.Shown([work], new Dictionary<string, string> { ["decode"] = "Reading the motion 40%" }).Length == 1, "Work running is never dismissed");
        check(new[] { work, error, warn }.All(StatusLine.Kept) && !StatusLine.Kept(note) &&
              StatusLine.Kept(new StatusNote("saved-layers", StatusKind.Notice, "Saved with edits you can reopen.")),
            "The line draws work, errors, warnings and Edit again, no other notices");
        check(StatusLine.Kept(new StatusNote("playback", StatusKind.Notice, "Open a clip to play it.")) &&
              StatusLine.Kept(new StatusNote("rebuild-note", StatusKind.Notice, "This clip can't be rebuilt for the race.")) &&
              !StatusLine.Kept(new StatusNote("import", StatusKind.Notice, "Imported 2 clips.")),
            "The line draws why nothing can play and why the clip can't be rebuilt, not an import's result");
        check(StatusLine.Kept(new StatusNote("edit-notice", StatusKind.Notice, "That would make the clip longer than 10 minutes.")),
            "The line draws why the editor refused an edit");
        check(StatusLine.Kept(new StatusNote("race-fit", StatusKind.Notice, "Reading as Miqo'te, which this motion was built for.")),
            "The line draws the race a clip is read as");
        check(StatusLine.Kept(new StatusNote("sound-switch", StatusKind.Notice, "Adds an option without sounds in Penumbra.")),
            "The line draws the choice without sounds a save adds");

        var line = new StatusLine();
        line.Dismiss(note);
        var hiddenFirst = line.Visible([note]).IsEmpty;
        var changed = line.Visible([note with { Text = "Copied 4 bones." }]).Length == 1;
        check(hiddenFirst && changed && line.Visible([note]).Length == 1, "A dismissal ends when the text changes, so the old text shows again");
        var paste = new StatusNote("error", StatusKind.Error, "Nothing to paste.");
        line.Dismiss(paste);
        var hiddenPaste = line.Visible([paste]).IsEmpty;
        line.Visible([]);
        check(hiddenPaste && line.Visible([paste]).Length == 1, "A dismissal ends when the note goes away, so the same text shows again");

        check(StatusLine.TextRoom(760, 300, 200) == 300, "A note that fits keeps all its text");
        check(StatusLine.TextRoom(760, 700, 200) == 560, "A long note is cut to the room its buttons leave");
        check(StatusLine.TextRoom(150, 700, 200) == 0, "A note never gets less than no room");
        Steady(check);
    }

    /// <summary>
    /// The status line's work notes: one shows only after 0.3 s, keeps showing 0.5 s after it went (without its button),
    /// and a short gap keeps it on; other notes show at once.
    /// </summary>
    private static void Steady(Action<bool, string> check)
    {
        var work = new StatusNote("live-work", StatusKind.Working, "Applying bone layers", "Cancel", () => { });
        var notice = new StatusNote("notice", StatusKind.Notice, "Copied 3 bones.");
        bool Shows(Dictionary<string, WorkTiming> timings, double now, params StatusNote[] notes) =>
            StatusLine.Debounced(notes, timings, now).Any(n => n.Key == work.Key);

        var brief = new Dictionary<string, WorkTiming>();
        var briefShown = Shows(brief, 0, work) | Shows(brief, .1, work) | Shows(brief, .2, work) | Shows(brief, .25) | Shows(brief, .6);
        check(!briefShown, "Steady status: work there less than 0.3 s never shows");

        var timings = new Dictionary<string, WorkTiming>();
        var early = Shows(timings, 0, work) || Shows(timings, .29, work);
        check(!early && Shows(timings, .3, work), "Steady status: work there for 0.3 s shows");
        var kept = StatusLine.Debounced([], timings, 1.0);
        var keptNote = kept.FirstOrDefault(n => n.Key == work.Key);
        check(keptNote is { Button: null, Act: null, Text: "Applying bone layers" }, "Steady status: work just gone keeps its text, without its button");
        check(Shows(timings, 1.49) && !Shows(timings, 1.5), "Steady status: work gone shows for 0.5 s, then not");

        var gap = new Dictionary<string, WorkTiming>();
        Shows(gap, 0, work);
        Shows(gap, .3, work);
        var during = Shows(gap, .5) && Shows(gap, .9, work);
        check(during && Shows(gap, 1.2) && Shows(gap, 1.6), "Steady status: a gap shorter than 0.5 s keeps work shown");

        check(StatusLine.Debounced([notice], new Dictionary<string, WorkTiming>(), 0).SequenceEqual([notice]), "Steady status: other notes show at once");

        var result = new Dictionary<string, WorkTiming>();
        Shows(result, 0, work);
        Shows(result, .3, work);
        var done = StatusLine.Debounced([work with { Kind = StatusKind.Notice, Text = "Done." }], result, .4);
        check(done.Length == 1 && done[0].Kind == StatusKind.Notice, "Steady status: a result with the work's key takes its place");
    }
}
