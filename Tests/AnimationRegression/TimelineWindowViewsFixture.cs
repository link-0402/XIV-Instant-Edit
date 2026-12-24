using System.Collections.Immutable;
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
/// The Timeline window's choices behind its controls: the gizmo's drags, why a save is blocked, the catalog key, the files a save
/// packages, typed game paths, expression packs, sound sets and when the open file changed in the mods.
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
        Pickers(check);
        SaveProblems(check);
        CatalogKeys(check);
        AddedFiles(check);
        GamePaths(check);
        PathField(check);
        Packs(check);
        FramesAndNames(check);
        Sounds(check);
        PlaceImports(check);
        Places(check);
        ChangedFiles(check);
        PoseLoops(check);
        GizmoRow(check);
    }

    // The Bones window's gizmo row: Turn and Move, and the IK box that makes a turn keep joints in range and a move drag.
    private static void GizmoRow(Action<bool, string> check)
    {
        var body = HipDragFixture.Body();
        MotionLayer Layer(MotionLayerKind kind, PoseComponents components, ImmutableArray<MotionPin> pins = default) =>
            new("m1", kind, "Layer 1", 0, 30, 0, 0, 1, components, MotionInterpolation.Linear, [], default, Pins: pins.IsDefault ? [] : pins);
        var offset = Layer(MotionLayerKind.Offset, PoseComponents.Rotation | PoseComponents.Position);
        var turnOnly = Layer(MotionLayerKind.Pose, PoseComponents.Rotation);
        var pin = Layer(MotionLayerKind.Pin, PoseComponents.Rotation | PoseComponents.Position, [new("j_te_l")]);
        GizmoChoice Choice(MotionLayer layer, string? bone, bool ik) => TimelineWindowViews.Gizmo(layer, bone, body, ik);

        check(Choice(offset, "j_te_l", false) is { Ik: false, IkEnabled: true, Drags: false }, "without IK the gizmo moves a hand plainly");
        check(Choice(offset, "j_te_l", true).Drags && Choice(offset, PinChains.Hips, true).Drags,
            "with IK the gizmo drags a hand and the hips");
        check(Choice(turnOnly, "j_te_l", false) is { Drags: false, IkEnabled: true } && Choice(turnOnly, "j_te_l", true) is { Drags: true },
            "a turn-only layer moves only by dragging");
        check(Choice(turnOnly, PinChains.Hips, true) is { Drags: false, Ik: true },
            "a turn-only layer can't drag the hips, which move; IK still keeps the ball's turns in range");
        check(Choice(pin, "j_te_l", true) is { IkEnabled: false, Ik: false, Drags: false },
            "a pin layer has no IK; its gizmo moves its key");
        check(Choice(offset, "n_root", true) is { Drags: false, Ik: true } && TimelineWindowViews.DragGizmo(offset, "n_root", body) != null,
            "the root moves plainly: it can't be dragged");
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
        check(lip is { Drags: true, Ik: true, IkEnabled: true } && TimelineWindowViews.DragGizmo(offset, "j_f_dlip_01_l", face) == null,
            "a lower lip drags, bending the jaw");
        check(jaw is { Drags: false, Ik: false, IkEnabled: false } && TimelineWindowViews.DragGizmo(offset, "j_f_ago", face) != null &&
              TimelineWindowViews.Gizmo(turnOnly, "j_f_ago", face, true, MotionEvaluator.Index(face)) is { Drags: false, Ik: false, IkEnabled: false },
            "a bone right under the face has nothing to bend: the gizmo moves or turns it itself, with no IK");
    }

    // A numbered pose's timeline holds at its last entry's end while its motion loops (Idle pose 3 and a smoking pack's ground
    // sit, 2026-10-29); its faces still play again each time that much time passes (2026-11-04).
    private static void PoseLoops(Action<bool, string> check)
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

    private static void Pickers(Action<bool, string> check)
    {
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

    private static void SaveProblems(Action<bool, string> check)
    {
        var candidate = new SkeletonCandidate(new SkeletonSource(SkeletonSourceKind.Game, new AnimationResource("a", "b", "c")),
            new SkeletonDescription("skeleton", "print", [], [], [], []), 0, "fits");
        var matched = new SkeletonResolution(SkeletonResolutionState.Matched, [candidate], candidate);
        var ambiguous = new SkeletonResolution(SkeletonResolutionState.Ambiguous, [candidate, candidate], null, "Several skeletons fit.");
        string? Problem(bool editable, string? reason, bool inPlace, bool writable, bool lengthChanged, SkeletonResolution? resolution) =>
            TimelineWindowViews.SaveProblem(editable, reason, inPlace, writable, lengthChanged, resolution);
        check(Problem(false, "Unterminated animation timeline string.", false, true, false, matched) is { Length: > 0 },
            "A read-only timeline can't be saved");
        check(Problem(false, null, false, true, false, matched) is { Length: > 0 }, "A read-only timeline without a reason is blocked too");
        check(Problem(true, null, true, false, false, matched) == TimelineWindowViews.NoWritableSource,
            "In place without a writable source asks for a new mod");
        check(Problem(true, null, true, true, false, null) == null && Problem(true, null, false, false, false, null) == null,
            "Without a length change the skeleton does not matter");
        check(Problem(true, null, false, false, true, matched) == null, "A length change with a matched skeleton saves");
        check(Problem(true, null, false, false, true, ambiguous) is { Length: > 0 },
            "A length change waits for the skeleton choice");
        check(Problem(true, null, false, false, true, null) is { Length: > 0 }, "A length change without a skeleton match is blocked");

        var past = Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 12, "sound/a.scd"), Ev("b", "C063", TimelineLane.Sound, 15, "sound/b.scd"),
            Ev("c", "C063", TimelineLane.Sound, 9, "sound/c.scd"));
        check(TimelineWindowViews.PastEndWarning(past) != null &&
              TimelineWindowViews.PastEndWarning(Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 10, "sound/a.scd"))) != null,
            "Events starting at or past the end are warned about");
        check(TimelineWindowViews.PastEndWarning(Doc(10, 10, Ev("a", "C063", TimelineLane.Sound, 9, "sound/a.scd"))) == null,
            "No warning while every event starts before the end");

        // A dance mod's motion: a 15.17 s motion under a header copied from a 1 s walk,
        // with a second loop's events laid out after the first.
        var dance = Doc(455, 455, Ev("motion", "C009", TimelineLane.Motion, 0, "cbem_dance12_2lp", 455, access: TimelineAccess.Locked),
            Ev("step", "C042", TimelineLane.Other, 200, access: TimelineAccess.Movable),
            Ev("again", "C042", TimelineLane.Other, 466, access: TimelineAccess.Movable)) with { HeaderLength = 30 };
        check(TimelineWindowViews.HeaderNote(dance) != null && TimelineWindowViews.PastEndWarning(dance) != null,
            "A header length the motion disagrees with gets a note, and the warning follows the motion");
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

    private static void GamePaths(Action<bool, string> check)
    {
        string? Path(string text, TimelineAddKind kind, out string? error) => TimelineWindowViews.GamePath(text, kind, out error);
        check(Path("  Sound\\Foo\\Bar.SCD ", TimelineAddKind.Sound, out var error) == "sound/foo/bar.scd" && error == null,
            "A typed sound path is trimmed, lowercased and uses forward slashes");
        check(Path("/vfx/common/eff/a.avfx", TimelineAddKind.Effect, out error) == "vfx/common/eff/a.avfx" && error == null,
            "A typed effect path loses its leading slash");
        check(Path("sound/foo/bar.avfx", TimelineAddKind.Sound, out error) == null && error != null,
            "A sound path must end in .scd");
        check(Path("vfx/foo/bar.scd", TimelineAddKind.Effect, out error) == null && error != null,
            "An effect path must end in .avfx");
        check(Path("sound/foo bar/x.scd", TimelineAddKind.Sound, out error) == null && error != null &&
              Path("sound/../x.scd", TimelineAddKind.Sound, out error) == null && error != null &&
              Path("C:/sound/x.scd", TimelineAddKind.Sound, out error) == null && error != null,
            "Paths the game can't load are refused");
        check(Path("   ", TimelineAddKind.Sound, out error) == null && error != null, "An empty path is refused");
        check(Path("cfxf_smile", TimelineAddKind.Expression, out error) == null && error != null, "Only sounds and effects take a game path");
    }

    private static void PathField(Action<bool, string> check)
    {
        var lolo = Ev("t1", "C063", TimelineLane.Sound, 0, "sound/lolo.scd");
        check(TimelineWindowViews.WithPath(lolo, @" Sound\Other.SCD ", out var e1) is { Path: "sound/other.scd" } && e1 == null, "a typed path is normalised");
        check(ReferenceEquals(TimelineWindowViews.WithPath(lolo, "sound/lolo.scd", out _), lolo), "the same path changes nothing");
        check(TimelineWindowViews.WithPath(lolo, "vfx/a.avfx", out var e2) == null && e2 != null, "a sound keeps .scd");
        var vfx = lolo with { Magic = "C012", Lane = TimelineLane.Effect, Path = "vfx/a.avfx" };
        check(TimelineWindowViews.WithPath(vfx, "vfx/b.avfx", out _) is { Path: "vfx/b.avfx" }, "an effect takes another .avfx");
        MissingCopies(check, lolo);
    }

    private static void MissingCopies(Action<bool, string> check, TimelineEvent lolo)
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
    }

    /// <summary>
    /// Which expression set a face comes from. A timeline loads one, so a face from another set
    /// switches it when that set holds every face already there (Smile is in smile and smile_st, Grin
    /// only in smile_st), and is refused, naming the faces in the way, when none does.
    /// </summary>
    private static void Packs(Action<bool, string> check)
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
    }

    /// <summary>The effect Place section's turn, which keeps the axes a drag didn't change.</summary>
    private static void Places(Action<bool, string> check)
    {
        var stored = new Vector3(.1f, .2f, .3f);
        var shown = stored * (180 / MathF.PI);
        var turned = EffectPlaceEditor.Turned(stored, shown, shown with { X = shown.X + .5f });
        check(turned.Y == stored.Y && turned.Z == stored.Z && MathF.Abs(turned.X - (shown.X + .5f) * MathF.PI / 180) < 1e-6f &&
              EffectPlaceEditor.Turned(stored, shown, shown) == stored,
            "a turn keeps the stored radians of the axes the drag didn't change");
        PropPlaces(check);
    }

    private static void PropPlaces(Action<bool, string> check)
    {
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
        check(!PropPlaceEditor.Shows(bendingDoc, bending, 101) && !PropPlaceEditor.Shows(bendingDoc, control, 101) &&
              PropPlaceEditor.Follows(bendingDoc, bending) && PropPlaceEditor.Follows(bendingDoc, control) &&
              !PropPlaceEditor.Follows(doc, grouped) && !PropPlaceEditor.Follows(bendingDoc, plays),
            "a prop on a game prop slot has no Place section: its summon and controls follow the animation");
        check(PropPlaceEditor.RawRow(bending, Field("C198", "AtchState"), PropPlaceEditor.Shows(bendingDoc, bending, 101)) == PropRawRow.ReadOnly,
            "a slot prop's Attach row shows and only reads");

        var still = new TimelinePropPlace(0, false, null, Vector3.Zero, Vector3.Zero, 1);
        check(PropPlaceEditor.Settled(still, 0) == null && PropPlaceEditor.Settled(still, 1) == still &&
              PropPlaceEditor.Settled(still with { OwnState = true }, 0) != null && PropPlaceEditor.Settled(still with { Size = 1.5f }, 0) != null,
            "a place that changes nothing is dropped");
    }

    /// <summary>What the sound inspector's edits do to a sound event's set, and the file and pin checks behind it.</summary>
    private static void Sounds(Action<bool, string> check)
    {
        var scd = ScdModelFixture.RandomSet(2);
        var model = InstantEdit.Services.Audio.ScdModel.Read(scd);
        InstantEdit.Services.Audio.ScdEdits.SetLoop(model, 0, true);
        check(!TimelineWindowViews.FileLoops(scd, 0) && TimelineWindowViews.FileLoops(model.Write(), 0) && !TimelineWindowViews.FileLoops(scd, 5),
            "a file loops when its sound is marked to loop and its audio has loop points");
        check(TimelineWindowViews.FileLoops(model, 0) && !TimelineWindowViews.FileLoops(InstantEdit.Services.Audio.ScdModel.Read(scd), 0) &&
              !TimelineWindowViews.FileLoops(model, 5), "a read file answers the same without parsing it again");
        check(TimelineWindowViews.EvenShares(3).SequenceEqual([33, 33, 34]) && TimelineWindowViews.EvenShares(10).All(s => s == 10) &&
              TimelineWindowViews.EvenShares(1).SequenceEqual([100]), "even chances");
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
        // Review I-3: the cap counts the edit, which runs ahead of the shown file while a volume change is written.
        var fifteen = new TimelineSoundEdit([.. Enumerable.Range(0, 15).Select(i => new TimelineSoundAlternative($"o{i}", i, null, 6, 0, (short)i, null, null))], false);
        check(TimelineWindowViews.SoundsFit(fifteen, 1) && !TimelineWindowViews.SoundsFit(fifteen, 2) &&
              !TimelineWindowViews.SoundsFit(TimelineWindowViews.Placed(fifteen, null, "sound/instant_edit/x.scd", 1, false), 1), "the 16 counts the edit's sounds");
        check(TimelineWindowViews.EvenShares(17).SequenceEqual([.. Enumerable.Repeat(6, 15), 10, 0]) &&
              TimelineWindowViews.EvenShares(20).Skip(16).All(s => s == 0) && TimelineWindowViews.EvenShares(16).Sum() == 100, "even chances skip sounds past 16");
        check(TimelineWindowViews.SoundSpan([1.19, 2.59, 1.5], null) == (36, 78) && TimelineWindowViews.SoundSpan([1.19, 2.59, 1.5], 2) == (45, 45) &&
              TimelineWindowViews.SoundSpan([], null) == (0, 0) && TimelineWindowViews.SoundSpan([1.0], 5) == (30, 30),
            "a random clip is solid to its shortest sound and runs to its longest; a pinned one is that sound's length");
        check(TimelineWindowViews.PinGone("o2", ["o0", "o1"], "moan.scd") != null &&
              TimelineWindowViews.PinGone("o1", ["o0", "o1"], "moan.scd") == null && TimelineWindowViews.PinGone(null, [], "moan.scd") == null,
            "a pin naming a sound the file no longer has holds back save and preview");
        check(TimelineWindowViews.ReplaceGone(own, "o3", "new.wav") != null &&
              TimelineWindowViews.ReplaceGone(own, "o1", "new.wav") == null && TimelineWindowViews.ReplaceGone(own, null, "new.wav") == null,
            "an import for a sound removed meanwhile is caught");
    }

    // An imported sound placed into a set, as the Timeline's Sound file section and the Sound library window both place it.
    private static void PlaceImports(Action<bool, string> check)
    {
        var full = InstantEdit.Services.Audio.ScdModel.Read(ScdModelFixture.RandomSet(16));
        var fullEdit = TimelineSoundEdits.Initial(full, 0);
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, null, "sound/instant_edit/new.scd", 1, "new.wav") is { Placed: null, Error: not null },
            "PlaceImportFull: a set of 16 takes no more sounds");
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, fullEdit.Alternatives[3].Id, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { } swapped } && swapped.Alternatives.Length == 16 && swapped.Alternatives[3].Import == "sound/instant_edit/new.scd",
            "PlaceImportFull: a full set still takes a sound in place of one of its own");
        check(TimelineWindowViews.PlaceImport(fullEdit, full, 0, "gone", "sound/instant_edit/new.scd", 1, "new.wav") is
              { Placed: null, Error: not null },
            "PlaceImportReplaceGone: a sound removed while its replacement converted isn't placed");
        var oneShot = InstantEdit.Services.Audio.ScdModel.Read(AudioFixture.Template());
        var oneShotEdit = TimelineSoundEdits.Initial(oneShot, 0);
        check(TimelineWindowViews.PlaceImport(oneShotEdit, oneShot, 0, null, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { Random: true, Alternatives: [{ Share: 50 }, { Import: "sound/instant_edit/new.scd", Share: 50 }] } },
            "PlaceImportOneShotTurnsRandom: a sound added to a one-shot makes a 50/50 random set");
        check(TimelineWindowViews.PlaceImport(oneShotEdit, oneShot, 0, oneShotEdit.Alternatives[0].Id, "sound/instant_edit/new.scd", 1, "new.wav") is
              { Error: null, Placed: { Random: false, Alternatives: [{ Import: "sound/instant_edit/new.scd" }] } },
            "PlaceImportOneShotTurnsRandom: a one-shot's sound replaced stays a one-shot");
    }

    private static void FramesAndNames(Action<bool, string> check)
    {
        check(TimelineWindowViews.Frames(1.5f) == 45 && TimelineWindowViews.Frames(1 / 60f) == 1 && TimelineWindowViews.Frames(float.NaN) == 0,
            "Seconds become whole frames, rounded half away from zero");
        check(TimelineWindowViews.SoundFrames(1.01f) == 31 && TimelineWindowViews.SoundFrames(null) == 0 &&
              TimelineWindowViews.SoundFrames(-1) == 0 && TimelineWindowViews.SoundFrames(float.PositiveInfinity) == 0 &&
              TimelineWindowViews.SoundFrames(10000) == TimelineDocument.MaxFrames,
            "A sound takes its length in frames rounded up, nothing when unknown, at most the TMB range");
    }
}
