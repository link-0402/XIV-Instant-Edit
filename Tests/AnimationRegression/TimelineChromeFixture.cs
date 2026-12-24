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
/// The Timeline and Bones windows' rules that need no game: the free camera's motion, what it takes from the game's keys and who
/// gets Space, the view following the playhead, the Bones window's layer strip and which layers a face's menu offers.
/// </summary>
internal static class TimelineChromeFixture
{
    /// <summary> Runs every chrome check. </summary>
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Follow(check);
        Menu(check);
        Strip(check);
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

        // A longer clip plays along and the shared playhead is past this one's end.
        var editor = new TimelineEditor(LayerWeightFixture.Doc(layer)) { GroupEnd = 220 };
        editor.MoveTo(150);
        var pauses = 0;
        LayerStrip.GoToKey(editor, layer, 40, () => pauses++);
        check(editor is { Playhead: 40, GroupFrame: null, SelectedKey: 40 } && pauses == 1, "Strip: going to a key comes back from past the clip's end and pauses");
    }

    private static readonly ImmutableDictionary<string, double> NoValues = ImmutableDictionary<string, double>.Empty;

    /// <summary> An event shaped like TimelineEditorFixture's. </summary>
    private static TimelineEvent Ev(string key, TimelineLane lane, int start) =>
        new(key, "C063", lane, start, 0, false, "", TimelineAccess.Editable, null, false, NoValues);

    /// <summary> An offset layer "m1" over frames 0 to 60 with one key, as LayerWeightFixture's. </summary>
    private static MotionLayer Offset() =>
        new("m1", MotionLayerKind.Offset, "Offset 1", 0, 60, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
            Keys: [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add("j_kosi", new(Vector3.Zero, Quaternion.Identity, Vector3.One)))]);

    /// <summary> A 100-frame document with <paramref name="events"/> on the lanes and <paramref name="layers"/> as its bone layers. </summary>
    internal static TimelineDocument Doc(TimelineEvent[] events, params MotionLayer[] layers) =>
        new TimelineDocument(100, 100, null, [.. events], 1) { Motion = [.. layers], NextMotionKey = 2 };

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

    /// <summary> A face's layer menu offers only kinds a face takes. </summary>
    private static void Menu(Action<bool, string> check)
    {
        check(LayerMenu.Items(true).Select(LayerMenu.KindOf).OfType<MotionLayerKind>().All(kind => TimelineFace.Allows(kind, null)),
            "Layer menu: a face's kinds are kinds a face takes");
    }
}
