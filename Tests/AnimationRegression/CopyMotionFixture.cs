using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The copy motion layer: the chosen bones play another clip's motion over the open clip, in place of their own, a whole
/// number of times, a clip-long part of a long donor or a frame range fitted once over the clip, each pass closed onto its start.
/// </summary>
internal static class CopyMotionFixture
{
    private const string Root = "n_root", Body = "n_hara", Hips = "j_kosi", Back = "j_sebo_b", Chest = "j_sebo_c", Arm = "j_ude_a_r", Hand = "j_te_r",
        Skirt = "j_sk_f_a_l";
    private const float Tolerance = .02f;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Read(check, reject);
        Replace(check);
        Repeats(check);
        Part(check);
        Ranges(check);
        Parts(check);
        Bones(check);
        Hemisphere(check);
        Validate(check, reject);
        Evaluator(check, reject);
        Edits(check);
        Journal(check);
        Donor(check, reject);
        Views(check);
    }

    private static void Views(Action<bool, string> check)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", "c0801");
        var layer = Layer(copy, 120);
        var long_ = copy with { Duration = 61 };
        check(CopyMotionViews.Plays(copy, layer, 120) == "Plays 2 times over the clip." && CopyMotionViews.Plays(copy, Layer(copy, 60), 60) == "Plays once over the clip." &&
              CopyMotionViews.Plays(long_, Layer(long_, 96), 0) == "Plays frames 0-96 of 0-1830, looped back to the start." &&
              CopyMotionViews.Plays(long_ with { From = 100, To = 400 }, Layer(long_, 96), 0) == "Plays frames 100-196 of 100-400, looped back to the start." &&
              CopyMotionViews.Plays(copy with { From = 10, To = 40 }, layer, 120) == "Plays frames 10-40 4 times over the clip.",
            "the panel says how the donor fits the clip");
        check(CopyMotionViews.Plays(long_ with { From = 100, To = 292, Fit = true }, Layer(long_, 96), 0) == "Plays frames 100-292 once over the clip, at 2x speed." &&
              CopyMotionViews.Plays(copy with { Fit = true }, layer, 120) == "Plays once over the clip, at 0.5x speed." &&
              CopyMotionViews.Plays(copy with { Fit = true }, Layer(copy, 60), 60) == "Plays once over the clip.",
            "a fitted range says how fast it plays");
        var picked = copy with { From = 10, To = 40, Fit = true };
        check(CopyMotionViews.Reread(picked, copy) is { From: 10, To: 40, Fit: true } &&
              CopyMotionViews.Reread(long_ with { From = 100, To = 400 }, copy) is { From: 59, To: 0, Fit: false } &&
              CopyMotionViews.Reread(null, copy) is { From: 0, To: 0, Fit: false },
            "a new donor keeps the frame range where it fits, and Fit");
        check(CopyMotionViews.Chips.Select(chip => chip.Name).SequenceEqual(["Right arm", "Left arm", "Right fingers", "Left fingers", "Spine", "Neck and head",
                  "Right leg", "Left leg", "Tail"]),
            "the chips are the body parts, arms first");
        var arm = CopyMotionViews.Chips[0];
        var on = layer with { Bones = CopyMotionViews.Toggle(layer, copy, arm, Rig()) };
        var off = on with { Bones = CopyMotionViews.Toggle(on, copy, arm, Rig()) };
        check(on.Bones.Contains(Arm) && on.Bones.All(arm.Contains) && CopyMotionViews.ChipOn(on, copy, arm, Rig()) && !CopyMotionViews.ChipOn(layer, copy, arm, Rig()) &&
              off.Bones.IsEmpty && !CopyMotionViews.ChipOn(off, copy, arm, Rig()),
            "a chip picks the part's bones the donor has, and picks them off again");
        check(CopyMotionViews.Missing(layer with { Bones = [Arm, "n_sippo_a"] }, copy).SequenceEqual(["Idle pose 1 doesn't move the tail. It keeps its own motion."]),
            "a picked part the donor doesn't move says it keeps its own motion");
        check(CopyMotionViews.BodyNote(copy, "c0101", PoseComponents.Rotation) == null && CopyMotionViews.BodyNote(copy, "c0801", PoseComponents.All) == null &&
              CopyMotionViews.BodyNote(copy, "c0101", PoseComponents.Rotation | PoseComponents.Position) == "Made for another body. Move changes limb lengths.",
            "moving bones copied from another body says it changes the limb lengths");
        check(!CopyMotionViews.Offered(new AnimationLibraryItem(AnimationLibraryGroup.Emotes, 1, "Smile", "", "emote/smile", Face: true)) &&
              !CopyMotionViews.Offered(new AnimationLibraryItem(AnimationLibraryGroup.Movement, 2, "Run", "", "move/run")) &&
              !CopyMotionViews.Offered(new AnimationLibraryItem(AnimationLibraryGroup.Expressions, 3, "Grin", "", "facial/grin")) &&
              CopyMotionViews.Offered(new AnimationLibraryItem(AnimationLibraryGroup.Dances, 4, "Dance", "", "emote/dance01")),
            "the picker lists body animations only");
    }

    private static void Donor(Action<bool, string> check, Action<Action, string> reject)
    {
        check(AnimationEditService.DonorPapPath("normal/idle", "c0801", p => p) == "chara/human/c0801/animation/a0001/bt_common/resident/idle.pap" &&
              AnimationEditService.DonorPapPath("emote/pose01_loop", "c0801", p => p.Replace("c0801", "c0101")) ==
              "chara/human/c0101/animation/a0001/bt_common/emote/pose01_loop.pap",
            "a loader item's key reads the body PAP the race loads for it, the standing idle from resident/idle");
        reject(() => AnimationEditService.DonorPapPath("../x", "c0801", p => p), "a key that leaves the game's folders is refused");
        check(AnimationEditService.DonorMotionName(Tmb("cfxl_lips", "cbem_wave")) == "cbem_wave" &&
              AnimationEditService.DonorMotionName(Tmb("cfxl_lips")) == null && AnimationEditService.DonorMotionName([1, 2, 3]) == null,
            "the timeline names the body motion to copy, past its face and lip motions; a timeline that can't be read names none");
    }

    /// <summary>
    /// A TMLB of a header (TMDH), an empty actor list (TMAL) and C009 motion entries naming <paramref name="motions"/>, in the
    /// game's layout: items, then their strings.
    /// </summary>
    internal static byte[] Tmb(params string[] motions)
    {
        var size = TmbFile.FixedSize("C009") ?? 24;
        const int head = 12 + 0x10 + 0x10;
        var items = new byte[head + motions.Length * size];
        "TMLB"u8.CopyTo(items); BitConverter.GetBytes(motions.Length + 2).CopyTo(items, 8);
        "TMDH"u8.CopyTo(items.AsSpan(12)); BitConverter.GetBytes(0x10).CopyTo(items, 16);
        "TMAL"u8.CopyTo(items.AsSpan(28)); BitConverter.GetBytes(0x10).CopyTo(items, 32);
        var strings = new List<byte>();
        for (var i = 0; i < motions.Length; i++)
        {
            var at = head + i * size;
            "C009"u8.CopyTo(items.AsSpan(at)); BitConverter.GetBytes(size).CopyTo(items, at + 4); BitConverter.GetBytes((short)(i + 2)).CopyTo(items, at + 8);
            // Pointers count from the entry's start + 8.
            BitConverter.GetBytes(items.Length + strings.Count - (at + 8)).CopyTo(items, at + 20);
            strings.AddRange(System.Text.Encoding.UTF8.GetBytes(motions[i])); strings.Add(0);
        }
        var bytes = items.Concat(strings).ToArray();
        BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 4);
        return bytes;
    }

    private static void Evaluator(Action<bool, string> check, Action<Action, string> reject)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", null);
        var layer = Layer(copy, 120) with { Bones = [Arm] };
        MotionEvaluator.Validate(layer);
        reject(() => MotionEvaluator.Validate(layer with { Kind = MotionLayerKind.Offset }), "only a copy motion layer holds copied motion");
        reject(() => MotionEvaluator.Validate(layer with { Keys = [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty)] }), "a copy motion layer has no keys");
        reject(() => MotionEvaluator.Validate(layer with { Amount = 1.5f }), "a copy motion layer blends at most fully");
        reject(() => MotionEvaluator.Validate(layer with { Copy = copy with { From = -1 } }), "copied motion that can't be read refuses its layer");
        MotionEvaluator.Validate(layer with { Copy = null });
        check(!MotionEvaluator.Active(layer with { Copy = null }) && !MotionEvaluator.Active(layer with { Components = PoseComponents.None }) &&
              !MotionEvaluator.Active(layer with { Amount = 0 }) && MotionEvaluator.Active(layer),
            "a copy motion layer does nothing until its motion is read, or with nothing ticked");

        var target = Target();
        var baked = target.Clone();
        MotionEvaluator.Apply(baked, [layer]);
        check(Degrees(baked.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance && Degrees(baked.Get(15, I(Back)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance &&
              Degrees(baked.Get(120, I(Arm)).Rotation, baked.Get(0, I(Arm)).Rotation) < Tolerance,
            "the save plays the copied arm over the loop and leaves the back alone");
        var at = MotionEvaluator.ApplyAt(target.Skeleton, target.Pose(15), [layer], 15, 120, 120);
        check(Degrees(at[I(Arm)].Rotation, baked.Get(15, I(Arm)).Rotation) < Tolerance, "the Bones window and Live see the copied arm as the save bakes it");

        // A tail picked on a donor of another race, which this skeleton lacks.
        var lacking = target.Clone();
        var missing = layer with { Bones = [Arm, "n_sippo_a"] };
        MotionEvaluator.Apply(lacking, [missing]);
        var lackingAt = MotionEvaluator.ApplyAt(target.Skeleton, target.Pose(15), [missing], 15, 120, 120);
        check(Degrees(lacking.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance && Degrees(lackingAt[I(Arm)].Rotation, Q(Vector3.UnitX, 30)) < Tolerance,
            "a picked bone the skeleton is missing is skipped in the save and in Live");
    }

    private static void Edits(Action<bool, string> check)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", null);
        var layer = Layer(copy, 120) with { Bones = [Arm] };
        check(MotionEdits.KindName(MotionLayerKind.CopyMotion) == "Copy motion", "the layer is called Copy motion");
        var added = MotionEdits.Add(new TimelineDocument(120, 120, null, [], 1), MotionLayerKind.CopyMotion, 0, 120, out var addedKey, out _);
        check(MotionEdits.Find(added, addedKey) is { Name: "Copy motion 1", Amount: 1, Components: PoseComponents.Rotation, Copy: null, Start: 0, End: 120 },
            "a copy motion layer starts turning only, at full blend, with no motion read yet");
        var doc = new TimelineDocument(120, 120, null, [], 1) with { Motion = [layer] };
        check(MotionEdits.SetKey(doc, layer.Key, 10, Arm, T(Vector3.Zero)) == doc, "a copy motion layer takes no keys");
        var rebuilt = copy with { Rotations = copy.Rotations.ToImmutableDictionary(pair => pair.Key, pair => ImmutableArray.Create(pair.Value.ToArray()), StringComparer.Ordinal) };
        check(MotionEdits.Same(layer, layer with { Copy = rebuilt }) && !MotionEdits.Same(layer, layer with { Copy = copy with { From = 10 } }) &&
              !MotionEdits.Same(layer, layer with { Copy = copy with { To = 30 } }) && !MotionEdits.Same(layer, layer with { Copy = copy with { Fit = true } }) &&
              !MotionEdits.Same(layer, layer with { Copy = null }),
            "copied motion compares by what it holds");
        var moved = MotionEdits.LayerMoved(Rig(), [0], [layer]);
        check(moved.Contains(Arm) && !moved.Contains(Back) && MotionEdits.Moving([], Rig(), [0], doc).Contains(Arm),
            "the copied arm counts as moved, so the Kept page ticks it again");
        check(PoseEdits.Changes(layer, Arm) && !PoseEdits.Changes(layer, Back), "the Bones window marks the copied bones");
        check(!TimelineFace.Allows(MotionLayerKind.CopyMotion, null), "a face takes no copy motion layer");
    }

    /// <summary>Edit again reads layers back from the journal: the copied motion must come back as saved, From frame too.</summary>
    private static void Journal(Action<bool, string> check)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", "c0801") with { From = 5, To = 40, Fit = true };
        var layer = Layer(copy, 120) with { Bones = [Arm] };
        var temp = Path.Combine(Path.GetTempPath(), "ie-copy-motion-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/stretch.pap", "stretch.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "stretch", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Stretch", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion;
            MotionEvaluator.Validate(loaded);
            check(loaded is [{ Kind: MotionLayerKind.CopyMotion, Copy: { From: 5, To: 40, Fit: true, Race: "c0801" } }] && loaded[0].Copy!.Rotations.ContainsKey(Arm),
                "a journal keeps a copy motion layer's copied motion, frame range and Fit");
            check(loaded[0].Copy!.Rotations.Keys.SequenceEqual([Arm]) && copy.Rotations.ContainsKey(Back),
                "a journal keeps only the bones the layer copies");
            var saved = Target().Clone();
            var played = Target().Clone();
            MotionEvaluator.Apply(saved, loaded);
            MotionEvaluator.Apply(played, [layer]);
            check(Enumerable.Range(0, 121).All(f => Degrees(saved.Get(f, I(Arm)).Rotation, played.Get(f, I(Arm)).Rotation) < Tolerance),
                "the kept bones play as the saved layer did");
            var every = AnimationCommitService.RecoveryRequest(request with { Timeline = request.Timeline! with { Motion = [layer with { Bones = [] }] } }).Timeline!.Motion[0].Copy!;
            check(every.Rotations.ContainsKey(Arm) && every.Rotations.ContainsKey(Back) && !every.Rotations.ContainsKey(Root),
                "a layer copying every bone keeps them all but the roots");
        }
        finally { Directory.Delete(temp, true); }

        // The longest donor on every body bone a vanilla body copies: its record must still load after a restart.
        var bones = Enumerable.Range(0, 60).Select(i => $"j_test_{i}").ToArray();
        var random = new Random(7);
        var big = new MotionCopy("Dance", "emote/dance01", null, MotionCopies.MaxSamples / TimelineDocument.Fps, MotionCopies.MaxSamples, 0,
            bones.ToImmutableDictionary(b => b, _ => ImmutableArray.CreateRange(Enumerable.Range(0, MotionCopies.MaxSamples * 4).Select(_ => (float)(random.NextDouble() * 2 - 1))),
                StringComparer.Ordinal),
            ImmutableDictionary<string, ImmutableArray<float>>.Empty, ImmutableDictionary<string, ImmutableArray<float>>.Empty);
        var bigTemp = Path.Combine(Path.GetTempPath(), "ie-copy-motion-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bigTemp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/stretch.pap", "stretch.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "stretch", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Stretch", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(false, 0, null, [Layer(big, 120)]));
            new AnimationJournalStore(bigTemp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            check(new AnimationJournalStore(bigTemp).Load() is [{ Request.Timeline.Motion: [{ Copy.Rotations.Count: 60 }] }],
                "a record holding the longest copy of every body bone loads again");
        }
        finally { Directory.Delete(bigTemp, true); }
    }

    // A 60-frame donor whose arm swings 30 degrees either way about X while the back holds 10 degrees and the skirt swings.
    private static MotionClip Swing() => Clip(Rig(), 61, 60, f => Pose(arm: Q(Vector3.UnitX, 30 * Wave(f, 60)), back: Q(Vector3.UnitX, 10),
        skirt: Q(Vector3.UnitX, 10 * Wave(f, 60))));

    // The open clip: a 120-frame loop whose arm holds 70 degrees about Z and whose back leans 30 degrees.
    private static MotionClip Target(int frames = 120, bool loops = true) =>
        Clip(Rig(), frames + 1, frames, _ => Pose(arm: Q(Vector3.UnitZ, 70), back: Q(Vector3.UnitX, 30)), loops);

    private static void Read(Action<bool, string> check, Action<Action, string> reject)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", "c0801");
        check(copy.Rotations[Arm].Length == 61 * 4 && copy.Rotations[Back].Length == 4 && !copy.Rotations.ContainsKey(Skirt) &&
              copy.Positions.IsEmpty && copy.Scales.IsEmpty && copy.Samples == 61 && Math.Abs(copy.Duration - 2) < 1e-6f &&
              copy.Donor == "Idle pose 1" && copy.Key == "emote/pose01_loop" && copy.Race == "c0801" && copy.From == 0,
            "copying keeps every body bone's turns, a still bone as one sample, and leaves physics bones and still positions out");
        var hairOnly = new SkeletonDescription("hair", "hair", [new("j_kami_a", -1, 0, T(Vector3.Zero))], [], [], []);
        reject(() => MotionCopies.Read(Clip(hairOnly, 2, 1, _ => [T(Vector3.Zero)]), "Hair", "hair", null),
            "a clip with no body bones has nothing to copy");
        check(MotionCopies.Stored(Arm) && MotionCopies.Stored(Hips) && MotionCopies.Stored(Body) && MotionCopies.Stored(Root) &&
              MotionCopies.Stored("n_sippo_a") && MotionCopies.Stored("j_oya_a_l") && !MotionCopies.Stored(Skirt) && !MotionCopies.Stored("j_kami_a"),
            "the stored bones are the body parts the chips offer and the roots");
    }

    private static void Replace(Action<bool, string> check)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", "c0801");
        var target = Target();
        var played = Applied(target, Layer(copy, 120) with { Bones = [Arm] }, 120);
        check(Degrees(played.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance &&
              Degrees(played.Get(15, I(Back)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance,
            "the picked arm plays the donor's arm in place of its own; the back stays the clip's");
        var half = Applied(target, Layer(copy, 120) with { Bones = [Arm], Amount = .5f }, 120);
        check(Degrees(half.Get(15, I(Arm)).Rotation, Quaternion.Slerp(Q(Vector3.UnitZ, 70), Q(Vector3.UnitX, 30), .5f)) < .05f,
            "at 50% the arm lands halfway between the clip's and the donor's");
    }

    private static void Repeats(Action<bool, string> check)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", "c0801");
        var layer = Layer(copy, 120) with { Bones = [Arm] };
        var played = Applied(Target(), layer, 120);
        check(MotionCopies.Times(copy, layer, 120) == 2 && !MotionCopies.Part(copy, layer, 120) &&
              Degrees(played.Get(75, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance &&
              Degrees(played.Get(120, I(Arm)).Rotation, played.Get(0, I(Arm)).Rotation) < Tolerance,
            "a shorter donor plays a whole number of times, so the loop starts over on the donor's first frame");

        // A donor that ends 4 degrees from where it starts: each pass is closed onto its start.
        var open = MotionCopies.Read(Clip(Rig(), 61, 60, f => Pose(arm: Q(Vector3.UnitX, 4 * MathF.Sin(f / 60 * 1.5f * MathF.PI)))), "Open", "open", null);
        var closed = Applied(Target(), Layer(open, 120) with { Bones = [Arm] }, 120);
        var first = closed.Get(0, I(Arm)).Rotation;
        check(Degrees(closed.Get(59, I(Arm)).Rotation, first) < .2f && Degrees(closed.Get(60, I(Arm)).Rotation, first) < Tolerance &&
              Degrees(closed.Get(119, I(Arm)).Rotation, first) < .2f && Degrees(closed.Get(120, I(Arm)).Rotation, first) < Tolerance &&
              Degrees(closed.Get(30, I(Arm)).Rotation, first) > 1,
            "a donor that doesn't end where it began still starts over without a jump");

        // A layer from 30 to 90 on the loop: its timing follows its own span, and the clip outside it is the clip's.
        var span = Applied(Target(), Layer(copy, 90) with { Start = 30, Bones = [Arm] }, 120);
        check(Degrees(span.Get(45, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance && Degrees(span.Get(10, I(Arm)).Rotation, Q(Vector3.UnitZ, 70)) < Tolerance,
            "a layer shorter than the loop times the donor over its own span");
    }

    private static void Part(Action<bool, string> check)
    {
        // A 600-frame donor whose arm swings 30 degrees once every 120 frames.
        var long_ = MotionCopies.Read(Clip(Rig(), 601, 600, f => Pose(arm: Q(Vector3.UnitX, 30 * Wave(f, 120)))), "Dance 3", "emote/dance03", null);
        var layer = Layer(long_ with { From = 100 }, 120) with { Bones = [Arm] };
        var played = Applied(Target(), layer, 120);
        check(MotionCopies.Part(long_, layer, 120) && MotionCopies.Times(long_, layer, 120) == 1 &&
              Degrees(played.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30 * Wave(115, 120))) < .05f &&
              Degrees(played.Get(120, I(Arm)).Rotation, played.Get(0, I(Arm)).Rotation) < Tolerance,
            "a longer donor plays a clip-long part at its own pace from its From frame, closed onto its start");
        var ranged = Layer(long_ with { From = 100, To = 400 }, 120) with { Bones = [Arm] };
        var part = Applied(Target(), ranged, 120);
        check(MotionCopies.Part(ranged.Copy!, ranged, 120) && MotionCopies.PlayedFrames(ranged.Copy!, ranged, 120) == (100, 220) &&
              Degrees(part.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30 * Wave(115, 120))) < .05f,
            "a range longer than the clip plays a clip-long part from its first frame");
    }

    private static void Ranges(Action<bool, string> check)
    {
        // The 600-frame donor swinging once every 120 frames, and the 60-frame swing.
        var long_ = MotionCopies.Read(Clip(Rig(), 601, 600, f => Pose(arm: Q(Vector3.UnitX, 30 * Wave(f, 120)))), "Dance 3", "emote/dance03", null);
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", null);
        check(MotionCopies.Range(long_) == (0, 600) && MotionCopies.Range(long_ with { From = 100, To = 400 }) == (100, 400) &&
              MotionCopies.Range(long_ with { From = 2000 }) == (599, 600),
            "the range runs from From to To, or to the donor's end");

        // Frames 120 to 180 start and end level, so they repeat twice over the loop without a gap to close.
        var repeat = Layer(long_ with { From = 120, To = 180 }, 120) with { Bones = [Arm] };
        var repeated = Applied(Target(), repeat, 120);
        var at135 = Q(Vector3.UnitX, 30 * Wave(135, 120));
        check(MotionCopies.Times(repeat.Copy!, repeat, 120) == 2 && !MotionCopies.Part(repeat.Copy!, repeat, 120) &&
              Degrees(repeated.Get(15, I(Arm)).Rotation, at135) < .05f && Degrees(repeated.Get(75, I(Arm)).Rotation, at135) < .05f,
            "a range shorter than the clip repeats a whole number of times");

        var faster = Layer(long_ with { From = 100, To = 340, Fit = true }, 120) with { Bones = [Arm] };
        var fast = Applied(Target(), faster, 120);
        check(!MotionCopies.Part(faster.Copy!, faster, 120) && MotionCopies.Times(faster.Copy!, faster, 120) == 1 &&
              MathF.Abs(MotionCopies.Speed(faster.Copy!, faster, 120) - 2) < 1e-4f &&
              Degrees(fast.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30 * Wave(130, 120))) < .05f &&
              Degrees(fast.Get(120, I(Arm)).Rotation, fast.Get(0, I(Arm)).Rotation) < Tolerance,
            "Fit plays a longer range once over the loop, sped up, closed onto its start");

        var slower = Layer(copy with { Fit = true }, 120) with { Bones = [Arm] };
        var slow = Applied(Target(), slower, 120);
        check(MotionCopies.Times(slower.Copy!, slower, 120) == 1 && MathF.Abs(MotionCopies.Speed(slower.Copy!, slower, 120) - .5f) < 1e-4f &&
              Degrees(slow.Get(30, I(Arm)).Rotation, Q(Vector3.UnitX, 30 * Wave(15, 60))) < .05f &&
              Degrees(slow.Get(120, I(Arm)).Rotation, slow.Get(0, I(Arm)).Rotation) < Tolerance,
            "Fit plays a shorter donor once over the loop, slowed down");

        // A layer from 30 to 90: frames 100 to 220 fit its 60 frames.
        var span = Applied(Target(), Layer(long_ with { From = 100, To = 220, Fit = true }, 90) with { Start = 30, Bones = [Arm] }, 120);
        check(Degrees(span.Get(45, I(Arm)).Rotation, Q(Vector3.UnitX, 30 * Wave(130, 120))) < .05f &&
              Degrees(span.Get(10, I(Arm)).Rotation, Q(Vector3.UnitZ, 70)) < Tolerance,
            "Fit times the range over a layer shorter than the loop");

        // Frames 100 to 160 end 52 degrees from where they start; fitted, the pass still closes onto its start.
        var open = Applied(Target(), Layer(long_ with { From = 100, To = 160, Fit = true }, 120) with { Bones = [Arm] }, 120);
        check(Degrees(open.Get(120, I(Arm)).Rotation, open.Get(0, I(Arm)).Rotation) < Tolerance && Degrees(open.Get(119, I(Arm)).Rotation, open.Get(0, I(Arm)).Rotation) < 1.5f,
            "a fitted range that doesn't end where it began starts over without a jump");
    }

    private static void Parts(Action<bool, string> check)
    {
        // The donor's arm also slides 2 cm along X.
        var donor = Clip(Rig(), 61, 60, f => Pose(arm: Q(Vector3.UnitX, 30 * Wave(f, 60)), armSlide: new Vector3(.02f * Wave(f, 60), 0, 0)));
        var copy = MotionCopies.Read(donor, "Slide", "slide", null);
        var turns = Applied(Target(), Layer(copy, 120) with { Bones = [Arm] }, 120);
        var moves = Applied(Target(), Layer(copy, 120) with { Bones = [Arm], Components = PoseComponents.Rotation | PoseComponents.Position }, 120);
        var rest = Rig().Bones[I(Arm)].Reference.Position;
        check(copy.Positions.ContainsKey(Arm) && Vector3.Distance(turns.Get(15, I(Arm)).Position, rest) < 1e-5f &&
              Vector3.Distance(moves.Get(15, I(Arm)).Position, rest + new Vector3(.02f, 0, 0)) < 1e-5f,
            "turn only keeps the clip's bone lengths; Move copies the donor's places too");
    }

    private static void Bones(Action<bool, string> check)
    {
        // The donor's body slides 1 cm and its arm swings.
        var donor = Clip(Rig(), 61, 60, f => Pose(arm: Q(Vector3.UnitX, 30 * Wave(f, 60)), back: Q(Vector3.UnitX, 10), slide: new Vector3(.01f * Wave(f, 60), 0, 0)));
        var copy = MotionCopies.Read(donor, "Slide", "slide", null);
        var both = PoseComponents.Rotation | PoseComponents.Position;
        var every = Applied(Target(), Layer(copy, 120) with { Components = both }, 120);
        check(Degrees(every.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance && Degrees(every.Get(15, I(Back)).Rotation, Q(Vector3.UnitX, 10)) < Tolerance &&
              Vector3.Distance(every.Get(15, I(Body)).Position, Vector3.UnitY) < 1e-5f &&
              !MotionCopies.Moved(Layer(copy, 120)).Contains(Body) && MotionCopies.Moved(Layer(copy, 120)).Contains(Arm),
            "with no bones picked every body bone copies, but not the roots");
        var hara = Applied(Target(), Layer(copy, 120) with { Components = both, Bones = [Body] }, 120);
        check(Vector3.Distance(hara.Get(15, I(Body)).Position, Vector3.UnitY + new Vector3(.01f, 0, 0)) < 1e-5f,
            "a root picked by hand copies");
        var lacking = Applied(Target(), Layer(copy, 120) with { Bones = [Arm, "j_ex_extra"] }, 120);
        check(Degrees(lacking.Get(15, I(Arm)).Rotation, Q(Vector3.UnitX, 30)) < Tolerance, "a picked bone the skeleton is missing is skipped");
    }

    private static void Hemisphere(Action<bool, string> check)
    {
        // Each sample's turn is stored with the opposite sign of the one before: the same turns, the other way round.
        float Angle(float f) => 20 + 5 * Wave(f, 60);
        var donor = Clip(Rig(), 61, 60, f => Pose(arm: Q(Vector3.UnitX, Angle(f)) * (MathF.Round(f) % 2 == 1 ? -1f : 1f)));
        var copy = MotionCopies.Read(donor, "Flips", "flips", null);
        // Over 90 frames the 60-frame donor plays twice, so every frame falls between two samples.
        var played = Applied(Target(90, false), Layer(copy, 90) with { Bones = [Arm] });
        var worst = Enumerable.Range(0, 91).Max(i => Degrees(played.Get(i, I(Arm)).Rotation, Q(Vector3.UnitX, Angle(i % 45 / 45f * 60 + (i == 90 ? 60 : 0)))));
        check(worst < .1f, "a donor whose samples flip sign plays without turning the long way round");
    }

    private static void Validate(Action<bool, string> check, Action<Action, string> reject)
    {
        var copy = MotionCopies.Read(Swing(), "Idle pose 1", "emote/pose01_loop", null);
        MotionCopies.Validate(copy, "Copy motion 1");
        check(MotionCopies.Frames(copy) == 60 && MotionCopies.Moves(copy), "a read copy is valid, 60 frames long, and moves");
        reject(() => MotionCopies.Validate(copy with { Rotations = copy.Rotations.SetItem(Arm, [1, 0, 0]) }, "Copy"), "a track of the wrong length can't be read");
        reject(() => MotionCopies.Validate(copy with { Rotations = copy.Rotations.SetItem(Arm, [float.NaN, 0, 0, 1]) }, "Copy"), "a value that isn't a number can't be read");
        reject(() => MotionCopies.Validate(copy with { Samples = 1 }, "Copy"), "one sample isn't motion");
        reject(() => MotionCopies.Validate(copy with { From = -1 }, "Copy"), "From can't be before the donor");
        reject(() => MotionCopies.Validate(copy with { From = 61 }, "Copy"), "From can't be past the donor");
        MotionCopies.Validate(copy with { From = 10, To = 60, Fit = true }, "Copy");
        reject(() => MotionCopies.Validate(copy with { From = 10, To = 10 }, "Copy"), "To comes after From");
        reject(() => MotionCopies.Validate(copy with { To = 61 }, "Copy"), "To can't be past the donor");
        reject(() => MotionCopies.Validate(copy with { To = -1 }, "Copy"), "To can't be before the donor");

        // A record saved before the frame range existed has no To or Fit: it copies to the donor's end, unfitted.
        var options = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(copy with { From = 5, To = 40, Fit = true }, options))!.AsObject();
        json.Remove("To");
        json.Remove("Fit");
        var old = System.Text.Json.JsonSerializer.Deserialize<MotionCopy>(json.ToJsonString(), options)!;
        MotionCopies.Validate(old, "Copy");
        check(old is { From: 5, To: 0, Fit: false } && MotionCopies.Range(old) == (5, 60), "a record without a frame range copies to the donor's end, unfitted");
    }

    private static MotionLayer Layer(MotionCopy copy, int end) =>
        new("c1", MotionLayerKind.CopyMotion, "Copy motion 1", 0, end, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Smooth, Copy: copy);

    /// <summary>The layer played onto every sample, as the bake does (the evaluator's own wiring is checked elsewhere).</summary>
    private static MotionClip Applied(MotionClip source, MotionLayer layer, float loop = 0)
    {
        var clip = source.Clone();
        var index = MotionEvaluator.Index(clip.Skeleton);
        var pose = new MotionTransform[clip.Bones];
        for (var i = 0; i < clip.Samples; i++)
        {
            var frame = clip.Frame(i);
            var weight = MotionEvaluator.Weight(layer, frame);
            for (var b = 0; b < clip.Bones; b++)
                pose[b] = clip.Get(i, b);
            if (weight > 0)
                MotionCopies.Apply(pose, layer, index, null, frame, weight, loop);
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(i, b, pose[b]);
        }
        return clip;
    }

    // n_root, the body, the hips, the back up to the chest, a right arm down to the hand, and a skirt bone.
    private static SkeletonDescription Rig() => new("copy-rig", "copy-rig-fingerprint",
    [
        new(Root, -1, 0, T(Vector3.Zero)),
        new(Body, 0, 0, T(Vector3.UnitY)),
        new(Hips, 1, 0, T(Vector3.Zero)),
        new("j_sebo_a", 2, 0, T(new Vector3(0, .1f, 0))),
        new(Back, 3, 0, T(new Vector3(0, .1f, 0))),
        new(Chest, 4, 0, T(new Vector3(0, .1f, 0))),
        new(Arm, 5, 0, T(new Vector3(-.15f, .05f, 0))),
        new(Hand, 6, 0, T(new Vector3(-.3f, 0, 0))),
        new(Skirt, 2, 0, T(new Vector3(0, -.1f, .1f))),
    ], [], [], []);

    private static int I(string bone) => MotionEvaluator.Index(Rig())[bone];

    private static BoneTransform[] Pose(Quaternion? arm = null, Quaternion? back = null, Vector3 slide = default, Vector3 armSlide = default, Quaternion? skirt = null)
    {
        var pose = Rig().Bones.Select(bone => bone.Reference).ToArray();
        pose[I(Body)] = T(Vector3.UnitY + slide);
        pose[I(Arm)] = pose[I(Arm)] with { Position = pose[I(Arm)].Position + armSlide, Rotation = arm ?? Quaternion.Identity };
        pose[I(Back)] = pose[I(Back)] with { Rotation = back ?? Quaternion.Identity };
        pose[I(Skirt)] = pose[I(Skirt)] with { Rotation = skirt ?? Quaternion.Identity };
        return pose;
    }

    private static MotionClip Clip(SkeletonDescription rig, int samples, float frames, Func<float, BoneTransform[]> pose, bool loops = false)
    {
        var poses = Enumerable.Range(0, samples).Select(i => pose(frames * i / (samples - 1))).ToArray();
        var made = MotionClip.FromPoses(rig, frames / TimelineDocument.Fps, poses);
        var clip = new MotionClip(rig, made.Duration, made.Samples, null, 0) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    private static float Wave(float frame, float period) => MathF.Sin(frame / period * 2 * MathF.PI);

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static BoneTransform T(Vector3 position, Quaternion? rotation = null) => new(position, rotation ?? Quaternion.Identity, Vector3.One);
}
