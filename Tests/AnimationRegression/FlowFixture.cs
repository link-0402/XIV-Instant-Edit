using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.Timeline;

/// <summary>
/// The Flow ease: motion keeps its speed through a key, stops where it turns back, holds or ends, and closes smoothly round a loop;
/// every other ease gives what it gave. Then what keeps it, what refuses it in older builds, and choosing an ease for every picked key.
/// </summary>
internal static class FlowFixture
{
    private const string Root = "n_root", Arm = "j_ude_a_l", Hand = "j_te_l";
    // Either side of a key, close enough to read its speed.
    private const float Beside = .02f;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Through(check);
        Stops(check);
        Turning(check);
        Looping(check);
        LikeSmooth(check);
        Unchanged(check);
        Paths(check);
        Breakdowns(check);
        Kept(check);
        Versions(check, reject);
        Choosing(check);
        SelectAll(check);
    }

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * MathF.PI / 180);

    private static BoneTransform T(float x, float degrees = 0, float scale = 1) => new(new Vector3(x, -x, 0), Q(Vector3.UnitY, degrees), new Vector3(scale));

    private static MotionKey Key(int frame, BoneTransform value, MotionInterpolation? ease = null) => Key(frame, (Hand, value)) with { Ease = ease };

    private static MotionKey Key(int frame, params (string Bone, BoneTransform Value)[] bones) =>
        new(frame, bones.ToImmutableDictionary(b => b.Bone, b => b.Value, StringComparer.Ordinal));

    private static MotionLayer Layer(params MotionKey[] keys) =>
        new("m1", MotionLayerKind.Offset, "Offset 1", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Flow, [], [.. keys]);

    private static MotionLayer As(MotionLayer layer, MotionInterpolation ease) => layer with { Interpolation = ease };

    private static MotionTransform Value(MotionLayer layer, float frame, float loop = 0, string bone = Hand) => MotionEvaluator.KeyValue(layer, bone, frame, loop)!.Value;

    /// <summary>Moves along X, turns in degrees and scale changes a frame, from one frame to another.</summary>
    private static (float Move, Vector3 Turn, float Scale) Speed(MotionLayer layer, float from, float to, float loop = 0)
    {
        var (a, b) = (Value(layer, from, loop), Value(layer, to, loop));
        var by = 1 / (to - from);
        return ((b.Position.X - a.Position.X) * by,
            MotionCutter.Log(MotionEvaluator.Align(b.Rotation, a.Rotation) * Quaternion.Inverse(a.Rotation)) * (by * 180 / MathF.PI), (b.Scale.X - a.Scale.X) * by);
    }

    private static bool Near(float a, float b, float within = .03f) => MathF.Abs(a - b) <= within;

    private static bool Close(MotionTransform a, MotionTransform b, float within = 1e-5f) =>
        Vector3.Distance(a.Position, b.Position) <= within && Vector3.Distance(a.Scale, b.Scale) <= within && 1 - MathF.Abs(Quaternion.Dot(a.Rotation, b.Rotation)) <= 1e-6f;

    private static IEnumerable<float> Steps(float from, float to) => Enumerable.Range(0, (int)MathF.Round((to - from) * 10) + 1).Select(i => from + i / 10f);

    private static void Through(Action<bool, string> check)
    {
        var even = Layer(Key(0, T(0, 0, 1)), Key(10, T(10, 30, 2)), Key(20, T(20, 60, 3)));
        var (into, onward) = (Speed(even, 10 - Beside, 10), Speed(even, 10, 10 + Beside));
        check(Near(into.Move, 1) && Near(onward.Move, 1) && Near(into.Turn.Y, 3) && Near(onward.Turn.Y, 3) && Near(into.Scale, .1f) && Near(onward.Scale, .1f),
            "flow: three keys going one way keep moving, turning and scaling at the middle key");
        check(Near(Speed(As(even, MotionInterpolation.Smooth), 10 - Beside, 10).Move, 0), "flow: Smooth stops there");
        check(Near(Speed(even, 0, Beside).Move, 0) && Near(Speed(even, 20 - Beside, 20).Move, 0) && Value(even, -5) == Value(even, 0) && Value(even, 25) == Value(even, 20),
            "flow: it starts and ends still, as the value holds outside the first and last key");
        check(new[] { 0, 10, 20 }.All(frame => Close(Value(even, frame), Value(As(even, MotionInterpolation.Linear), frame))), "flow: every key keeps its value");

        // 10 a frame, then 1 a frame: the mean by the short stretch is 8.5, held to 3 times the slower.
        var uneven = Layer(Key(0, T(0, 0)), Key(4, T(40, 40)), Key(24, T(60, 60)));
        (into, onward) = (Speed(uneven, 4 - Beside, 4), Speed(uneven, 4, 4 + Beside));
        check(Near(into.Move, 3, .15f) && Near(onward.Move, 3, .15f) && Near(into.Turn.Y, 3, .15f) && Near(onward.Turn.Y, 3, .15f),
            $"flow: keys spaced unevenly pass at one speed, never over 3 times the slower side ({into.Move}, {onward.Move}, {into.Turn.Y}, {onward.Turn.Y})");
        // 2 a frame, then 1: the short stretch counts more.
        var weighted = Layer(Key(0, T(0)), Key(5, T(10)), Key(20, T(25)));
        check(Near(Speed(weighted, 5, 5 + Beside).Move, 1.75f), "flow: the nearer neighbour counts more");
        var values = Steps(0, 24).Select(frame => Value(uneven, frame).Position.X).ToArray();
        check(values.Zip(values.Skip(1)).All(pair => pair.Second >= pair.First - 1e-4f) && values[^1] <= 60.0001f, "flow: motion going one way never runs back or past a key");

        // The hand isn't in the key at 10, so its speed at 15 comes from 0 and 30.
        var missing = Layer(Key(0, (Hand, T(0)), (Arm, T(0))), Key(10, (Arm, T(9))), Key(15, (Hand, T(15)), (Arm, T(0))), Key(30, (Hand, T(30)), (Arm, T(0))));
        check(Steps(0, 30).All(frame => Close(Value(missing, frame), Value(missing with { Keys = missing.Keys.RemoveAt(1) }, frame))) &&
              Near(Speed(missing, 15 - Beside, 15).Move, 1), "flow: a key without the bone doesn't shape its way");
    }

    private static void Stops(Action<bool, string> check)
    {
        var back = Layer(Key(0, T(0, 0, 1)), Key(10, T(10, 30, 2)), Key(20, T(-5, -20, 1)));
        var (into, onward) = (Speed(back, 10 - Beside, 10), Speed(back, 10, 10 + Beside));
        check(Near(into.Move, 0) && Near(onward.Move, 0) && Near(into.Turn.Length(), 0, .05f) && Near(onward.Turn.Length(), 0, .05f) && Near(onward.Scale, 0),
            "flow: a key where the motion turns back has no speed");
        check(Steps(0, 20).All(frame => Value(back, frame) is var v && v.Position.X is >= -5.0001f and <= 10.0001f && v.Scale.X is >= .9999f and <= 2.0001f),
            "flow: and the motion never runs past it");
        var rest = Layer(Key(0, T(0)), Key(10, T(10)), Key(20, T(10)), Key(30, T(20)));
        check(Steps(10, 20).All(frame => Near(Value(rest, frame).Position.X, 10, 1e-5f)), "flow: between two equal keys it stays");
        // Channels stop on their own: X turns back at 10 while Y goes on.
        BoneTransform At(float x, float y) => new(new Vector3(x, y, 0), Quaternion.Identity, Vector3.One);
        var apart = Layer(Key(0, At(0, 0)), Key(10, At(10, 10)), Key(20, At(0, 20)));
        var step = (Value(apart, 10 + Beside).Position - Value(apart, 10).Position) / Beside;
        check(Near(step.X, 0) && Near(step.Y, 1), "flow: one channel turning back doesn't stop the others");

        var held = Layer(Key(0, T(0)), Key(10, T(10), MotionInterpolation.Step), Key(20, T(20)), Key(30, T(30)));
        var smooth = As(held, MotionInterpolation.Smooth);
        check(Steps(0, 10).All(frame => Value(held, frame) == Value(smooth, frame)) && Value(held, 19).Position.X == 10 && Near(Speed(held, 20, 20 + Beside).Move, 0),
            "flow: it stops into a hold and starts still after one");
        // Another ease on the far side only gives its keys.
        var mixed = held with { Keys = held.Keys.SetItem(1, Key(10, T(10), MotionInterpolation.EaseIn)) };
        check(Near(Speed(mixed, 10 - Beside, 10).Move, 1) && Steps(10, 20).All(frame => Value(mixed, frame) == Value(As(mixed, MotionInterpolation.Linear), frame)),
            "flow: a neighbour with another ease leaves the flowing side as it is, and goes its own way");
    }

    private static void Turning(Action<bool, string> check)
    {
        BoneTransform Turned(Quaternion turn) => new(Vector3.Zero, turn, Vector3.One);
        // Every turn about another axis, up to nearly a half turn.
        var first = Q(new Vector3(1, .2f, 0), 40);
        var second = Q(new Vector3(.8f, .7f, .1f), 170) * first;
        var third = Q(new Vector3(.3f, 1, -.4f), 80) * second;
        // Stored on the other hemisphere: the same turn.
        var layer = Layer(Key(0, Turned(Quaternion.Identity)), Key(8, Turned(first)), Key(20, Turned(-second)), Key(30, Turned(third)));
        var smooth = true;
        foreach (var at in new[] { 8, 20 })
        {
            var (into, onward) = (Speed(layer, at - Beside, at).Turn, Speed(layer, at, at + Beside).Turn);
            smooth &= Vector3.Distance(into, onward) < .25f && into.Length() > 2;
        }
        check(smooth, "flow: turns about different axes pass their keys at one speed, both sides, up to nearly a half turn");
        check(Steps(0, 30).All(frame => Value(layer, frame).Rotation is var q && Near(q.Length(), 1, 1e-5f)), "flow: every turn is finite and normalised");
        var half = Layer(Key(0, Turned(Quaternion.Identity)), Key(10, Turned(Q(Vector3.UnitX, 180))), Key(20, Turned(Q(Vector3.UnitX, 180))), Key(30, Turned(Quaternion.Identity)));
        check(Steps(0, 30).All(frame => Near(Value(half, frame, 30).Rotation.Length(), 1, 1e-5f)), "flow: half turns and repeated keys stay finite");
        var tiny = Layer(Key(0, T(0, 0, MotionEvaluator.MinScale)), Key(10, T(0, 0, 50)), Key(20, T(0, 0, MotionEvaluator.MaxScale)));
        check(Steps(0, 20).All(frame => Value(tiny, frame).Scale.X is >= MotionEvaluator.MinScale and <= MotionEvaluator.MaxScale), "flow: a scale stays within what a key holds");
    }

    private static void Looping(Action<bool, string> check)
    {
        BoneTransform Round(float frame) => new(new Vector3(MathF.Sin(frame * MathF.PI / 15), 0, 0), Q(Vector3.UnitZ, 40 * MathF.Sin(frame * MathF.PI / 15)), Vector3.One);
        // The seam falls inside the way from 25 round to 5, where the motion goes up.
        var layer = Layer(Key(4, Round(4)), Key(13, Round(13)), Key(17, Round(17)), Key(26, Round(26)));
        check(Close(Value(layer, 30, 30), Value(layer, 0, 30)) &&
              Vector3.Distance(Speed(layer, 30 - Beside, 30, 30).Turn, Speed(layer, 0, Beside, 30).Turn) < .05f && Speed(layer, 0, Beside, 30).Move > .1f,
            "flow: on a loop the motion crosses the seam without a jump in place or speed");
        var three = Layer(Key(5, T(0, 0)), Key(15, T(10, 60)), Key(25, T(5, 20)));
        check(Near(Speed(three, 25 - Beside, 25, 30).Move, -.5f) && Near(Speed(three, 25, 25 + Beside, 30).Move, -.5f) &&
              Near(Speed(three, 25 - Beside, 25).Move, 0), "flow: round a loop the last key passes on to the first; on a clip that plays once it stops there");
        // Keys on both ends: one moment of the loop.
        var ends = Layer(Key(0, T(0, 0)), Key(10, T(10, 30)), Key(20, T(-10, -30)), Key(30, T(0, 0)));
        check(Near(Speed(ends, 30 - Beside, 30, 30).Move, 1) && Near(Speed(ends, 0, Beside, 30).Move, 1) && Near(Speed(ends, 0, Beside).Move, 0) &&
              Near(Speed(ends, 30 - Beside, 30, 30).Turn.Y, 3) && Near(Speed(ends, 0, Beside, 30).Turn.Y, 3),
            "flow: keys on both ends of a loop pass through its seam, and stop on a clip that plays once");
        check(Near(Speed(ends, 0, Beside, 29.96f).Move, 1) && Near(Speed(ends, 0, Beside, 30.04f).Move, 1), "flow: so they do on a loop a little off a whole frame");
        var held = ends with { Keys = ends.Keys.SetItem(2, Key(20, T(-10, -30), MotionInterpolation.Step)) };
        check(Near(Speed(held, 0, Beside, 30).Move, 0), "flow: a hold into the seam starts the loop still");
        // A loop made shorter leaves its last key past the end.
        var past = Layer(Key(10, T(0, 0)), Key(20, T(10, 60)), Key(35, T(5, 20)));
        check(Steps(0, 5).All(frame => Close(Value(past, frame, 30), Value(past, 35))) && Steps(0, 30).All(frame => Value(past, frame, 30).Position.X is >= -.0001f and <= 10.0001f),
            "flow: a last key past the loop's end holds at its start and never throws the motion past the keys");
        var timed = ends with { Timing = new MotionKeyTiming() };
        check(Steps(0, 30).All(frame => Value(timed, frame, 30) == Value(timed, frame)) && !Close(Value(ends, 5, 30), Value(ends, 5), 1e-3f),
            "flow: the Motion keys layer stops at both ends of a loop in the panels, as it is baked");
        var part = ends with { Start = 2 };
        check(Near(Speed(part, 0, Beside, 30).Move, 0), "flow: a layer over part of a loop starts and ends still");
    }

    private static void LikeSmooth(Action<bool, string> check)
    {
        var two = Layer(Key(3, new BoneTransform(new Vector3(1, 2, 3), Q(new Vector3(1, 2, 3), 20), new Vector3(1, 2, .5f))),
            Key(17, new BoneTransform(new Vector3(-4, 0, 9), Q(new Vector3(-1, 1, 0), 150), new Vector3(.2f, 2, 3))));
        var smooth = As(two, MotionInterpolation.Smooth);
        check(Steps(-1, 31).All(frame => Value(two, frame) == Value(smooth, frame) && Value(two, frame, 30) == Value(smooth, frame, 30)),
            "flow: two keys are exactly Smooth, once and round a loop");
        var back = Layer(Key(0, T(0, 0, 1)), Key(10, T(10, 40, 2)), Key(20, T(0, 0, 1)));
        check(Steps(0, 20).All(frame => Value(back, frame) == Value(As(back, MotionInterpolation.Smooth), frame)), "flow: so is any stretch without speed at both its keys");
        check(MotionEvaluator.CurveOf(MotionInterpolation.Flow, null) == MotionCurve.Smooth && MotionEvaluator.CurveOf(two, two.Keys[0]) == MotionCurve.Smooth,
            "flow: asked for a plain curve it is Smooth's");
        check(MotionInterpolation.Flow == (MotionInterpolation)6 && (byte)MotionInterpolation.Custom == 5, "flow: saved as the number after the eases before it");
        MotionEvaluator.Validate(two);
        MotionEvaluator.Validate(As(two, MotionInterpolation.Linear) with { Keys = [two.Keys[0] with { Ease = MotionInterpolation.Flow }, two.Keys[1]] });
        check(MotionEdits.Add(new TimelineDocument(100, 100, null, [], 1), MotionLayerKind.Offset, 0, 100, out _, out _).Motion[0].Interpolation == MotionInterpolation.Smooth,
            "flow: a new layer still starts as Smooth");
    }

    /// <summary>What a stretch gave before Flow: the two keys' values along the first one's curve.</summary>
    private static void Unchanged(Action<bool, string> check)
    {
        var custom = new MotionCurve(.2f, -.3f, .6f, 1.4f);
        MotionKey[] keys = [Key(2, T(0, 0, 1)), Key(9, T(3, 50, 2)), Key(18, T(8, 100, 3)), Key(27, T(1, 20, .5f))];
        var same = true;
        foreach (var ease in new[] { MotionInterpolation.Linear, MotionInterpolation.Smooth, MotionInterpolation.EaseIn, MotionInterpolation.EaseOut, MotionInterpolation.Step, MotionInterpolation.Custom })
        {
            MotionKey[] own = [.. keys.Select(key => key with { Ease = ease, Curve = ease == MotionInterpolation.Custom ? custom : null })];
            // The same keys on a layer that flows elsewhere: at its last key, off the loop.
            foreach (var layer in new[] { As(Layer(own), MotionInterpolation.Linear), Layer(own) })
                foreach (var frame in Steps(2, 26.9f))
                {
                    var at = Array.FindLastIndex(own, key => key.Frame <= frame);
                    var (from, to) = (Read(own[at]), Read(own[at + 1]));
                    var curve = MotionEvaluator.CurveOf(ease, custom);
                    var expected = MotionEvaluator.Eased(from, to, curve?.Ease((frame - own[at].Frame) / (own[at + 1].Frame - own[at].Frame)) ?? 0);
                    same &= Value(layer, frame) == expected;
                }
        }
        check(same, "flow: every other ease gives the very values it gave");
        static MotionTransform Read(MotionKey key) => MotionTransform.From(key.Bones[Hand]) is var value ? value with { Rotation = Quaternion.Normalize(value.Rotation) } : default;
        check(MotionFlow.Frames(As(Layer(keys), MotionInterpolation.Smooth)) == null, "flow: a layer without it works out no speeds");
    }

    private static SkeletonDescription Rig() => new("flow-rig", "flow-rig-fingerprint",
        [new(Root, -1, 0, T(0)), new(Arm, 0, 0, T(1)), new(Hand, 1, 0, T(1))], [], [], []);

    private static MotionClip Clip(bool loops)
    {
        var made = MotionClip.FromPoses(Rig(), 1, [.. Enumerable.Range(0, 31).Select(_ => Rig().Bones.Select(bone => bone.Reference).ToArray())]);
        var clip = new MotionClip(Rig(), 1, 31) { Loops = loops };
        clip.CopyFrom(made);
        return clip;
    }

    /// <summary>The bake, the one-pose evaluation behind Live's gizmos, the panels and the curve view all go the same way.</summary>
    private static void Paths(Action<bool, string> check)
    {
        MotionKey[] keys = [Key(4, T(.1f, 10)), Key(12, T(.3f, 40)), Key(20, T(.4f, 70)), Key(27, T(.2f, 30))];
        foreach (var loops in new[] { false, true })
        {
            var loop = loops ? 30 : 0;
            var offset = Layer(keys);
            // A pose's key at 12 only turns the hand: its move goes by the others.
            var pose = offset with { Kind = MotionLayerKind.Pose, Keys = [.. keys.Select(key => key.Frame == 12 ? key : key with { Moved = [Hand] })] };
            foreach (var layer in new[] { offset, pose })
            {
                var clip = Clip(loops);
                var still = Clip(loops);
                MotionEvaluator.Apply(clip, [layer]);
                var name = $"{layer.Kind}{(loops ? " on a loop" : "")}";
                check(Enumerable.Range(0, 31).All(i => Close(clip.Get(i, 2), MotionEvaluator.ApplyAt(Rig(), still.Pose(i), [layer], i, loop, 30)[2])),
                    $"flow: the bake and one pose at a time agree ({name})");
                var turns = Enumerable.Range(0, 31).All(i =>
                    MathF.Abs(Quaternion.Dot(clip.Get(i, 2).Rotation, Quaternion.Normalize(still.Get(i, 2).Rotation * Value(layer, i, loop).Rotation))) > 1 - 1e-6f);
                check(turns, $"flow: the panels show the turns the bake applies ({name})");
                var curve = MotionCurves.OfKeys(layer, Hand, 0, 30, loop)!;
                check(Enumerable.Range(0, 31).All(i => Near(curve.Samples.Values[(int)CurveChannel.TurnY]![i], MotionAngles.ToEuler(Value(layer, i, loop).Rotation).Y, .01f)) &&
                      (layer.Kind != MotionLayerKind.Pose || Enumerable.Range(0, 31).All(i => Near(curve.Samples.Values[(int)CurveChannel.MoveX]![i], clip.Get(i, 2).Position.X * 100, .01f))),
                    $"flow: the curve view draws it ({name})");
            }
            var moving = pose with { Keys = pose.Keys.RemoveAt(1) };
            var (whole, without) = (Clip(loops), Clip(loops));
            MotionEvaluator.Apply(whole, [pose]);
            MotionEvaluator.Apply(without, [moving]);
            check(Enumerable.Range(0, 31).All(i => Vector3.Distance(whole.Get(i, 2).Position, without.Get(i, 2).Position) < 1e-6f),
                $"flow: a pose key that only turns the bone doesn't shape its move{(loops ? " on a loop" : "")}");
        }
        // A look's keyed spot is read as its panel reads it, by the same track the bake turns the head to.
        var look = Layer([.. keys.Select(key => new MotionKey(key.Frame, ImmutableDictionary<string, BoneTransform>.Empty.Add(MotionLooks.KeyBone, key.Bones[Hand])))]) with
        {
            Kind = MotionLayerKind.LookAt, Look = new MotionLook(),
        };
        check(MotionLooks.KeyedTarget(look, 12 + Beside) is { } ahead && MotionLooks.KeyedTarget(look, 12) is { } there && (ahead - there).X / Beside > .01f,
            "flow: a look's spot moves on through its keys");
    }

    private static void Breakdowns(Action<bool, string> check)
    {
        // At 12, between the keys at 8 and 20, the way without the key there still goes by the ones at 0 and 28.
        var layer = Layer(Key(0, T(0, 0)), Key(8, T(8, 20)), Key(12, T(1, 90)), Key(20, T(16, 60)), Key(28, T(30, 80)));
        var others = layer with { Keys = layer.Keys.RemoveAt(2) };
        check(Close(MotionBreakdown.Inter(MotionBreakdown.Span(layer, Hand, 12)!.Value, 12), Value(others, 12)) &&
              !Close(Value(others, 12), Value(As(others, MotionInterpolation.Smooth), 12), 1e-3f), "flow: a breakdown pulls toward the way the other keys flow");
        // Beside the seam of a loop: the first key passes on the speed of the way round.
        var looped = Layer(Key(0, T(0)), Key(5, T(3)), Key(10, T(10)), Key(20, T(-10)), Key(30, T(0)));
        var without = looped with { Keys = looped.Keys.RemoveAt(1) };
        var doc = Editor(looped).Document;
        float Relaxed(float loop) => PoseEdits.Breakdown(doc, "m1", 5, [Hand], BreakdownMode.Relax, 1, out _, loop).Motion[0].Keys.Single(key => key.Frame == 5).Bones[Hand].Position.X;
        check(Near(Relaxed(30), 6.25f, 1e-3f) && Near(Value(without, 5, 30).Position.X, 6.25f, 1e-3f) && Near(Relaxed(0), 5, 1e-3f),
            "flow: and on a loop toward the way they flow round it");
    }

    private static void Kept(Action<bool, string> check)
    {
        var layer = Layer(Key(0, T(0)), Key(10, T(10), MotionInterpolation.Flow), Key(20, T(20), MotionInterpolation.Linear));
        bool Still(MotionLayer made) => made.Interpolation == MotionInterpolation.Flow && made.Keys.Length == 3 &&
            made.Keys.Select(key => key.Ease).SequenceEqual([null, MotionInterpolation.Flow, MotionInterpolation.Linear]);
        check(Still(TimelineEdits.ScaledLayers([layer], 30, 60)[0]), "flow: a new length keeps it");
        check(Still(new MotionFlip(Rig()).Layer(layer)), "flow: a mirrored layer keeps it");
        check(Still(RaceCopies.LayersFor([layer], Rig()).Single()), "flow: a copy for another race keeps it");
        check(Still(TimelineEditor.PresetLayers([layer]).Single()), "flow: a layer preset takes it");
        check(!MotionEdits.Same(layer, As(layer, MotionInterpolation.Smooth)), "flow: it counts as a change from Smooth");
        var editor = Editor(layer);
        editor.SelectLayer("m1", 10);
        editor.Key(TimelineKey.Copy);
        editor.Playhead = 25;
        editor.Key(TimelineKey.Paste);
        check(editor.Document.Motion[0].Keys.Single(key => key.Frame == 25).Ease == MotionInterpolation.Flow, "flow: a pasted key keeps it");
    }

    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    private static void Versions(Action<bool, string> check, Action<Action, string> reject)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ie-flow-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var plain = As(Layer(Key(0, T(0)), Key(10, T(10))), MotionInterpolation.Smooth);
            var layered = As(plain, MotionInterpolation.Flow);
            var keyed = plain with { Keys = plain.Keys.SetItem(0, Key(0, T(0), MotionInterpolation.Flow)) };
            var source = BlenderMotionFixture.Source();
            var store = new AnimationJournalStore(folder);
            var repeats = new MotionCuts(100, [new(0, 100), new(0, 40)], [MotionJoin.ForCut]);
            int Written(AnimationTimelineEdit edit)
            {
                var capture = TimelineAutosaver.Snapshot(source, source.Document!, []).Capture;
                var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.InPlace, "", false, AnimationOperation.EditTimeline, Timeline: edit);
                store.Save(new AnimationEditJournal { Id = request.Id, Request = request, State = "Completed" });
                var loaded = new AnimationJournalStore(folder).Load().Single(journal => journal.Id == request.Id).Request.Timeline!;
                check(loaded.Motion.Select(layer => layer.Interpolation).SequenceEqual(edit.Motion.Select(layer => layer.Interpolation)), "flow: a record comes back with its eases");
                return JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "AnimationEdits", request.Id.ToString("N"), "journal.json")))!["Version"]!.GetValue<int>();
            }
            check(Written(new(false, 0, null, [plain])) == 3 && Written(new(false, 0, null, [plain], Cuts: repeats)) == 4, "flow: a saved edit without it keeps its record version");
            check(Written(new(false, 0, null, [layered])) == 5 && Written(new(false, 0, null, [keyed])) == 5 && Written(new(false, 0, null, [keyed], Cuts: repeats)) == 5 &&
                  Written(new(false, 0, null) { PropMotion = ImmutableDictionary<ushort, PropMotion>.Empty.Add(1, new PropMotion(PropBase.Still, [layered])) }) == 5,
                "flow: one with it, on a layer, a key or a prop's layer, is a version 5 record, which older builds refuse");

            var natural = new MotionCuts(100, [new(0, 40), new(40, 60, Blend: true, Natural: true), new(60, 100)], [MotionJoin.ForCut, MotionJoin.ForCut]);
            check(Written(new(false, 0, null, [plain], Cuts: natural)) == 6 && Written(new(false, 0, null, [keyed], Cuts: natural)) == 6,
                "a saved edit with a natural blend is a version 6 record, which older builds refuse");

            int Format(params MotionLayer[] layers)
            {
                var path = Path.Combine(folder, "scene" + TimelineSaveStateFile.Extension);
                var clip = TimelineAutosaver.Snapshot(source, source.Document! with { Motion = [.. layers] }, []);
                TimelineSaveStateFile.Write(path, new TimelineSaveState(TimelineSaveState.CurrentFormat, DateTime.UtcNow, 0, [new(null, "You", Vector3.Zero, 0, 0, clip)]));
                check(TimelineSaveStateFile.Read(path).Actors.Single().Clip!.Document.Motion.Length == layers.Length, "flow: a save state reads back");
                return JsonNode.Parse(File.ReadAllText(path))!["Format"]!.GetValue<int>();
            }
            check(Format(plain) == 1 && Format() == 1 && Format(keyed) == 2 && Format(plain, layered) == 2, "flow: only a save state with it takes the newer format");
            var blended = Path.Combine(folder, "blended" + TimelineSaveStateFile.Extension);
            var cutClip = TimelineAutosaver.Snapshot(source, source.Document! with { Cuts = natural, Motion = [keyed] }, []);
            TimelineSaveStateFile.Write(blended, new TimelineSaveState(TimelineSaveState.CurrentFormat, DateTime.UtcNow, 0, [new(null, "You", Vector3.Zero, 0, 0, cutClip)]));
            check(JsonNode.Parse(File.ReadAllText(blended))!["Format"]!.GetValue<int>() == 3 &&
                  TimelineSaveStateFile.Read(blended).Actors.Single().Clip!.Document.Cuts!.BlendsNaturally, "a save state with a natural blend takes a format of its own and reads back");

            var library = new LayerPresetLibrary(Path.Combine(folder, "presets"));
            check(library.Save(new LayerPreset("Walk", 30, null, [plain, keyed], DateTime.UtcNow), false, out _) &&
                  JsonSerializer.Serialize(new LayerPresetLibrary(Path.Combine(folder, "presets")).Get("Walk")!.Layers, Json) == JsonSerializer.Serialize<ImmutableArray<MotionLayer>>([plain, keyed], Json),
                "flow: a layer preset keeps it");
            // What an older build meets is an ease it has no name for, which its Validate refuses.
            reject(() => MotionEvaluator.Validate(As(plain, (MotionInterpolation)7)), "flow: a layer going a way this build doesn't know is refused");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static TimelineEditor Editor(params MotionLayer[] layers) => new(new TimelineDocument(100, 100, null,
        [new("t1", "C063", TimelineLane.Sound, 50, 0, false, "sound/a.scd", TimelineAccess.Editable, null, false, ImmutableDictionary<string, double>.Empty)], 1)
    {
        Motion = [.. layers],
    });

    private static void Choosing(Action<bool, string> check)
    {
        var editor = Editor(As(Layer(Key(0, T(0)), Key(10, T(10)), Key(20, T(20)), Key(28, T(28))), MotionInterpolation.Smooth));
        MotionLayer Now() => editor.Document.Motion[0];
        MotionInterpolation?[] Eases() => [.. Now().Keys.Select(key => key.Ease)];
        editor.SelectLayer("m1");
        editor.SelectAll();
        var steps = editor.History.UndoCount;
        check(editor.SetKeyEase(Now(), Now().Keys[1], MotionInterpolation.Flow) && Eases().All(ease => ease == MotionInterpolation.Flow) && editor.History.UndoCount == steps + 1 &&
              editor.SelectedKeys.Count == 4, "an ease chosen on a picked key goes to every picked key, as one undo step");
        check(!editor.SetKeyEase(Now(), Now().Keys[1], MotionInterpolation.Flow) && editor.History.UndoCount == steps + 1, "choosing it again changes nothing");
        editor.SelectLayer("m1", 10);
        check(editor.SetKeyEase(Now(), Now().Keys[2], MotionInterpolation.Step) &&
              Eases().SequenceEqual([MotionInterpolation.Flow, MotionInterpolation.Flow, MotionInterpolation.Step, MotionInterpolation.Flow]),
            "on a key that isn't picked it goes to that key alone");
        editor.SelectAll();
        check(editor.EaseKeys(Now(), Now().Keys[0]) is { Length: 4 } picked && picked.Any(key => key.Ease != Now().Keys[0].Ease), "keys that differ are all told");
        editor.SetKeyEase(Now(), Now().Keys[0], MotionInterpolation.Custom);
        check(Now().Keys[0] is { Ease: MotionInterpolation.Custom } custom && custom.Curve == MotionCurve.Smooth && Now().Keys[2].Curve == MotionCurve.Linear,
            "a custom curve starts from each key's own: Smooth's from Flow");
        check(editor.SetKeyEase(Now(), Now().Keys[0], null) && Eases().All(ease => ease == null) && Now().Keys.All(key => key.Curve == null), "the layer's way goes to all of them too");
    }

    private static void SelectAll(Action<bool, string> check)
    {
        var editor = Editor(Layer(Key(0, (Hand, T(0)), (Arm, T(0))), Key(10, T(10)), Key(20, T(20))),
            new MotionLayer("m2", MotionLayerKind.Smooth, "Smooth 1", 0, 100, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, Window: 6));
        editor.SelectLayer("m1", 10);
        check(editor.Key(TimelineKey.SelectAll) && editor.SelectedKeys.SetEquals([new KeyPick(0), new KeyPick(10), new KeyPick(20)]) && editor.SelectedKey == 10 &&
              editor.Selected.Count == 0 && editor.History.UndoCount == 0, "Ctrl+A picks every key of the selected layer");
        check(editor.Key(TimelineKey.SelectAll) && editor.SelectedLayer == null && editor.SelectedKeys.Count == 0 && editor.Selected.SetEquals(["t1"]),
            "pressed again it selects the events");
        check(editor.Key(TimelineKey.SelectAll) && editor.Selected.SetEquals(["t1"]), "and stays there");
        editor.SelectLayer("m1", 0, Arm);
        editor.SelectAll();
        check(editor.SelectedKeys.SetEquals([new KeyPick(0), new KeyPick(10), new KeyPick(20)]) && editor.SelectedBone == null, "with one bone's value picked it picks the whole keys");
        editor.SelectLayer("m2");
        check(editor.Key(TimelineKey.SelectAll) && editor.SelectedLayer == null && editor.Selected.SetEquals(["t1"]), "on a layer without keys it selects the events");
    }
}
