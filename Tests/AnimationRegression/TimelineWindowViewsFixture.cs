using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The Timeline window's pure texts and choices: lane names and colours, event labels, why a save
/// is blocked, the catalog key, the files a save packages, typed game paths, expression packs and
/// when the open file changed in the mods.
/// </summary>
internal static class TimelineWindowViewsFixture
{
    private static readonly ImmutableDictionary<string, double> NoValues = ImmutableDictionary<string, double>.Empty;

    private static TimelineEvent Ev(string key, string magic, TimelineLane lane, int start, string path = "", int duration = 0,
        ImmutableDictionary<string, double>? values = null, TimelineAccess access = TimelineAccess.Editable) =>
        new(key, magic, lane, start, duration, duration > 0, path, access, null, false, values ?? NoValues);

    private static ImmutableDictionary<string, double> Values(params (string Name, double Value)[] values) =>
        values.ToImmutableDictionary(v => v.Name, v => v.Value);

    private static TimelineDocument Doc(int length, int sourceLength, params TimelineEvent[] events) => new(length, sourceLength, null, [.. events], 1);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var texts = new List<string>();
        Lanes(check, texts);
        Labels(check, texts);
        SaveProblems(check, texts);
        CatalogKeys(check);
        AddedFiles(check);
        GamePaths(check, texts);
        PathField(check, texts);
        Clips(check, texts);
        Packs(check, texts);
        Texts(check, texts);
        Sounds(check, texts);
        PlaceImports(check, texts);
        Places(check, texts);
        ChangedFiles(check);
        MotionKeysHint(check, texts);
        PoseLoops(check, texts);
        SwingTexts(check, texts);
        GizmoRow(check, texts);
        PreviewSwitches(check, texts);
        check(texts.All(text => !text.Contains("...", StringComparison.Ordinal) && !text.Contains('\u2026')),
            "Timeline window texts never use an ellipsis");
    }

    // Phase 4 Task 4 (ruling 2026-11-27): the header's Preview switch in every state, from the rules' block as TimelinePreview.PreviewRefused
    // reads it (another edit and the preview mod are read only while nothing waits or builds). While the preview waits its turn its button
    // can be pressed again, reads "Waiting" and keeps its tooltip; a running build, a save, no playback and past this clip's end still hold it.
    private static void PreviewSwitches(Action<bool, string> check, List<string> texts)
    {
        var start = default(PlaybackState) with { Timeline = 3182 };
        var waiting = start with { Waiting = true };
        var job = start with { Job = true };
        (bool, string, string) Switch(PlaybackState state, bool available = true, bool pastEnd = false, bool saving = false, bool edit = false, bool busy = false,
            string? wanted = null, bool built = false)
        {
            var (refused, blocked) = PlaybackRules.PreviewBlock(state, available, "Enter GPose.", pastEnd, saving, edit, busy);
            return TimelineWindowViews.PreviewSwitch(refused, blocked, wanted, state.Job, state.Waiting, built);
        }
        const string idleTip = "Not needed now.";
        var building = PlaybackRules.PreviewBuilding;

        // Unchanged: idle, edits not shown (the amber frame's wanted), built, building, and the blocks of a preview that doesn't wait.
        check(Switch(start) == (true, "Build and play", idleTip) && Switch(start, wanted: "Wanted.") == (true, "Build and play", "Wanted.") &&
              Switch(start, built: true) == (true, "Built, play again", idleTip),
            "preview switch: idle, wanted and built can be pressed, with their lines and tips [phase 4 Task 4]");
        check(Switch(job) == (false, "Building", building) && Switch(job, built: true) == (false, "Building", building) &&
              Switch(job with { Waiting = true }) == (false, "Building", building),
            "preview switch: a running build holds it and reads \"Building\", also with a wait over it [phase 4 Task 4]");
        check(Switch(start, edit: true) == (false, "Build and play", PlaybackRules.EditRunning) && Switch(start, busy: true) == (false, "Build and play", PlaybackRules.PreviewBusy) &&
              Switch(start, saving: true) == (false, "Build and play", PlaybackRules.SaveRunning) && Switch(start, available: false) == (false, "Build and play", "Enter GPose.") &&
              Switch(start, pastEnd: true) == (false, "Build and play", PlaybackRules.PastEnd),
            "preview switch: with no wait, another edit, the preview mod busy, a save, no playback and past this clip's end hold it with their text [phase 4 Task 4]");

        // The waiting state: pressable, "Waiting", the tooltip kept, over a build, an edit or the preview mod (what it waits for) too.
        check(Switch(waiting) == (true, "Waiting", building) && Switch(waiting, built: true) == (true, "Waiting", building) &&
              Switch(waiting, wanted: "Wanted.") == (true, "Waiting", building) && Switch(waiting, edit: true, busy: true) == (true, "Waiting", building),
            "preview switch: a preview waiting its turn can be pressed again, reads \"Waiting\" and keeps \"The preview is being built.\" [phase 4 Task 4; ruling 2026-11-27]");
        check(Switch(waiting, saving: true) == (false, "Waiting", PlaybackRules.SaveRunning) && Switch(waiting, available: false) == (false, "Waiting", "Enter GPose.") &&
              Switch(waiting, pastEnd: true) == (false, "Waiting", PlaybackRules.PastEnd),
            "preview switch: while waiting a save, no playback and past this clip's end still hold it with their text [phase 4 Task 4; ruling 2026-11-27]");
        texts.AddRange([TimelineWindowViews.PreviewHint, TimelineWindowViews.PreviewBuildingHint, TimelineWindowViews.PreviewWaitingHint, TimelineWindowViews.PreviewBuiltHint]);
    }


    // The Bones window's gizmo row: Turn and Move, and the IK box that makes a turn keep joints in range and a move drag.
    private static void GizmoRow(Action<bool, string> check, List<string> texts)
    {
        var body = HipDragFixture.Body();
        MotionLayer Layer(MotionLayerKind kind, PoseComponents components, ImmutableArray<MotionPin> pins = default) =>
            new("m1", kind, "Layer 1", 0, 30, 0, 0, 1, components, MotionInterpolation.Linear, [], default, Pins: pins.IsDefault ? [] : pins);
        var offset = Layer(MotionLayerKind.Offset, PoseComponents.Rotation | PoseComponents.Position);
        var turnOnly = Layer(MotionLayerKind.Pose, PoseComponents.Rotation);
        var pin = Layer(MotionLayerKind.Pin, PoseComponents.Rotation | PoseComponents.Position, [new("j_te_l")]);
        var choices = new List<GizmoChoice>();
        GizmoChoice Choice(MotionLayer layer, string? bone, bool ik)
        {
            var choice = TimelineWindowViews.Gizmo(layer, bone, body, ik);
            choices.Add(choice);
            return choice;
        }

        check(Choice(offset, "j_te_l", false) is { Ik: false, IkEnabled: true, Drags: false } plainHand &&
              plainHand.IkTip == "The gizmo drags the bone; the limb above bends to follow.",
            "without IK the gizmo moves a hand plainly, and the IK tip says what ticking it does");
        check(Choice(offset, "j_te_l", true).Drags && Choice(offset, PinChains.Hips, true).Drags,
            "with IK the gizmo drags a hand and the hips");
        check(Choice(offset, PinChains.Hips, true).IkTip == "The gizmo moves the hips, the ball turns them. Ticked bones stay put." &&
              Choice(offset, "j_te_l", true).IkTip == "The gizmo drags the bone; the limb above bends to follow.",
            "IK says what the drag does");
        check(Choice(turnOnly, "j_te_l", false) is { Drags: false, IkEnabled: true } && Choice(turnOnly, "j_te_l", true) is { Drags: true },
            "a turn-only layer moves only by dragging");
        check(Choice(turnOnly, PinChains.Hips, true) is { Drags: false, Ik: true } hips && hips.IkTip == "Joints stay in a natural range; the limb follows the turn.",
            "a turn-only layer can't drag the hips, which move; IK still keeps the ball's turns in range");
        check(Choice(pin, "j_te_l", true) is { IkEnabled: false, Ik: false, Drags: false, IkTip: "A pin already holds the bone and bends the limb." },
            "a pin layer has no IK; its gizmo moves its key");
        check(Choice(offset, "n_root", true) is { Drags: false, Ik: true } root && root.IkTip == TimelineWindowViews.DragGizmo(offset, "n_root", body),
            "the root moves plainly and the IK tip says why it can't drag");
        var scaled = Layer(MotionLayerKind.Offset, PoseComponents.Scale);
        check(Choice(scaled, "j_te_l", true) is { IkEnabled: false, Ik: false, Drags: false },
            "a layer that neither turns nor moves has nothing to choose");
        check(TimelineWindowViews.Gizmo(offset, "j_te_l", body, true, MotionEvaluator.Index(body)) == Choice(offset, "j_te_l", true),
            "a known bone index gives the same choice");
        // A face: a lower lip hangs from the jaw, which hangs from the face. A drag bends the jaw, never the face (that turns the whole face).
        BoneTransform At(Vector3 position) => new(position, Quaternion.Identity, Vector3.One);
        var face = new SkeletonDescription("face", "face-fingerprint",
        [
            new("j_kao", -1, 0, At(Vector3.Zero)), new("j_f_face", 0, 0, At(Vector3.Zero)), new("j_f_ago", 1, 0, At(new Vector3(0, -.03f, .02f))),
            new("j_f_dlip_01_l", 2, 0, At(new Vector3(.005f, -.01f, .03f))),
        ], [], [], []);
        var lip = TimelineWindowViews.Gizmo(offset, "j_f_dlip_01_l", face, true);
        var jaw = TimelineWindowViews.Gizmo(offset, "j_f_ago", face, true);
        choices.Add(lip);
        choices.Add(jaw);
        check(lip is { Drags: true, Ik: true, IkEnabled: true } && TimelineWindowViews.DragGizmo(offset, "j_f_dlip_01_l", face) == null,
            "a lower lip drags, bending the jaw");
        check(jaw is { Drags: false, Ik: false, IkEnabled: false } && jaw.IkTip == TimelineWindowViews.DragGizmo(offset, "j_f_ago", face) &&
              TimelineWindowViews.Gizmo(turnOnly, "j_f_ago", face, true, MotionEvaluator.Index(face)) is { Drags: false, Ik: false, IkEnabled: false },
            "a bone right under the face has nothing to bend: the gizmo moves or turns it itself, with no IK");
        texts.AddRange(choices.Select(c => c.IkTip));
    }

    // A numbered pose's timeline holds at its last entry's end while its motion loops (Idle pose 3 and a smoking pack's ground
    // sit, 2026-10-29); its faces still play again each time that much time passes (2026-11-04).
    private static void PoseLoops(Action<bool, string> check, List<string> texts)
    {
        const string idle = "chara/human/c0801/animation/a0001/bt_common/emote/pose03_loop.pap";
        const string sit = "chara/human/c0801/animation/a0001/bt_common/emote/j_pose01_loop.pap";
        check(AnimationLibrary.IsPoseLoop(idle) && AnimationLibrary.IsPoseLoop(sit) &&
              AnimationLibrary.IsPoseLoop("chara/human/c0101/animation/a0001/bt_common/emote/s_pose02_loop.pap") &&
              AnimationLibrary.IsPoseLoop("chara/human/c0101/animation/a0001/bt_common/emote/l_pose01_loop.pap") &&
              !AnimationLibrary.IsPoseLoop("chara/human/c0801/animation/a0001/bt_common/emote/loop_emot11_loop.pap") &&
              !AnimationLibrary.IsPoseLoop("chara/human/c0801/animation/a0001/bt_common/emote/dance01_loop.pap") &&
              !AnimationLibrary.IsPoseLoop("chara/human/c0801/animation/a0001/bt_common/emote/pose03_start.pap"),
            "idle, ground, chair and bed pose loops are told apart from emote loops and starts");
    }

    private static void Lanes(Action<bool, string> check, List<string> texts)
    {
        var lanes = Enum.GetValues<TimelineLane>();
        var names = lanes.Select(TimelineWindowViews.LaneName).ToArray();
        texts.AddRange(names);
        check(names.Length == 7 && names.All(name => name.Length > 0) && names.Distinct().Count() == 7,
            "Every lane has its own name");
        check(names.SequenceEqual(["Motion", "Expressions", "Lip sync", "Sounds", "Effects", "Props", "Other"]),
            "Lane names read Motion, Expressions, Lip sync, Sounds, Effects, Props, Other");
        check(lanes.Select(TimelineWindowViews.LaneColour).Distinct().Count() == 7, "Every lane has its own colour");
        check(TimelineWindowViews.LaneColour((TimelineLane)42) == TimelineWindowViews.LaneColour(TimelineLane.Other),
            "An unknown lane is drawn like Other");
        check(TimelineWindowViews.AddKind(TimelineLane.Motion) == null && TimelineWindowViews.AddKind(TimelineLane.Other) == null,
            "Nothing is added to the Motion and Other lanes");
        check(TimelineWindowViews.AddKind(TimelineLane.Expression) == TimelineAddKind.Expression &&
              TimelineWindowViews.AddKind(TimelineLane.LipSync) == TimelineAddKind.LipSync &&
              TimelineWindowViews.AddKind(TimelineLane.Sound) == TimelineAddKind.Sound &&
              TimelineWindowViews.AddKind(TimelineLane.Effect) == TimelineAddKind.Effect &&
              TimelineWindowViews.AddKind(TimelineLane.Prop) == TimelineAddKind.Prop,
            "A double click on a lane adds that lane's kind");
        var kinds = TimelineWindowViews.AddKinds.Select(TimelineWindowViews.AddKindName).ToArray();
        texts.AddRange(kinds);
        check(kinds.SequenceEqual(["Expression", "Lip sync", "Sound", "Effect", "Prop"]), "The Add menu lists the five kinds in order");

        check(TimelineWindowViews.PickerFor(Ev("a", "C063", TimelineLane.Sound, 0, "sound/a.scd")) == TimelineAddKind.Sound &&
              TimelineWindowViews.PickerFor(Ev("b", "C012", TimelineLane.Effect, 0, "vfx/a.avfx", 30)) == TimelineAddKind.Effect &&
              TimelineWindowViews.PickerFor(Ev("c", "C173", TimelineLane.Effect, 0, "vfx/b.avfx")) == TimelineAddKind.Effect &&
              TimelineWindowViews.PickerFor(Ev("d", "C198", TimelineLane.Prop, 0, "", 60)) == TimelineAddKind.Prop &&
              TimelineWindowViews.PickerFor(Ev("e", "C010", TimelineLane.Expression, 0, "cfxf_smile", 30)) == TimelineAddKind.Expression &&
              TimelineWindowViews.PickerFor(Ev("f", "C010", TimelineLane.LipSync, 0, "cfxl_lip_nor1", 40)) == TimelineAddKind.LipSync,
            "Choose opens the picker matching the event");
        check(TimelineWindowViews.PickerFor(Ev("g", "C009", TimelineLane.Motion, 0, "cbem_sp01", 90, access: TimelineAccess.Locked)) == null &&
              TimelineWindowViews.PickerFor(Ev("h", "C042", TimelineLane.Other, 0)) == null,
            "The body motion and other kinds have no picker");
    }

    private static void Labels(Action<bool, string> check, List<string> texts)
    {
        string Label(TimelineEvent ev)
        {
            var label = TimelineWindowViews.EventLabel(ev);
            texts.Add(label);
            return label;
        }
        check(Label(Ev("a", "C063", TimelineLane.Sound, 0, "sound/vfx/se_vfx_etc_emot_herolandding.scd")) == "se_vfx_etc_emot_herolandding",
            "A sound is labelled with its file name");
        check(Label(Ev("b", "C012", TimelineLane.Effect, 0, "vfx/common/eff/cmc_bubble01t.avfx", 30)) == "cmc_bubble01t",
            "An effect is labelled with its file name");
        check(Label(Ev("c", "C010", TimelineLane.Expression, 0, "cfxf_battle_camera1", 30)) == "Battle Camera 1",
            "An expression is labelled with its readable motion name");
        check(Label(Ev("d", "C010", TimelineLane.LipSync, 0, "cfxl_lip_nor1", 40)) == "Lip Nor 1", "Lip sync reads its motion name");
        check(Label(Ev("e", "C009", TimelineLane.Motion, 0, "cbem_sp01", 90, access: TimelineAccess.Locked)) == "cbem_sp01",
            "The body motion keeps its motion name");
        check(Label(Ev("f", "C198", TimelineLane.Prop, 0, "", 60, Values(("Model", 1926), ("Body", 1), ("Variant", 1)))) == "w1926 b0001 v1",
            "A prop model reads like the catalog's");
        check(Label(Ev("g", "C031", TimelineLane.Prop, 5, "", 1, Values(("WeaponTimeline", 274)))) == "Prop animation 274",
            "A prop animation names its weapon timeline");
        check(Label(Ev("h", "C094", TimelineLane.Prop, 0, "", 7, Values(("StartVisibility", 0), ("EndVisibility", 1)))) == "Fade in" &&
              Label(Ev("i", "C094", TimelineLane.Prop, 0, "", 7, Values(("StartVisibility", 1), ("EndVisibility", 0)))) == "Fade out" &&
              Label(Ev("j", "C094", TimelineLane.Prop, 0, "", 5, Values(("StartVisibility", 0), ("EndVisibility", 0)))) == "Hide",
            "Visibility changes read Fade in, Fade out and Hide");
        check(Label(Ev("k", "C042", TimelineLane.Other, 0)) == "Footstep", "An event without a path takes its kind's name");
        check(Label(Ev("l", "C999", TimelineLane.Other, 0)) == "C999", "An unknown kind shows its magic");
        check(TimelineWindowViews.KindName("C063") == "Sound" && TimelineWindowViews.KindName("C999") == "C999", "Kind names come from the schema");
    }

    private static void SaveProblems(Action<bool, string> check, List<string> texts)
    {
        var candidate = new SkeletonCandidate(new SkeletonSource(SkeletonSourceKind.Game, new AnimationResource("a", "b", "c")),
            new SkeletonDescription("skeleton", "print", [], [], [], []), 0, "fits");
        var matched = new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate);
        var ambiguous = new SkeletonResolution(SkeletonResolutionState.Ambiguous, [candidate, candidate], null, "Several skeletons fit.");
        string? Problem(bool editable, string? reason, bool inPlace, bool writable, bool lengthChanged, SkeletonResolution? resolution)
        {
            var text = TimelineWindowViews.SaveProblem(editable, reason, inPlace, writable, lengthChanged, resolution);
            if (text != null)
                texts.Add(text);
            return text;
        }
        check(Problem(false, "Unterminated animation timeline string.", false, true, false, matched) == "Unterminated animation timeline string.",
            "A read-only timeline shows why it can't be edited");
        check(Problem(false, null, false, true, false, matched) is { Length: > 0 }, "A read-only timeline without a reason still says so");
        check(Problem(true, null, true, false, false, matched) == TimelineWindowViews.NoWritableSource,
            "In place without a writable source asks for a new mod");
        check(Problem(true, null, true, true, false, null) == null && Problem(true, null, false, false, false, null) == null,
            "Without a length change the skeleton does not matter");
        check(Problem(true, null, false, false, true, matched) == null, "A length change with a matched skeleton saves");
        check(Problem(true, null, false, false, true, ambiguous) == "Several skeletons fit.",
            "A length change waits for the skeleton choice and gives its reason");
        check(Problem(true, null, false, false, true, null) is { Length: > 0 }, "A length change without a skeleton match is blocked");

        var past = Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 12, "sound/a.scd"), Ev("b", "C063", TimelineLane.Sound, 15, "sound/b.scd"),
            Ev("c", "C063", TimelineLane.Sound, 9, "sound/c.scd"));
        var warning = TimelineWindowViews.PastEndWarning(past);
        texts.Add(warning ?? "");
        check(warning == "2 events start after the end and may not play.", "Events past the end are counted in the warning");
        check(TimelineWindowViews.PastEndWarning(Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 10, "sound/a.scd"))) ==
              "1 event starts after the end and may not play.", "One event past the end reads in the singular");
        check(TimelineWindowViews.PastEndWarning(Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 9, "sound/a.scd"))) == null,
            "No warning while every event starts before the end");

        // A dance mod's motion: a 15.17 s motion under a header copied from a 1 s walk,
        // with a second loop's events laid out after the first.
        var dance = Doc(455, 455, Ev("motion", "C009", TimelineLane.Motion, 0, "cbem_dance12_2lp", 455, access: TimelineAccess.Locked),
            Ev("step", "C042", TimelineLane.Other, 200, access: TimelineAccess.Movable),
            Ev("again", "C042", TimelineLane.Other, 466, access: TimelineAccess.Movable)) with { HeaderLength = 30 };
        var note = TimelineWindowViews.HeaderNote(dance);
        texts.Add(note ?? "");
        check(note == "The file's header says 1s, but the motion lasts 15.17s. Saving fixes it." &&
              TimelineWindowViews.LengthText(dance) == "15.17s · 455 frames" &&
              TimelineWindowViews.PastEndWarning(dance) == "1 event starts after the end and may not play.",
            "A header length the motion disagrees with gets a short note, and the length and warning follow the motion");
        check(TimelineWindowViews.HeaderNote(dance with { Length = 600 }) == null && TimelineWindowViews.HeaderNote(Doc(30, 30)) == null,
            "No header note when the header agrees, or while the length is changed");
    }

    private static void CatalogKeys(Action<bool, string> check)
    {
        const string clip = "chara/human/c0101/animation/a0001/bt_common/emote/joy.pap";
        var root = Path.Combine(Path.GetTempPath(), "Mods", "Smile Pack");
        var key = TimelineWindowViews.CatalogKey(
            ["chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb", "chara/human/c0101/skeleton/face/f0003/skl_c0101f0003.sklb"], clip, root);
        check(key is { Race: 101, Face: "f0003" } && key.ModRoot == Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            "The catalog key comes from the player's face skeleton and the clip's mod");
        var fallback = TimelineWindowViews.CatalogKey(["chara/human/c0801/skeleton/base/b0001/skl_c0801b0001.sklb"],
            "chara/human/c0801/animation/a0001/bt_common/emote/joy.pap", null);
        check(fallback is { Race: 801, Face: TimelineWindowViews.DefaultFace, ModRoot: null },
            "Without a face skeleton the clip's race and face f0001 are used");
        check(TimelineWindowViews.CatalogKey([], "chara/monster/m0001/animation/a0001/bt_common/resident/monster.pap", null) == null,
            "A clip for no player race has no catalog");
        check(TimelineWindowViews.CatalogKey([], clip, "relative/mod") is { ModRoot: null }, "A relative mod folder is ignored");
        check(TimelineWindowViews.RaceOf("chara/human/c1801/animation/a0001/bt_common/emote/joy.pap") == 1801 &&
              TimelineWindowViews.RaceOf("chara/human/cxyz1/animation/joy.pap") == null &&
              TimelineWindowViews.RaceOf("chara/action/emote/joy.tmb") == null,
            "The race comes only from chara/human/cNNNN paths");
    }

    private static void AddedFiles(Action<bool, string> check)
    {
        byte[] sound = [1], effect = [2], texture = [3], unused = [4];
        var imports = new[]
        {
            new TimelineImport("sound/instant_edit/hello_0a1b2c3d.scd",
                ImmutableDictionary<string, byte[]>.Empty.Add("sound/instant_edit/hello_0a1b2c3d.scd", sound), 1.5f),
            new TimelineImport("vfx/instant_edit/spark_11223344.avfx",
                ImmutableDictionary<string, byte[]>.Empty.Add("vfx/instant_edit/spark_11223344.avfx", effect).Add("vfx/spark/texture/spark.atex", texture), 0),
            new TimelineImport("sound/instant_edit/unused_99999999.scd",
                ImmutableDictionary<string, byte[]>.Empty.Add("sound/instant_edit/unused_99999999.scd", unused), 2),
        };
        var doc = Doc(90, 90,
            Ev("a", "C063", TimelineLane.Sound, 0, "Sound/Instant_Edit/Hello_0A1B2C3D.scd"),
            Ev("b", "C012", TimelineLane.Effect, 10, "vfx/instant_edit/spark_11223344.avfx", 30),
            Ev("c", "C063", TimelineLane.Sound, 20, "sound/vfx/other.scd"));
        var added = TimelineWindowViews.AddedFiles(doc, imports);
        check(added.Count == 3 && ReferenceEquals(added["sound/instant_edit/hello_0a1b2c3d.scd"], sound) &&
              ReferenceEquals(added["vfx/instant_edit/spark_11223344.avfx"], effect) && ReferenceEquals(added["vfx/spark/texture/spark.atex"], texture),
            "A save packages every file of the imports the timeline uses, an effect's textures included");
        check(!added.ContainsKey("sound/instant_edit/unused_99999999.scd"), "Imports no event uses any more are left out");
        check(TimelineWindowViews.AddedFiles(Doc(90, 90), imports).IsEmpty, "An empty timeline packages nothing");
        var other = new TimelineImport("vfx/instant_edit/glow_55667788.avfx",
            ImmutableDictionary<string, byte[]>.Empty.Add("vfx/instant_edit/glow_55667788.avfx", [5]).Add("vfx/spark/texture/spark.atex", [6]), 0);
        var both = Doc(90, 90, Ev("b", "C012", TimelineLane.Effect, 10, "vfx/instant_edit/spark_11223344.avfx", 30),
            Ev("d", "C012", TimelineLane.Effect, 20, "vfx/instant_edit/glow_55667788.avfx", 30));
        var refused = false;
        try { TimelineWindowViews.AddedFiles(both, [.. imports, other]); }
        catch (InvalidDataException) { refused = true; }
        check(refused, "Two imports needing different files at one path are refused, not overwritten");
    }

    private static void GamePaths(Action<bool, string> check, List<string> texts)
    {
        string? Path(string text, TimelineAddKind kind, out string? error)
        {
            var path = TimelineWindowViews.GamePath(text, kind, out error);
            if (error != null)
                texts.Add(error);
            return path;
        }
        check(Path("  Sound\\Foo\\Bar.SCD ", TimelineAddKind.Sound, out var error) == "sound/foo/bar.scd" && error == null,
            "A typed sound path is trimmed, lowercased and uses forward slashes");
        check(Path("/vfx/common/eff/a.avfx", TimelineAddKind.Effect, out error) == "vfx/common/eff/a.avfx" && error == null,
            "A typed effect path loses its leading slash");
        check(Path("sound/foo/bar.avfx", TimelineAddKind.Sound, out error) == null && error!.Contains(".scd", StringComparison.Ordinal),
            "A sound path must end in .scd");
        check(Path("vfx/foo/bar.scd", TimelineAddKind.Effect, out error) == null && error!.Contains(".avfx", StringComparison.Ordinal),
            "An effect path must end in .avfx");
        check(Path("sound/foo bar/x.scd", TimelineAddKind.Sound, out error) == null && error != null &&
              Path("sound/../x.scd", TimelineAddKind.Sound, out error) == null && error != null &&
              Path("C:/sound/x.scd", TimelineAddKind.Sound, out error) == null && error != null,
            "Paths the game can't load are refused");
        check(Path("   ", TimelineAddKind.Sound, out error) == null && error != null, "An empty path asks for one");
        check(Path("cfxf_smile", TimelineAddKind.Expression, out error) == null && error != null, "Only sounds and effects take a game path");
    }

    private static void PathField(Action<bool, string> check, List<string> texts)
    {
        check(TimelineWindowViews.PathOriginText(TimelinePathOrigin.Game, null) == "Game file" &&
              TimelineWindowViews.PathOriginText(TimelinePathOrigin.Mod, "Music Library") == "From mod: Music Library" &&
              TimelineWindowViews.PathOriginText(TimelinePathOrigin.Missing, null) ==
              "Not in your collection. It plays only for people who have a mod with this file, such as a music library.",
            "where a path comes from");
        texts.AddRange(Enum.GetValues<TimelinePathOrigin>().Select(origin => TimelineWindowViews.PathOriginText(origin, "Mod")));
        var lolo = Ev("t1", "C063", TimelineLane.Sound, 0, "sound/lolo.scd");
        check(TimelineWindowViews.WithPath(lolo, @" Sound\Other.SCD ", out var e1) is { Path: "sound/other.scd" } && e1 == null, "a typed path is normalised");
        check(ReferenceEquals(TimelineWindowViews.WithPath(lolo, "sound/lolo.scd", out _), lolo), "the same path changes nothing");
        check(TimelineWindowViews.WithPath(lolo, "vfx/a.avfx", out var e2) == null && e2 == "The sound path must end in .scd.", "a sound keeps .scd");
        var vfx = lolo with { Magic = "C012", Lane = TimelineLane.Effect, Path = "vfx/a.avfx" };
        check(TimelineWindowViews.WithPath(vfx, "vfx/b.avfx", out _) is { Path: "vfx/b.avfx" }, "an effect takes another .avfx");
        MissingCopies(check, texts, lolo);
    }

    private static void MissingCopies(Action<bool, string> check, List<string> texts, TimelineEvent lolo)
    {
        check(TimelineWindowViews.IsOwnCopy("sound/instant_edit/moan_0a1b2c3d.scd") && TimelineWindowViews.IsOwnCopy("VFX/Instant_Edit/glow_0a1b2c3d.avfx") &&
              !TimelineWindowViews.IsOwnCopy("sound/lolo.scd") && !TimelineWindowViews.IsOwnCopy("sound/other/instant_edit/a.scd"),
            "an Instant Edit copy is told by its folder");
        var copy = Ev("t2", "C063", TimelineLane.Sound, 0, "sound/instant_edit/moan_0a1b2c3d.scd");
        var twin = Ev("t3", "C063", TimelineLane.Sound, 30, "sound/instant_edit/moan_0a1b2c3d.scd");
        var added = Ev("t4", "C063", TimelineLane.Sound, 10, "sound/instant_edit/new_1a2b3c4d.scd");
        var reading = Ev("t5", "C063", TimelineLane.Sound, 20, "sound/instant_edit/slow_3c4d5e6f.scd");
        var glow = Ev("t6", "C012", TimelineLane.Effect, 0, "vfx/instant_edit/glow_2b3c4d5e.avfx");
        var face = Ev("t7", "C010", TimelineLane.Expression, 0, "sound/instant_edit/moan_0a1b2c3d.scd");
        var doc = Doc(60, 60, lolo, copy, twin, added, reading, glow, face);
        var asked = new List<string>();
        bool? Missing(string path)
        {
            asked.Add(path);
            return path.Contains("slow_", StringComparison.Ordinal) ? null : true;
        }
        bool Adds(string path) => path == added.Path;
        check(TimelineWindowViews.MissingCopies(doc, Adds, Missing) == (2, 1),
            "every sound and effect playing a missing copy counts; one the save adds or one still read doesn't");
        check(!asked.Contains(lolo.Path) && !asked.Contains(added.Path),
            "only Instant Edit copies the save doesn't add are looked up");
        check(TimelineWindowViews.MissingCopies(doc, Adds, _ => false) == (0, 0), "copies a mod has don't count");
        check(TimelineWindowViews.MissingCopyWarning(0, 0) == null &&
              TimelineWindowViews.MissingCopyWarning(1, 0) == "1 sound has no file. It stays silent." &&
              TimelineWindowViews.MissingCopyWarning(2, 0) == "2 sounds have no file. They stay silent." &&
              TimelineWindowViews.MissingCopyWarning(0, 1) == "1 effect has no file. It won't show." &&
              TimelineWindowViews.MissingCopyWarning(0, 3) == "3 effects have no file. They won't show." &&
              TimelineWindowViews.MissingCopyWarning(2, 1) == "2 sounds and 1 effect have no file. They won't play.",
            "the save row's missing copy line");
        check(TimelineWindowViews.MissingCopyText(false) == "No mod has this file. It stays silent." &&
              TimelineWindowViews.MissingCopyText(true) == "No mod has this file. It won't show.",
            "the File field's missing copy line");
        texts.AddRange([TimelineWindowViews.MissingCopyText(false), TimelineWindowViews.MissingCopyText(true),
            TimelineWindowViews.MissingCopyWarning(1, 0)!, TimelineWindowViews.MissingCopyWarning(2, 2)!]);
    }

    private static void Clips(Action<bool, string> check, List<string> texts)
    {
        check(TimelineWindowViews.PartLabel(new MotionPart(230, 425), 195, false) == "230 - 425" &&
              TimelineWindowViews.PartLabel(new MotionPart(40, 60, Blend: true), 20, false) == "Blend, 20 frames" && TimelineWindowViews.RemovedMarker(30) == "-30" &&
              TimelineWindowViews.ClipLegend == "Clip", "clip band texts");
        check(TimelineWindowViews.PartLabel(new MotionPart(69, 75, Stretch: 3), 18, false) == "69 - 75 · 33%" &&
              TimelineWindowViews.PartLabel(new MotionPart(69, 75), 6, false) == "69 - 75" && TimelineWindowViews.SpeedPercent(.5) == "200%" &&
              TimelineWindowViews.PlaysOver == "Plays over" && TimelineWindowViews.NormalSpeed == "Normal speed" &&
              TimelineWindowViews.StretchEdgeTip == "Shift+drag to play it slower or faster.", "part speed texts");
        texts.AddRange([TimelineWindowViews.PartLabel(new MotionPart(69, 75, Stretch: 3), 18, false), TimelineWindowViews.PlaysOver,
            TimelineWindowViews.NormalSpeed, TimelineWindowViews.StretchEdgeTip]);
        texts.AddRange([TimelineWindowViews.ClipLegend, .. TimelineWindowViews.ClipMenu]);
        check(TimelineWindowViews.ClipMenu.Length == 5 && TimelineWindowViews.ClipMenu[4] == "Repeat part", "the clip band's menu ends with Repeat part");
        // A part that plays source frames again says so on the clip band and in its panel.
        var repeated = new MotionPart(30, 60);
        check(TimelineWindowViews.PartLabel(repeated, 30, true) is { Length: > 0 } againLabel && TimelineWindowViews.PartLabel(repeated, 30, false) is { Length: > 0 } onceLabel &&
              againLabel != onceLabel && TimelineWindowViews.PartRange(repeated, 100, 130, true) != TimelineWindowViews.PartRange(repeated, 100, 130, false),
            "a part played again is labelled so");
        check(TimelineWindowViews.SoundRepeatChoices.Length == 2 && TimelineWindowViews.SoundRepeatsFooter(1) != TimelineWindowViews.SoundCutsFooter(1) &&
              TimelineWindowViews.SoundRepeatsFooter(2) != TimelineWindowViews.SoundRepeatsFooter(1), "a sound across a repeat has its own choices and footer");
        check(TimelineWindowViews.LengthTip(true) != TimelineWindowViews.LengthTip(false) && TimelineWindowViews.LengthHandleTip(true) != TimelineWindowViews.LengthHandleTip(false) &&
              TimelineWindowViews.NewLengthTip(true) != TimelineWindowViews.NewLengthTip(false), "the length tooltips follow Play it again");
        texts.AddRange([TimelineWindowViews.PartLabel(repeated, 30, true), TimelineWindowViews.PartRange(repeated, 100, 130, true), .. TimelineWindowViews.SoundRepeatChoices,
            TimelineWindowViews.SoundRepeatsFooter(1), TimelineWindowViews.SoundRepeatsFooter(2), TimelineWindowViews.RepeatTooLong, TimelineWindowViews.RepeatTooManyParts, TimelineWindowViews.PlayOnTip,
            TimelineWindowViews.StretchTip, TimelineWindowViews.LengthTip(true), TimelineWindowViews.LengthTip(false), TimelineWindowViews.LengthHandleTip(true),
            TimelineWindowViews.NewLengthTip(true), TimelineWindowViews.AcrossRepeat, .. TimelineWindowViews.LongerChoices, TimelineWindowViews.Longer,
            TimelineWindowViews.CrossesRepeatTip, TimelineWindowViews.PlayOnNote]);
        check(TimelineWindowViews.RemovalStatus(new(3, 2)) == "Removed 3 events and 2 keys with the cut." &&
              TimelineWindowViews.RemovalStatus(new(1, 0)) == "Removed 1 event with the cut." &&
              TimelineWindowViews.RemovalStatus(new(0, 2)) == "Removed 2 keys with the cut." && TimelineWindowViews.RemovalStatus(new(0, 0)) == null,
            "removal status");
        check(TimelineWindowViews.SeamBadge(SeamState.Stalls) == "Stalls" &&
              TimelineWindowViews.StallText(12) == "The motion holds still before the loop starts again (last 12 frames)." &&
              TimelineWindowViews.GapText(new JoinGap(10.6f, 31.2f, "j_ude_b_l", .19f, 1.61f)) ==
              "Pose gap 10.6 deg, worst j_ude_b_l 31.2 deg. Speed in 0.19, out 1.61 deg per frame.", "seam texts");
        // The TikTok dance's seam pose matches exactly: no bone is worst, so none is named.
        check(TimelineWindowViews.GapText(new JoinGap(0, 0, "", .19f, 1.61f)) == "Pose gap 0.0 deg. Speed in 0.19, out 1.61 deg per frame.",
            "seam text without a worst bone");
        check(TimelineWindowViews.GapText(new JoinGap(.3f, 3.1f, "j_asi_d_r", 0, 0, .0117f, "j_kosi")) ==
              "Pose gap 0.3 deg, worst j_asi_d_r 3.1 deg. Move gap j_kosi 11.7 mm. Speed in 0.00, out 0.00 deg per frame.",
            "seam text with a bone's move");
        check(TimelineWindowViews.PartRange(new MotionPart(230, 425), 200, 395, false) == "Source frames 230 to 425. Plays at 200 to 395." &&
              TimelineWindowViews.ShortenedText(10) == "Uses 10 frames: the parts around it are shorter.", "part range and shortened blends");
        check(Enum.GetValues<SeamState>().Select(TimelineWindowViews.SeamBadge).SequenceEqual(["Loops cleanly", "Pops", "Stalls"]) &&
              Enum.GetValues<JoinPlacement>().Select(TimelineWindowViews.PlacementName).SequenceEqual(["Before", "Centred", "After"]),
            "seam badges and blend places");
        check(TimelineWindowViews.SoundCutsFooter(1) == "1 sound plays across a cut. Pick an option before saving." &&
              TimelineWindowViews.SoundCutsFooter(3) == "3 sounds play across a cut. Pick an option for each before saving." &&
              TimelineWindowViews.CrossesCutTip == "This sound plays across a cut." &&
              TimelineWindowViews.SoundCutChoices.SequenceEqual(["Cut with the motion", "Leave whole"]) &&
              TimelineWindowViews.LeaveWholeNote == "Plays whole. After the cut, it is out of sync with the motion.", "sounds across a cut");
        texts.AddRange([TimelineWindowViews.SoundCutsFooter(1), TimelineWindowViews.SoundCutsFooter(3), TimelineWindowViews.CrossesCutTip,
            .. TimelineWindowViews.SoundCutChoices, TimelineWindowViews.LeaveWholeNote]);
        texts.AddRange([TimelineWindowViews.RemovalStatus(new(3, 2))!, TimelineWindowViews.StallText(12), TimelineWindowViews.SeamPlacementNote,
            TimelineWindowViews.ShortenedText(10), TimelineWindowViews.PartRange(new MotionPart(1, 2), 1, 2, false),
            TimelineWindowViews.GapText(new JoinGap(1, 2, "b", 1, 2))]);
        check(TimelineWindowViews.PreviewTip("Blocked.", "Wanted.") == "Blocked." && TimelineWindowViews.PreviewTip(null, "Wanted.") == "Wanted." &&
              TimelineWindowViews.PreviewTip(null, null) != TimelineWindowViews.PreviewTip(null, TimelineWindowViews.PreviewNeeded),
            "preview tip: why it can't start, else why it is needed, else that it isn't");
        texts.AddRange([TimelineWindowViews.LiveTip(true, ["You", "Partner One"], null), TimelineWindowViews.LiveTip(false, [], null),
            TimelineWindowViews.PreviewTip(null, null)]);
        check(TimelineWindowViews.MatchText(new PoseMatch(120, .43f, 2.06f), 20) == "Same pose and motion as frame 20: 0.4 deg apart, worst bone 2.1 deg." &&
              TimelineWindowViews.KeepLoopTip(20, 120) == "Keeps frames 20 to 120, then the loop starts again. Removes the rest.",
            "pose match texts");
        texts.AddRange([TimelineWindowViews.MatchText(new PoseMatch(1, 1, 1), 0), TimelineWindowViews.MatchHint, TimelineWindowViews.KeepLoop,
            TimelineWindowViews.KeepLoopTip(1, 2)]);
        // A loop that arrives slow and leaves fast (the TikTok dance); an older edit's eased start.
        check(TimelineWindowViews.JumpText(.19f, 1.61f) == "The loop restarts faster than it ends." &&
              TimelineWindowViews.JumpText(2, 1) == "The loop restarts slower than it ends." &&
              TimelineWindowViews.EaseTip == "The faster side slows to match, then catches up over these frames. Length stays the same." &&
              TimelineWindowViews.EaseLegend == "Ease" && TimelineWindowViews.EaseSides.SequenceEqual(["Start", "End"]), "loop ease texts");
        texts.AddRange([TimelineWindowViews.JumpText(1, 2), TimelineWindowViews.JumpText(2, 1), TimelineWindowViews.EaseTip, TimelineWindowViews.EaseLegend,
            .. TimelineWindowViews.EaseSides]);
    }

    /// <summary>
    /// Which expression set a face comes from. A timeline loads one, so a face from another set
    /// switches it when that set holds every face already there (Smile is in smile and smile_st, Grin
    /// only in smile_st), and is refused, naming the faces in the way, when none does.
    /// </summary>
    private static void Packs(Action<bool, string> check, List<string> texts)
    {
        var resident = ImmutableHashSet.Create(StringComparer.Ordinal, "cfxf_angry");
        var sets = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal)
        {
            ["cfxf_smile"] = ["smile", "smile_st", "emot/laugh"],
            ["cfxf_smile_st"] = ["smile_st"],
            ["cfxf_wink"] = ["smile"],
            ["cfxf_laugh"] = ["emot/laugh", "emot/x"],
        };
        var smiling = Doc(100, 100, Ev("t1", "C010", TimelineLane.Expression, 0, "cfxf_smile", 30),
            Ev("t2", "C010", TimelineLane.Expression, 40, "cfxf_angry", 30)) with { FacePack = "smile" };
        TimelinePackChoice Choose(TimelineDocument doc, ImmutableArray<string> packs, string? except = null,
            IReadOnlyDictionary<string, ImmutableArray<string>>? motionPacks = null) =>
            TimelineEdits.ChoosePack(doc, packs, resident, motionPacks ?? sets, except);

        check(Choose(smiling, []) is { Pack: null, Switches: false, Mixes: false } &&
              Choose(smiling, ["emot/laugh", "SMILE"]) is { Pack: "smile", Switches: false, Mixes: false } &&
              Choose(smiling with { FacePack = null }, ["emot/laugh", "smile"]) is { Pack: "emot/laugh", Switches: false } &&
              Choose(smiling with { FacePack = "illusio_vitae", Events = [] }, ["smile_st"]) is { Pack: "smile_st", Switches: false },
            "A face always loaded needs no set; one the timeline's set holds comes from it, else from its own set while no face uses the timeline's");
        check(Choose(smiling, ["smile_st"]) is { Pack: "smile_st", Switches: true, Mixes: false },
            "Grin switches a Smile timeline to smile_st, which has Smile too");
        check(Choose(smiling, ["emot/x", "emot/laugh", "smile_st"]) is { Pack: "emot/laugh", Switches: true } &&
              Choose(smiling, ["smile_st", "emot/laugh"]) is { Pack: "smile_st", Switches: true },
            "The face's own set comes first, then any other that has all the faces");
        check(Choose(smiling with { Events = [smiling.Events[1]] }, ["smile_st"]) is { Pack: "smile_st", Switches: false },
            "Always loaded faces never hold a set");
        var winking = smiling with { Events = smiling.Events.Add(Ev("t3", "C010", TimelineLane.Expression, 70, "cfxf_wink", 20)) };
        var blocked = Choose(winking, ["smile_st"]);
        check(blocked is { Pack: "smile_st", Switches: false, Mixes: true } &&
              Choose(winking, ["smile_st"], except: "t3") is { Pack: "smile_st", Switches: true },
            "With no set for all the faces the face keeps its own set; the face being replaced doesn't count");
        check(Choose(smiling, ["smile_st"], motionPacks: new Dictionary<string, ImmutableArray<string>>()) is { Pack: "smile_st", Mixes: true },
            "A face whose sets aren't known is only in its own, so the timeline mixes");
        // A mod's own library with its own Smile: switching would play the game's Smile instead.
        var custom = smiling with { FacePack = "mymod_faces" };
        check(Choose(custom, ["smile_st"]) is { Pack: "smile_st", Switches: false, Mixes: true } &&
              Choose(custom, ["smile_st"], except: "t1") is { Pack: "smile_st", Switches: false, Mixes: false },
            "A face playing from a library the game doesn't have never switches to one it does, even with a vanilla face's name");
        check(Choose(smiling, ["mine/faces"]) is { Pack: "mine/faces", Mixes: true } &&
              Choose(smiling with { Events = [smiling.Events[1]] }, ["mine/faces"]) is { Pack: "mine/faces", Switches: false, Mixes: false },
            "The game's faces never switch to a mod's set, which only has its own faces");
        var mixedDoc = smiling with { Events = smiling.Events.Add(Ev("t3", "C010", TimelineLane.Expression, 70, "cfxf_grin", 20) with { Pack = "mine/faces" }) };
        check(Choose(mixedDoc, ["other/faces", "mine/faces"]) is { Pack: "mine/faces", Mixes: true } &&
              Choose(mixedDoc, ["other/faces"]) is { Pack: "other/faces", Mixes: true },
            "A mixing face takes a set the timeline's faces already use, else its own");

        // A mod's copy of the game's comeon set whose cfxf_comeon moves for 600 frames; the game's file has it as a 2-frame pose.
        var lengths = new Dictionary<string, IReadOnlyDictionary<string, int>?>(StringComparer.OrdinalIgnoreCase)
        {
            ["comeon"] = new Dictionary<string, int> { ["cfxf_comeon"] = 600 },
            ["smile"] = new Dictionary<string, int>(),
        };
        IReadOnlyDictionary<string, int>? Lengths(string pack) => lengths.GetValueOrDefault(pack);
        check(TimelineEdits.PlacedFrames("cfxf_comeon", "comeon", Lengths, 2) == 600 &&
              TimelineEdits.PlacedFrames("cfxf_smile", "smile", Lengths, 2) == 2 &&
              TimelineEdits.PlacedFrames("cfxf_comeon", "emot/x", Lengths, 2) == 2 &&
              TimelineEdits.PlacedFrames("cfxf_comeon", null, Lengths, 0) == 0,
            "A placed face takes its length from the set it plays from as the collection loads it, else the game's");

        var notes = new[]
        {
            TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Building)),
            TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Building, Progress: 3, Total: 40)),
            TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Loading)),
            TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Failed, Error: "Penumbra is not running.")),
            TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Off)),
        };
        var summaries = new[]
        {
            TimelineWindowViews.FaceLibrarySummary(new FaceLibraryStatus(FaceLibraryState.Ready, 1, 1)),
            TimelineWindowViews.FaceLibrarySummary(new FaceLibraryStatus(FaceLibraryState.Ready, 12, 3)),
        };
        check(notes.SequenceEqual(["Scanning mods for expression sets", "Scanning mods for expression sets: 3 of 40",
                  "Loading expression sets from your mods", "Could not list expression sets from your mods. Penumbra is not running.",
                  "Expression sets from your mods are off in Settings."]) &&
              TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.Ready)) == null &&
              TimelineWindowViews.FaceLibraryNote(new FaceLibraryStatus(FaceLibraryState.NotLoaded)) == null &&
              summaries.SequenceEqual(["1 expression set from 1 mod.", "12 expression sets from 3 mods."]),
            "Short plain lines about the mods' expression sets");
        texts.AddRange([.. notes.OfType<string>(), .. summaries]);

        var switched = TimelineEdits.PackSwitched("smile_st");
        var mixes = TimelineEdits.PacksMixed(FaceLibraryMod.AutoLibraryName);
        check(switched == "Switched to the smile_st expressions, which have all these faces." &&
              mixes == "Faces come from multiple sets. Saving copies them into Instant Edit Expressions.",
            "Short plain texts for a set switch and faces from two sets");
        texts.AddRange([switched, mixes]);

        var tips = new[]
        {
            TimelineWindowViews.PackTip("cfxf_angry", [], "smile", Choose(smiling, [])),
            TimelineWindowViews.PackTip("cfxf_smile", ["smile"], "smile", Choose(smiling, ["smile"])),
            TimelineWindowViews.PackTip("cfxf_smile_st", ["smile_st"], "smile", Choose(smiling, ["smile_st"])),
            TimelineWindowViews.PackTip("cfxf_smile_st", ["smile_st"], "smile", blocked),
            TimelineWindowViews.PackTip("cfxf_smile", ["smile"], null, Choose(smiling with { FacePack = null }, ["smile"])),
        };
        check(tips.SequenceEqual(["cfxf_angry", "cfxf_smile\nFrom this timeline's smile expressions.",
                  "cfxf_smile_st\nSwitches this timeline to the smile_st expressions.",
                  "cfxf_smile_st\nFrom the smile_st expressions.\nSaving copies it into Instant Edit Expressions.",
                  "cfxf_smile\nNeeds the smile expressions."]),
            "A picker row says which set its face comes from");
        texts.AddRange(tips);
        check(TimelineWindowViews.PackTip("cfxf_smile_st", ["smile_st"], "smile", blocked, "Ring Faces").EndsWith("into Ring Faces.", StringComparison.Ordinal),
            "A picker row names the expression library Settings chooses");
    }

    /// <summary>
    /// "This file changed in your mods.": the newest capture of the open clip heard a file other than the one read and
    /// opened. A preview's temporary file is no change in the mods (seen in game 2026-10-14: after Preview and Stop the
    /// character went back to its idle, the preview's capture stayed the newest and the banner offered to reload it).
    /// </summary>
    private static void ChangedFiles(Action<bool, string> check)
    {
        const string pap = "chara/human/c0801/animation/a0001/bt_common/emote/dance05_loop.pap";
        var mod = Path.Combine(Path.GetTempPath(), "Penumbra", "Dance Edit Mod", "dance05_loop.pap");
        var session = AnimationPreviewRules.SessionFolder(AnimationPreviewRules.PreviewRoot(Path.Combine(Path.GetTempPath(), "XIV Instant Edit")),
            "eaec0bf7bb474a29");
        var previewed = AnimationPreviewRules.PlanFiles(AnimationPreviewRules.RevisionFolder(session, 1), [pap])[pap];
        var clip = new AnimationClip(pap, "loop", 0, 0, 42, "chara/test.sklb");
        AnimationCapture Heard(string file, string hash, string id = "dance") => new(id, 1, 1, Guid.Empty, "Test", "Moogle Dance", clip, null,
            [pap], [new AnimationResource(pap, file, hash)], DateTime.UtcNow, true);
        var opened = Heard(mod, "A1");
        var current = new AnimationTimelineSource(opened, false, clip, opened.Sources[0], [], 0, [], null, null);
        var changed = Heard(mod, "B2");
        var preview = Heard(previewed, "CD94A887");
        check(TimelineWindowViews.ChangedCapture([opened], current) == null && TimelineWindowViews.ChangedCapture([Heard(mod, "A1"), opened], current) == null,
            "The file read is no change");
        check(ReferenceEquals(TimelineWindowViews.ChangedCapture([changed, opened], current), changed), "Another file heard in the mods is a change");
        check(TimelineWindowViews.ChangedCapture([Heard(mod, "B2", "other"), opened], current) == null, "Other clips' captures don't count");
        check(TimelineWindowViews.ChangedCapture([preview, opened], current) == null, "The preview's temporary file is no change in the mods");
        check(ReferenceEquals(TimelineWindowViews.ChangedCapture([preview, changed, opened], current), changed),
            "A change heard before a preview still shows after it");

        // Opened from the game's file, saved into a mod (the file read now), the mod switched off: Reload redraws and plays the clip,
        // and the game's file it was opened from comes back (seen in game 2026-11-23).
        var played = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var fromGame = Heard(pap, "A1") with { CapturedUtc = played.AddMinutes(-5) };
        var saved = current with { Capture = fromGame, Resource = new AnimationResource(pap, Path.Combine(Path.GetTempPath(), "Penumbra", "Ring Mod", "dance05_loop.pap"), "B2") };
        var gameAgain = fromGame with { CapturedUtc = played.AddSeconds(0.5) };
        check(ReferenceEquals(TimelineWindowViews.ReloadCapture([gameAgain], saved, played), gameAgain),
            "A waiting Reload opens the file opened, heard again after its play");
        check(TimelineWindowViews.ChangedCapture([gameAgain], saved) == null && TimelineWindowViews.ReloadCapture([gameAgain], saved, null) == null,
            "With no Reload played, the file opened is still no change: the game keeps playing it after a save");
        check(TimelineWindowViews.ReloadCapture([fromGame], saved, played) == null, "A capture from before the Reload's play is ignored");
        check(TimelineWindowViews.ReloadCapture([Heard(saved.Resource.ResolvedPath, "B2") with { CapturedUtc = played.AddSeconds(1) }], saved, played) == null,
            "The file read, heard after the play, is no change");
        check(TimelineWindowViews.ReloadCapture([preview with { CapturedUtc = played.AddSeconds(1) }, fromGame], saved, played) == null &&
              ReferenceEquals(TimelineWindowViews.ReloadCapture([preview with { CapturedUtc = played.AddSeconds(1) }, gameAgain], saved, played), gameAgain),
            "A Reload skips the preview's temporary file too");

        // A capture heard before the clip was read can't say the game plays another file now (in game 2026-11-26): opened from the game's
        // file, read from a first mod the listener heard, saved into a second mod and read again. No capture comes after that read, and the
        // newest, the first mod's, differs from both the file read and the one opened.
        var reread = played.AddMinutes(1);
        var firstMod = Heard(Path.Combine(Path.GetTempPath(), "Penumbra", "Ring Mod", "dance05_loop.pap"), "B2") with { CapturedUtc = reread.AddSeconds(-30) };
        var intoSecond = saved with { Resource = new AnimationResource(pap, Path.Combine(Path.GetTempPath(), "Penumbra", "Ring Mod Two", "dance05_loop.pap"), "C3") };
        check(TimelineWindowViews.ChangedCapture([firstMod, fromGame], intoSecond, reread) == null,
            "A capture from before the clip was read is no change: a save into a second mod shows no banner [file changed after a save]");
        var heardAfter = firstMod with { CapturedUtc = reread.AddSeconds(1) };
        check(ReferenceEquals(TimelineWindowViews.ChangedCapture([heardAfter, fromGame], intoSecond, reread), heardAfter),
            "Another file heard after the read still is a change [file changed after a save]");

        // The banner's Close hides it for the change it showed; nothing shows while the partner is despawned (user ruling 2026-11-23).
        var heardChange = TimelineWindowViews.ChangeOf(saved, gameAgain, null);
        var resolvedChange = TimelineWindowViews.ChangeOf(saved, null, pap.Replace('/', '\\'));
        check(heardChange == new TimelineWindowViews.FileChange(pap, "A1") && resolvedChange == new TimelineWindowViews.FileChange(pap, null),
            "A change is the file the game plays now, with its hash when heard");
        TimelineWindowViews.FileChange? closed = null;
        check(TimelineWindowViews.ShowsFileChanged(false, heardChange, ref closed) && !TimelineWindowViews.ShowsFileChanged(true, heardChange, ref closed),
            "The banner shows for a change, not while the actor is gone");
        closed = heardChange;
        check(!TimelineWindowViews.ShowsFileChanged(true, heardChange, ref closed) && closed == heardChange &&
              TimelineWindowViews.ShowsFileChanged(false, heardChange, ref closed) == false,
            "Closed stays closed for the same change, the actor gone or back");
        check(TimelineWindowViews.ShowsFileChanged(false, heardChange with { Hash = "C3" }, ref closed) && closed == null,
            "A different change shows the banner again");
        closed = heardChange;
        check(TimelineWindowViews.ShowsFileChanged(false, TimelineWindowViews.ChangeOf(saved, null, saved.Resource.ResolvedPath), ref closed) && closed == null,
            "A change to another file shows it again");
        closed = resolvedChange;
        check(!TimelineWindowViews.ShowsFileChanged(false, heardChange, ref closed) && closed == heardChange &&
              TimelineWindowViews.ShowsFileChanged(false, heardChange with { Hash = "C3" }, ref closed),
            "Closed for a file only resolved there stays closed once it is heard, until its contents change");
        closed = null;
        check(TimelineWindowViews.ShowsFileChanged(false, heardChange, ref closed), "Reopened, the clip shows the banner again");

        const string tmb = "chara/action/facial/pose/comeon.tmb";
        var face = new AnimationResource(tmb, Path.Combine(Path.GetTempPath(), "Penumbra", "Faces", "comeon.tmb"), "F1");
        var expression = opened with { ExpressionTimeline = face };
        var standalone = new AnimationTimelineSource(expression, false, clip, face, [], -1, [], null, null);
        var faceChanged = expression with { ExpressionTimeline = face with { Hash = "F2" } };
        var facePreview = expression with
        {
            ExpressionTimeline = face with { ResolvedPath = AnimationPreviewRules.PlanFiles(AnimationPreviewRules.RevisionFolder(session, 2), [tmb])[tmb], Hash = "F3" },
        };
        check(ReferenceEquals(TimelineWindowViews.ChangedCapture([faceChanged, expression], standalone), faceChanged) &&
              TimelineWindowViews.ChangedCapture([facePreview, expression], standalone) == null,
            "An expression's own timeline counts the same way, its preview included");

        // Where the collection resolves the clip now, for every actor (a mod switched on or off), heard or not.
        var read = opened.Sources[0];
        var other = Path.Combine(Path.GetTempPath(), "Penumbra", "Ring Mod", "dance05_loop.pap");
        var game = read with { ResolvedPath = pap, ModDirectory = null };
        check(TimelineWindowViews.ResolvesElsewhere(mod, read) == false &&
              TimelineWindowViews.ResolvesElsewhere(mod.ToUpperInvariant(), read) == false &&
              TimelineWindowViews.ResolvesElsewhere(pap.Replace('/', '\\'), game) == false,
            "The file read, in any case or slashes, resolves nowhere else");
        check(TimelineWindowViews.ResolvesElsewhere(other, read) == true && TimelineWindowViews.ResolvesElsewhere(pap, read) == true &&
              TimelineWindowViews.ResolvesElsewhere(other, game) == true,
            "Another mod's file or the game's own is a change, both ways");
        check(TimelineWindowViews.ResolvesElsewhere(previewed, read) == null, "A preview's temporary file says nothing");

        // The edits stay on the file read: the banner names the mod In place still saves into, none for the game's own file.
        var root = Path.Combine(Path.GetTempPath(), "Penumbra", "Ring Mod");
        var owned = new AnimationResource(pap, Path.Combine(root, "dance05_loop.pap"), "A1", "Ring Mod", root, "dance05_loop.pap", "Ring Mod");
        check(TimelineWindowViews.FileChangedBanner(owned).Contains("Ring Mod", StringComparison.Ordinal) &&
              TimelineWindowViews.FileChangedBanner(game) == TimelineWindowViews.FileChanged,
            "The changed-file banner names the mod In place saves into, and only one it can write");
    }

    /// <summary>The effect Place section's words and its turn, which keeps the axes a drag didn't change.</summary>
    private static void Places(Action<bool, string> check, List<string> texts)
    {
        static TimelineEffectLook Look(bool bound) => new(null, null, null, null, [], false, false, false, bound, default);
        var vfx = Ev("v", "C012", TimelineLane.Effect, 0, "vfx/a.avfx", 30);
        var async = Ev("a", "C173", TimelineLane.Effect, 0, "vfx/b.avfx");
        var hints = new[] { EffectPlaceEditor.RouteHint(vfx, null), EffectPlaceEditor.RouteHint(async, Look(true)), EffectPlaceEditor.RouteHint(async, Look(false)) };
        texts.AddRange(hints);
        check(hints[0] == "Moves this event only. Scales with the character's race." &&
              hints[1] == "Attached to a bone; moved at its attach point." &&
              hints[2] == "Moves this effect only, using a copy of its file.",
            "Place says what a VFX event, an attached effect file and another effect file move");

        var stored = new Vector3(.1f, .2f, .3f);
        var shown = stored * (180 / MathF.PI);
        var turned = EffectPlaceEditor.Turned(stored, shown, shown with { X = shown.X + .5f });
        check(turned.Y == stored.Y && turned.Z == stored.Z && MathF.Abs(turned.X - (shown.X + .5f) * MathF.PI / 180) < 1e-6f &&
              EffectPlaceEditor.Turned(stored, shown, shown) == stored,
            "a turn keeps the stored radians of the axes the drag didn't change");
        PropPlaces(check, texts);
    }

    private static void PropPlaces(Action<bool, string> check, List<string> texts)
    {
        check(Enumerable.Range(0, 6).Select(PropPlaceEditor.StateName).SequenceEqual(["Drawn", "Stowed", "In use", "Switch hand", "Throw", "Switch reverse"]),
            "Attach names the six states, Drawn first");
        var table = AtchTable.Parse(AtchTableFixture.Build(["tsl"], (_, state) => ("n_buki_r", state == 0 ? .85f : 1f, Vector3.Zero, Vector3.Zero)));
        check(PropPlaceEditor.BoneLine(table, "tsl", 0) == "n_buki_r, size 0.85" && PropPlaceEditor.BoneLine(table, "tsl", 1) == "n_buki_r",
            "an attach state's vanilla bone shows its size only when it isn't 1");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            check(PropPlaceEditor.BoneLine(table, "tsl", 0) == "n_buki_r, size 0.85", "the vanilla size doesn't follow the user's culture");
        }
        finally { CultureInfo.CurrentCulture = culture; }

        string[] hints = [PropPlaceEditor.RaceHint, PropPlaceEditor.SharedHint, PropPlaceEditor.OwnHint, PropPlaceEditor.UnlearnedHint];
        texts.AddRange(hints);
        check(hints.SequenceEqual([
                "Changes where this prop attaches for each race that plays this file.",
                "Other emotes using this kind of prop will move too.", "Uses a spare attach point not used by any other animation.", "Preview once to place this prop."]),
            "the prop Place hints say what a place changes");

        static TimelineField Field(string magic, string name) => TmbEntrySchema.Find(magic)!.Fields.First(f => f.Name == name);
        var summon = Ev("s", "C198", TimelineLane.Prop, 0, "", 60, Values(("Model", 1962), ("SummonId", 1), ("AtchState", 0)));
        var grouped = summon with { Group = "p1" };
        var plays = Ev("w", "C031", TimelineLane.Prop, 5, "", 1, Values(("TargetType", 3))) with { Group = "p1" };
        check(PropPlaceEditor.RawRow(grouped, Field("C198", "AtchState"), true) == PropRawRow.Hidden &&
              PropPlaceEditor.RawRow(grouped, Field("C198", "SummonId"), true) == PropRawRow.ReadOnly &&
              PropPlaceEditor.RawRow(grouped, Field("C198", "Model"), true) == PropRawRow.Editable &&
              PropPlaceEditor.RawRow(plays, Field("C031", "TargetType"), false) == PropRawRow.ReadOnly,
            "a grouped prop's Attach row is Place's, and its Slot and Plays on rows only read");
        check(PropPlaceEditor.RawRow(grouped, Field("C198", "AtchState"), false) == PropRawRow.ReadOnly,
            "without its Place section a grouped prop's Attach row shows and only reads");
        check(PropPlaceEditor.RawRow(summon, Field("C198", "AtchState"), false) == PropRawRow.Editable &&
              PropPlaceEditor.RawRow(summon, Field("C198", "SummonId"), false) == PropRawRow.Editable &&
              PropPlaceEditor.RawRow(plays with { Group = null }, Field("C031", "TargetType"), false) == PropRawRow.Editable,
            "an ungrouped prop event keeps its raw rows");

        var other = Ev("o", "C198", TimelineLane.Prop, 0, "", 60, Values(("Model", 1962), ("SummonId", 0))) with { Group = "p1" };
        var control = Ev("c", "C014", TimelineLane.Prop, 1, "", 0, Values(("ObjectControl", 3), ("ObjectPosition", 1))) with { Group = "p1" };
        var doc = Doc(60, 60, other, grouped, control);
        check(PropPlaceEditor.SummonOf(doc, control)?.Key == "s" && PropPlaceEditor.SummonOf(doc, grouped)?.Key == "s" &&
              PropPlaceEditor.SummonOf(doc, plays) == null && PropPlaceEditor.SummonOf(doc, control with { Group = null }) == null,
            "a grouped prop control places the summon on its slot");
        var head = Ev("h", "C043", TimelineLane.Prop, 0, "", 60, Values(("Model", 1962))) with { Group = "p2" };
        var tail = Ev("t", "C198", TimelineLane.Prop, 60, "", 125, Values(("Model", 1962), ("SummonId", 0))) with { Group = "p2" };
        var chain = Doc(200, 200, tail, head);
        check(PropPlaceEditor.SummonOf(chain, tail)?.Key == "h" && PropPlaceEditor.SummonOf(chain, head)?.Key == "h",
            "both summons of a chain place its first, so the one prop has one place");
        var scale = Ev("z", "C175", TimelineLane.Prop, 1, "", 0, Values(("ObjectControl", 3), ("ObjectScale", 1))) with { Group = "p1" };
        check(PropPlaceEditor.Shows(doc, control, 101) && PropPlaceEditor.Shows(doc, grouped, 101) && !PropPlaceEditor.Shows(doc, control, null) &&
              !PropPlaceEditor.Shows(doc, grouped with { Values = Values(("Model", 0), ("SummonId", 1)) }, 101) && !PropPlaceEditor.Shows(doc, plays, 101),
            "Place draws for a grouped summon or control with a summon and a race");
        check(PropPlaceEditor.RawRow(control, Field("C014", "ObjectPosition"), true) == PropRawRow.Hidden &&
              PropPlaceEditor.RawRow(scale, Field("C175", "ObjectScale"), true) == PropRawRow.Hidden &&
              PropPlaceEditor.RawRow(control, Field("C014", "ObjectPosition"), false) == PropRawRow.Editable &&
              PropPlaceEditor.RawRow(control, Field("C014", "ObjectControl"), true) == PropRawRow.Editable,
            "a grouped prop control's state row is hidden while Place shows its summon's state");
        var slotSource = new TimelinePropSource("ring mod", "Ring Mod", "chara/accessory/a0131/model/c0101a0131_ril.mdl", 1912, 1,
            ImmutableDictionary<string, string>.Empty, ImmutableDictionary<string, string>.Empty, GearPropSlots.All[0], ["j_te_l"]);
        var bending = grouped with { Source = slotSource };
        var bendingDoc = Doc(60, 60, other, bending, control);
        texts.Add(PropPlaceEditor.FollowsHint);
        check(!PropPlaceEditor.Shows(bendingDoc, bending, 101) && !PropPlaceEditor.Shows(bendingDoc, control, 101) &&
              PropPlaceEditor.Follows(bendingDoc, bending) && PropPlaceEditor.Follows(bendingDoc, control) &&
              !PropPlaceEditor.Follows(doc, grouped) && !PropPlaceEditor.Follows(bendingDoc, plays) &&
              PropPlaceEditor.FollowsHint == "Follows the animation.",
            "a prop on a game prop slot has no Place section: its summon and controls follow the animation");
        check(PropPlaceEditor.RawRow(bending, Field("C198", "AtchState"), PropPlaceEditor.Shows(bendingDoc, bending, 101)) == PropRawRow.ReadOnly,
            "a slot prop's Attach row shows and only reads");

        var still = new TimelinePropPlace(0, false, null, Vector3.Zero, Vector3.Zero, 1);
        check(PropPlaceEditor.Settled(still, 0) == null && PropPlaceEditor.Settled(still, 1) == still &&
              PropPlaceEditor.Settled(still with { OwnState = true }, 0) != null && PropPlaceEditor.Settled(still with { Size = 1.5f }, 0) != null,
            "a place that changes nothing is dropped");
    }

    /// <summary>The sound inspector's words: what each option of a sound event does.</summary>
    private static void Sounds(Action<bool, string> check, List<string> texts)
    {
        check(TimelineWindowViews.PlaysText(1) == "Once" && TimelineWindowViews.PlaysText(-1) == "Keep looping" && TimelineWindowViews.PlaysText(90) == "Custom (90)",
            "Plays names the loop values");
        check(TimelineWindowViews.RangeHint(10, 30) == "Full volume within 10, silent past 30." && TimelineWindowViews.RangeHint(2.5f, 7.25f) == "Full volume within 2.5, silent past 7.3." &&
              TimelineWindowViews.RangeHint(null, null) == "Fades as the camera moves away.", "the range hint uses the file's ranges");
        check(TimelineWindowViews.WhichText(null, ["o0", "o1", "o2"]) == "Random, any of 3" && TimelineWindowViews.WhichText("o1", ["o0", "o1", "o2"]) == "Only #2",
            "Which sound names random and pinned");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            check(TimelineWindowViews.RangeHint(2.5f, 7.25f) == "Full volume within 2.5, silent past 7.3." && TimelineWindowViews.PlaysText(1.5) == "Custom (1.5)",
                "sound numbers don't follow the user's culture");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        var scd = ScdModelFixture.RandomSet(2);
        var model = InstantEdit.Services.Audio.ScdModel.Read(scd);
        InstantEdit.Services.Audio.ScdEdits.SetLoop(model, 0, true);
        check(!TimelineWindowViews.FileLoops(scd, 0) && TimelineWindowViews.FileLoops(model.Write(), 0) && !TimelineWindowViews.FileLoops(scd, 5),
            "a file loops when its sound is marked to loop and its audio has loop points");
        check(TimelineWindowViews.FileLoops(model, 0) && !TimelineWindowViews.FileLoops(InstantEdit.Services.Audio.ScdModel.Read(scd), 0) &&
              !TimelineWindowViews.FileLoops(model, 5), "a read file answers the same without parsing it again");
        texts.AddRange(["Fades with distance", "Stops with the animation", "Cut off when the emote ends.", "Add loop points", "Couldn't read the character's position.",
            "This file has no loop points, so it plays once.", TimelineWindowViews.RangeHint(null, null)]);

        check(TimelineWindowViews.ChanceFooter(100) == "Adds up to 100%." && TimelineWindowViews.ChanceFooter(80) == "20% chance of silence." &&
              TimelineWindowViews.ChanceFooter(120) == "Adds up to 120%. Lower some chances.", "the chance footer");
        check(TimelineWindowViews.EvenShares(3).SequenceEqual([33, 33, 34]) && TimelineWindowViews.EvenShares(10).All(s => s == 10) &&
              TimelineWindowViews.EvenShares(1).SequenceEqual([100]), "even chances");
        check(TimelineWindowViews.ChannelName(2) == "Sound effects" && TimelineWindowViews.ChannelName(3) == "Channel 3" && TimelineWindowViews.ChannelName(1) == "BGM" &&
              TimelineWindowViews.ChannelName(5) == "Ambient" && TimelineWindowViews.ChannelName(16) == "Orchestrion" && TimelineWindowViews.ChannelName(17) == "Performance",
            "channel names");
        check(TimelineWindowViews.EndsEarlyTip(147, 1189) == "The track ends 1.04 s before the audio finishes, so it may cut off early.", "ends-early tooltip");
        check(TimelineWindowViews.SoundSummary(12, 10, 1.19, 2.59, "the mod's own") == "Random set · 10 sounds · 1.2 to 2.6 s · the mod's own" &&
              TimelineWindowViews.SoundSummary(1, 1, 0.5, 0.5, "vanilla") == "One sound · 1 sound · 0.5 s · vanilla" &&
              TimelineWindowViews.SoundSummary(4, 2, 1, 2, "imported") == "Cycle · 2 sounds · 1.0 to 2.0 s · imported", "summary line");
        check(TimelineWindowViews.AddedShares([50, 50], 0, 1).SequenceEqual([34, 33, 33]) && TimelineWindowViews.AddedShares([100], 0, 1).SequenceEqual([50, 50]) &&
              TimelineWindowViews.AddedShares([40, 40], 20, 1).SequenceEqual([24, 23, 33]) && TimelineWindowViews.AddedShares([100], 0, 2).SequenceEqual([34, 33, 33]) &&
              TimelineWindowViews.AddedShares([50, 50], 0, 2).SequenceEqual([25, 25, 25, 25]),
            "added sounds make room for an even share each, as the file edit does for one");
        var own = new TimelineSoundEdit([new TimelineSoundAlternative("o0", 0, null, 50, 50, 0, null, null), new TimelineSoundAlternative("o1", 1, null, 50, 100, 1, null, null)], false);
        var added = TimelineWindowViews.Placed(own, null, "sound/instant_edit/new.scd", 2, false);
        check(added.Alternatives.Select(a => (a.Id, a.Import, a.Entry, a.Share)).SequenceEqual([("o0", (string?)null, 0, 25), ("o1", null, 1, 25), ("a1", "sound/instant_edit/new.scd", 0, 25), ("a2", "sound/instant_edit/new.scd", 1, 25)]),
            "an .scd with two sounds adds two alternatives, numbered after the others");
        var replaced = TimelineWindowViews.Placed(own, "o1", "sound/instant_edit/new.scd", 3, false);
        check(replaced.Alternatives[1] is { Id: "o1", Import: "sound/instant_edit/new.scd", Entry: 0, Share: 50 } && replaced.Alternatives.Length == 2,
            "a replaced alternative plays the import's first sound and keeps its chance");
        var oneShot = new TimelineSoundEdit([new TimelineSoundAlternative("o0", 0, null, 100, 0, 0, null, null)], false);
        check(TimelineWindowViews.Placed(oneShot, null, "sound/instant_edit/new.scd", 1, true) is { Random: true, Alternatives: [{ Share: 50 }, { Id: "a1", Share: 50 }] },
            "adding to a one-shot makes it a 50/50 random set");
        var custom = own with { Custom = true };
        check(TimelineWindowViews.Placed(custom, null, "sound/instant_edit/new.scd", 1, false).Alternatives[^1] is { Id: "a1", Limit: 100, Order: 2 },
            "a set with its own limits gets the new sound at limit 100");
        // Several files picked at once are added one after another, as when added one by one.
        var batch = new[] { 1, 1, 1 }.Aggregate(oneShot, (edit, clips) => TimelineWindowViews.Placed(edit, null, $"sound/instant_edit/b{edit.Alternatives.Length}.scd", clips, !edit.Random));
        check(batch is { Random: true } && batch.Alternatives.Select(a => a.Id).SequenceEqual(["o0", "a1", "a2", "a3"]) && batch.Alternatives.Sum(a => a.Share) == 100 &&
              batch.Alternatives.Skip(1).Select(a => a.Import).SequenceEqual(["sound/instant_edit/b1.scd", "sound/instant_edit/b2.scd", "sound/instant_edit/b3.scd"]),
            "three files added to a one-shot in a row make a random set of four that adds up to 100%");
        // Rounding every older chance down on each add left the first of 20 at 0% and the last at 14%.
        var twenty = Enumerable.Range(0, 19).Aggregate(oneShot, (edit, _) => TimelineWindowViews.Placed(edit, null, $"sound/instant_edit/b{edit.Alternatives.Length}.scd", 1, !edit.Random));
        check(twenty.Alternatives.Length == 20 && twenty.Alternatives.All(a => a.Share == 5),
            "19 files added to a one-shot one at a time give all 20 sounds 5%");
        check(TimelineWindowViews.SoundBatchNote(3, 3, [], []) is { Error: false } && TimelineWindowViews.SoundBatchNote(3, 2, [], []) is { Error: false } &&
              TimelineWindowViews.SoundBatchNote(3, 2, [("bad.wav", "bad.wav could not be imported.")], []) is { Error: true, Text: var one } && one.Contains("bad.wav could not be imported.") &&
              TimelineWindowViews.SoundBatchNote(4, 2, [("a.wav", "x"), ("b.mp3", "y")], []) is { Error: true, Text: var two } && two.Contains("a.wav") && two.Contains("b.mp3"),
            "a batch says how many sounds went in, and is an error when one failed, naming it");
        // The game plays only a set's first 16 sounds.
        check(TimelineWindowViews.ChanceFooter(94, 6) == "6% chance of silence: only the first 16 sounds play." && TimelineWindowViews.ChanceFooterWarns(94, 6) &&
              TimelineWindowViews.ChanceFooter(94) == "6% chance of silence." && !TimelineWindowViews.ChanceFooterWarns(100, 0) && !TimelineWindowViews.ChanceFooterWarns(94, 0),
            "the footer names sounds past 16");
        check(TimelineWindowViews.ChanceFooter(100, 6) == "Adds up to 106%. Lower some chances." && !TimelineWindowViews.ChanceFooterWarns(100, 6) &&
              TimelineWindowViews.ChanceFooter(96, 6) == "Adds up to 102%. Lower some chances." && !TimelineWindowViews.ChanceFooterWarns(96, 6),
            "chances past 16 still count toward the 100% the file can hold");
        // Review I-3: the cap counts the edit, which runs ahead of the shown file while a volume change is written.
        var fifteen = new TimelineSoundEdit([.. Enumerable.Range(0, 15).Select(i => new TimelineSoundAlternative($"o{i}", i, null, 6, 0, (short)i, null, null))], false);
        check(TimelineWindowViews.SoundsFit(fifteen, 1) && !TimelineWindowViews.SoundsFit(fifteen, 2) &&
              !TimelineWindowViews.SoundsFit(TimelineWindowViews.Placed(fifteen, null, "sound/instant_edit/x.scd", 1, false), 1), "the 16 counts the edit's sounds");
        check(TimelineWindowViews.EvenShares(17).SequenceEqual([.. Enumerable.Repeat(6, 15), 10, 0]) &&
              TimelineWindowViews.EvenShares(20).Skip(16).All(s => s == 0) && TimelineWindowViews.EvenShares(16).Sum() == 100, "even chances skip sounds past 16");
        check(TimelineWindowViews.SoundBatchNote(5, 2, [], ["c.wav", "d.wav", "e.wav"]) is { Error: true, Text: "Added 2 of 5 sounds. The game plays at most 16. Not added: c.wav, d.wav, e.wav." } &&
              TimelineWindowViews.SoundBatchNote(5, 2, [("b.wav", "x")], ["d.wav", "e.wav"]) is { Error: true, Text: "Added 2 of 5 sounds. The game plays at most 16. Not added: d.wav, e.wav, b.wav." },
            "a batch that fills the set names the rest");
        check(TimelineWindowViews.PastPlayedWarning([0]) == null && TimelineWindowViews.PastPlayedWarning([]) == null &&
              TimelineWindowViews.PastPlayedWarning([6]) == "A random set has more than 16 sounds, so 6% of plays will be silent." &&
              TimelineWindowViews.PastPlayedWarning([6, 20]) == "2 random sets have more than 16 sounds, so some plays will be silent.", "the save warning");
        texts.AddRange([TimelineWindowViews.SetFullTip, TimelineWindowViews.NeverPlaysTip, TimelineWindowViews.NeverPlaysText, TimelineWindowViews.ChanceFooter(94, 6),
            TimelineWindowViews.SoundBatchNote(5, 2, [], ["c.wav"]).Text, TimelineWindowViews.PastPlayedWarning([6])!, TimelineWindowViews.PastPlayedWarning([6, 20])!]);
        check(TimelineWindowViews.SoundSpan([1.19, 2.59, 1.5], null) == (36, 78) && TimelineWindowViews.SoundSpan([1.19, 2.59, 1.5], 2) == (45, 45) &&
              TimelineWindowViews.SoundSpan([], null) == (0, 0) && TimelineWindowViews.SoundSpan([1.0], 5) == (30, 30),
            "a random clip is solid to its shortest sound and runs to its longest; a pinned one is that sound's length");
        check(TimelineWindowViews.SoundAsk("moan.scd", 3, false) == "moan.scd is also played by 3 other animations in this mod." &&
              TimelineWindowViews.SoundAsk("moan.scd", 1, true) == "moan.scd is also played by 1 other animation in this mod. Only the file used by your collection will change.",
            "the save question names the file and how many others play it");
        check(TimelineWindowViews.SoundAsk("moan.scd", 0, false, true) == "moan.scd replaces a game sound, so game animations play it too." &&
              TimelineWindowViews.SoundAsk("moan.scd", 2, false, true) == "moan.scd is also played by 2 other animations in this mod and by game animations.",
            "the save question also asks about a game sound the mod replaces");
        check(TimelineWindowViews.PinGone("o2", ["o0", "o1"], "moan.scd") == "moan.scd: an event is set to a removed sound. Pick another in Which sound." &&
              TimelineWindowViews.PinGone("o1", ["o0", "o1"], "moan.scd") == null && TimelineWindowViews.PinGone(null, [], "moan.scd") == null,
            "a pin naming a sound the file no longer has holds back save and preview");
        check(TimelineWindowViews.ReplaceGone(own, "o3", "new.wav") == "new.wav was imported, but the sound it was replacing is gone. Add it again." &&
              TimelineWindowViews.ReplaceGone(own, "o1", "new.wav") == null && TimelineWindowViews.ReplaceGone(own, null, "new.wav") == null,
            "an import for a sound removed meanwhile says so instead of blaming a drag");
        texts.AddRange(["Change the sound everywhere?", "Everywhere", "Only here", "Reading the sound files.", "Checking the mod.",
            TimelineWindowViews.SoundAsk("a.scd", 2, true), TimelineWindowViews.SoundAsk("a.scd", 0, true, true),
            TimelineWindowViews.PinGone("x", [], "a.scd")!, TimelineWindowViews.ReplaceGone(own, "x", "a.wav")!, "a.wav is already in place."]);
        texts.AddRange(["Above 100% may clip.", "These chances follow the file's own rules. Even chances replaces them.", "Turns this into a random set.",
            "Replace with audio file", "Match length", "Remove", "Add sound", "Even chances", "Match lengths", "Full volume within", "Silent past", "Channel", "Loop",
            TimelineWindowViews.ChanceFooter(80), TimelineWindowViews.ChanceFooter(120), TimelineWindowViews.EndsEarlyTip(1, 2)]);
    }

    // An imported sound placed into a set, as the Timeline's Sound file section and the Sound library window both place it.
    private static void PlaceImports(Action<bool, string> check, List<string> texts)
    {
        var full = InstantEdit.Services.Audio.ScdModel.Read(ScdModelFixture.RandomSet(16));
        var fullEdit = TimelineSoundEdits.Initial(full, 0);
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, null, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Placed: null, Error: "new.wav can't be added. The game plays at most 16 sounds in a set." } placedFull &&
              placedFull.Error!.EndsWith(TimelineWindowViews.SetFullTip, StringComparison.Ordinal),
            "PlaceImportFull: a set of 16 takes no more sounds");
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, fullEdit.Alternatives[3].Id, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { } swapped } && swapped.Alternatives.Length == 16 && swapped.Alternatives[3].Import == "sound/instant_edit/new.scd",
            "PlaceImportFull: a full set still takes a sound in place of one of its own");
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, "gone", "sound/instant_edit/new.scd", 1, "new.wav") is
              { Placed: null, Error: "new.wav was imported, but the sound it was replacing is gone. Add it again." },
            "PlaceImportReplaceGone: a sound removed while its replacement converted says so");
        var oneShot = InstantEdit.Services.Audio.ScdModel.Read(AudioFixture.Template());
        var oneShotEdit = TimelineSoundEdits.Initial(oneShot, 0);
        check(TimelineWindowViews.PlaceImport(oneShotEdit, oneShot, 0, null, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { Random: true, Alternatives: [{ Share: 50 }, { Import: "sound/instant_edit/new.scd", Share: 50 }] } },
            "PlaceImportOneShotTurnsRandom: a sound added to a one-shot makes a 50/50 random set");
        check(TimelineWindowViews.PlaceImport(oneShotEdit, oneShot, 0, oneShotEdit.Alternatives[0].Id, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { Random: false, Alternatives: [{ Import: "sound/instant_edit/new.scd" }] } },
            "PlaceImportOneShotTurnsRandom: a one-shot's sound replaced stays a one-shot");
        texts.AddRange([TimelineWindowViews.PlaceImport(fullEdit, full, 0, null, "sound/instant_edit/new.scd", 1, "new.wav").Error!,
            "new.wav can't be added: you can only add sounds to a random set or a single sound."]);
    }

    private static void SwingTexts(Action<bool, string> check, List<string> texts)
    {
        var kinds = TimelineWindowViews.LayerKinds;
        check(kinds.IndexOf(MotionLayerKind.Noise) == kinds.IndexOf(MotionLayerKind.Swing) + 1 && !kinds.Contains((MotionLayerKind)15),
            "The layer menu offers Noise right after Swing, with no sway layer between");
        texts.AddRange(["Follow", "How far the lower bones trail the top one. Ctrl+click to type.", "Hold", "Stays in place while the bones swing.",
            "How far the end of each chain swings. Ctrl+click to type.", "How far the bones twist along their length. Ctrl+click to type.",
            "Game physics also affect this bone.", "Select bones to swing."]);
    }

    private static void MotionKeysHint(Action<bool, string> check, List<string> texts)
    {
        var withKeys = MotionEdits.AddMotionKeys(Doc(60, 60), out var key, out _);
        var plain = MotionEdits.Add(Doc(60, 60), MotionLayerKind.Offset, 0, 60, out var plainKey, out _);
        var hint = TimelineWindowViews.LayerHint(MotionEdits.Find(withKeys, key)!);
        texts.Add(hint);
        check(hint == "The motion's own key poses. Edit, move or delete them like any other keys.",
            "The Motion keys layer says what it does");
        check(TimelineWindowViews.LayerHint(MotionEdits.Find(plain, plainKey)!) == TimelineWindowViews.LayerKindHint(MotionLayerKind.Offset),
            "An ordinary offset keeps the offset hint");
        texts.AddRange([MotionEdits.MotionKeysName, TimelineWindowViews.MotionKeysWait]);
        check(TimelineWindowViews.MotionKeysTip(true) == hint && TimelineWindowViews.MotionKeysTip(false) == TimelineWindowViews.MotionKeysWait,
            "The Add menu's Motion keys item says what it does, or that it waits for the motion");

        // The summary line counts the changes by kind, for key poses and bone keys; pins are the editor's, not the user's.
        static MotionKeyMove Move(string? bone, float source, MotionKeyChange change) => new(bone, source, (int)source + 5, change);
        string Summary(params MotionKeyMove[] moves) => TimelineWindowViews.MotionKeysSummary(43, 5, new MotionKeyTiming(MarkerDetail.Normal, [.. moves]));
        var unchanged = TimelineWindowViews.MotionKeysSummary(43, 5, new MotionKeyTiming());
        var one = TimelineWindowViews.MotionKeysSummary(1, 1, new MotionKeyTiming());
        var poseMoved = Summary(Move(null, 50, MotionKeyChange.Moved));
        var pinned = Summary(Move("j_b1", 20, MotionKeyChange.Pinned));
        var boneMoved = Summary(Move("j_b1", 20, MotionKeyChange.Moved), Move("j_b1", 70, MotionKeyChange.Pinned));
        var poseDeleted = Summary(Move(null, 50, MotionKeyChange.Deleted));
        var several = Summary(Move(null, 20, MotionKeyChange.Moved), Move(null, 50, MotionKeyChange.Moved), Move(null, 30, MotionKeyChange.Added),
            Move("j_b1", 20, MotionKeyChange.Deleted), Move("j_b2", 40, MotionKeyChange.Added), Move("j_b2", 60, MotionKeyChange.Added));
        texts.AddRange([unchanged, one, poseMoved, pinned, boneMoved, poseDeleted, several]);
        check(unchanged == "43 bones · 5 key poses · No changes yet" && one == "1 bone · 1 key pose · No changes yet",
            "The Motion keys summary counts the bones and key poses");
        check(poseMoved.EndsWith(" · 1 key pose moved", StringComparison.Ordinal) && pinned == unchanged &&
              boneMoved.EndsWith(" · 1 bone key moved", StringComparison.Ordinal) && poseDeleted.EndsWith(" · 1 key pose deleted", StringComparison.Ordinal),
            "The Motion keys summary counts one change by kind, and not a pin");
        check(several == "43 bones · 5 key poses · 2 key poses moved, 1 added · 2 bone keys added, 1 deleted",
            "The Motion keys summary puts several kinds of change on one short line");

        // Posed keys count too: a key with a value change, whether or not the timing changed; a key at no change doesn't.
        var bent = new BoneTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .3f), Vector3.One);
        var still = new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        var posedDoc = MotionEdits.SetKey(MotionEdits.SetKey(withKeys, key, 50, "j_b1", bent), key, 50, "j_b2", bent);
        var posedLayer = MotionEdits.Find(posedDoc, key)!;
        var posed = TimelineWindowViews.MotionKeysSummary(43, 5, posedLayer);
        var twoPosed = TimelineWindowViews.MotionKeysSummary(43, 5, MotionEdits.Find(MotionEdits.SetKey(posedDoc, key, 20, "j_b1", bent), key)!);
        var zero = TimelineWindowViews.MotionKeysSummary(43, 5, MotionEdits.Find(MotionEdits.SetKey(withKeys, key, 50, "j_b1", still), key)!);
        var posedAndMoved = TimelineWindowViews.MotionKeysSummary(43, 5,
            posedLayer with { Timing = posedLayer.Timing! with { Moves = [Move(null, 20, MotionKeyChange.Moved)] } });
        texts.AddRange([posed, twoPosed, zero, posedAndMoved]);
        check(posedLayer.Timing!.Moves.IsEmpty && posed == "43 bones · 5 key poses · 1 key posed" && twoPosed.EndsWith(" · 2 keys posed", StringComparison.Ordinal),
            "The Motion keys summary counts posed keys with no timing change");
        check(zero == unchanged, "The Motion keys summary doesn't count a key at no change");
        check(posedAndMoved == "43 bones · 5 key poses · 1 key pose moved · 1 key posed", "The Motion keys summary joins posed keys to the other changes");

        // On a loop the first and last key poses are one key, posed together: they count once.
        var ends = MotionEdits.Find(MotionEdits.SetKey(MotionEdits.SetKey(withKeys, key, 0, "j_b1", bent), key, 60, "j_b1", bent), key)!;
        var looped = TimelineWindowViews.MotionKeysSummary(43, 5, ends, loops: true);
        var once = TimelineWindowViews.MotionKeysSummary(43, 5, ends);
        var oneEnd = TimelineWindowViews.MotionKeysSummary(43, 5, MotionEdits.Find(MotionEdits.SetKey(withKeys, key, 0, "j_b1", bent), key)!, loops: true);
        texts.AddRange([looped, once, oneEnd]);
        check(ends.End == 60 && looped.EndsWith(" · 1 key posed", StringComparison.Ordinal) && once.EndsWith(" · 2 keys posed", StringComparison.Ordinal) &&
              oneEnd.EndsWith(" · 1 key posed", StringComparison.Ordinal), "The Motion keys summary counts a loop's posed ends once");
    }

    private static void Texts(Action<bool, string> check, List<string> texts)
    {
        check(TimelineWindowViews.Frames(1.5f) == 45 && TimelineWindowViews.Frames(1 / 60f) == 1 && TimelineWindowViews.Frames(float.NaN) == 0,
            "Seconds become whole frames, rounded half away from zero");
        check(TimelineWindowViews.SoundFrames(1.01f) == 31 && TimelineWindowViews.SoundFrames(null) == 0 &&
              TimelineWindowViews.SoundFrames(-1) == 0 && TimelineWindowViews.SoundFrames(float.PositiveInfinity) == 0 &&
              TimelineWindowViews.SoundFrames(10000) == TimelineDocument.MaxFrames,
            "A sound takes its length in frames rounded up, nothing when unknown, at most the TMB range");

        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var frame = TimelineWindowViews.FrameText(36);
            var length = TimelineWindowViews.LengthText(Doc(75, 60));
            var duration = TimelineWindowViews.DurationText(30);
            texts.AddRange([frame, length, duration, TimelineWindowViews.DurationText(1), TimelineWindowViews.DurationText(9999999)]);
            check(frame == "1.2s · frame 36", "The playhead reads seconds and the frame, whatever the culture");
            check(length == "2.5s · 75 frames · was 2s", "A changed length shows the old one");
            check(TimelineWindowViews.LengthText(Doc(60, 60)) == "2s · 60 frames", "An unchanged length shows no old one");
            check(duration == "1s · 30 frames" && TimelineWindowViews.DurationText(1) == "0.03s · 1 frame", "Durations read seconds and frames");
            check(TimelineWindowViews.DurationText(9999999) == "until the end", "Mod durations past the TMB range read until the end");
            var free = ImmutableDictionary<string, double>.Empty.Add(TmbEntrySchema.TimeControlField, 0);
            TimelineEvent Face(int start) => new("t" + start, "C010", TimelineLane.Expression, start, 10, true, "cfxf_smile",
                TimelineAccess.Editable, null, false, free);
            var faces = Doc(100, 100, Face(0), Face(60));
            var holds = new[] { TimelineWindowViews.HoldText(faces, faces.Events[0]), TimelineWindowViews.HoldText(faces, faces.Events[1]) };
            texts.AddRange(holds);
            check(holds.SequenceEqual(["Holds until the next expression", "Holds until the end"]), "A face without time control says how long it holds");
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        var visibility = TmbEntrySchema.Get("C012").Fields.Single(field => field.Name == "Visibility");
        var position = TmbEntrySchema.Get("C063").Fields.Single(field => field.Name == "PositionFlags");
        var time = TmbEntrySchema.Get("C010").Fields.Single(field => field.Name == "TimeControl");
        var scale = TmbEntrySchema.Get("C012").Fields.Single(field => field.Name == "Scale.X");
        var index = TmbEntrySchema.Get("C063").Fields.Single(field => field.Name == "SoundIndex");
        var values = new[]
        {
            TimelineWindowViews.FieldText(visibility, 3), TimelineWindowViews.FieldText(visibility, 9),
            TimelineWindowViews.FieldText(position, 5), TimelineWindowViews.FieldText(position, 0),
            TimelineWindowViews.FieldText(time, 1), TimelineWindowViews.FieldText(time, 0),
            TimelineWindowViews.FieldText(scale, .5), TimelineWindowViews.FieldText(index, 2),
        };
        texts.AddRange(values);
        check(values.SequenceEqual(["Always with triggers", "9", "3D range, Use bind point", "None", "Yes", "No", "0.5", "2"]),
            "Read-only field values use their option names");

        check(TimelineWindowViews.SoundFilter.Contains(".wav", StringComparison.Ordinal) &&
              TimelineWindowViews.SoundFilter.Contains(".ogg", StringComparison.Ordinal) &&
              TimelineWindowViews.SoundFilter.Contains(".scd", StringComparison.Ordinal) &&
              TimelineWindowViews.EffectFilter.Contains(".avfx", StringComparison.Ordinal),
            "The import dialogs offer .wav, .ogg, .scd and .avfx");
        var name = TimelineWindowViews.DefaultModName("Joy - Instant Edit");
        texts.Add(name);
        check(name == "Joy - Instant Edit Timeline", "A timeline save suggests the clip's mod name with Timeline");
        check(TimelineWindowViews.ActorOptionName(" Partner ") == "Partner" && TimelineWindowViews.ActorOptionName(null) == "You" &&
              TimelineWindowViews.ActorOptionName("  ") == "You",
            "An actor's option is named after the actor, else You");
        texts.Add(TimelineWindowViews.NoWritableSource);
    }
}
