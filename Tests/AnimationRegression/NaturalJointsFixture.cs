using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;
using static TurnIkFixture;

/// <summary>Natural joints: the survey of joints past their ranges, the twist read along time and the stretch check.</summary>
internal static class NaturalJointsFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Limits(check);
        Survey(check);
        Twist(check);
        Stretch(check);
        Model(check, reject);
        Pass(check);
        Hold(check);
        Marks(check);
        Review(check, reject);
        Rulings(check);
        Facing(check);
        Helpers(check);
        SideElbow(check);
    }

    /// <summary>The elbow straightens as far as its own skeleton's rest bend, whichever skeleton was asked about first.</summary>
    private static void Limits(Action<bool, string> check)
    {
        var body = Body();
        // Another body with the same name and fingerprint, its left forearm bent 30 degrees at rest instead of 12.6.
        var bent = body with { Bones = body.Bones.SetItem(ForearmL, body.Bones[ForearmL] with { Reference = body.Bones[ForearmL].Reference with { Rotation = Q(-Vector3.UnitZ, 30) } }) };
        float Straight(SkeletonDescription skeleton, int forearm) => JointLimits.For(skeleton, forearm)!.Value.SwingZ.Hi;
        var first = (Straight(body, ForearmL), Straight(bent, ForearmL), Straight(bent, ForearmR));
        check(Math.Abs(first.Item1 - 12.6f) < .05f && Math.Abs(first.Item2 - 30) < .05f && Math.Abs(first.Item3 - 12.6f) < .05f,
            $"each skeleton's forearm, and each side's, straightens to its own rest bend ({first.Item1:0.0}, {first.Item2:0.0} and {first.Item3:0.0} degrees)");
        check(first == (Straight(body, ForearmL), Straight(bent, ForearmL), Straight(bent, ForearmR)) && JointLimits.For(body, ForearmL) == JointLimits.For(Body(), ForearmL),
            "asked again, the limits are the same");
    }

    /// <summary>
    /// A clip whose elbow bends sideways: Bends brings the forearm back onto its hinge, as game-made clips keep it, and the hold keeps
    /// the hand where it was. The elbow helper follows its forearm, with or without Helpers on.
    /// </summary>
    private static void SideElbow(Action<bool, string> check)
    {
        var plain = Body();
        var allPlain = Enumerable.Range(0, plain.Bones.Length).ToArray();
        float SideSwing(MotionClip clip, int i, int forearm) => JointLimits.Angles(clip.Skeleton.Bones[forearm].Reference.Rotation, clip.Get(i, forearm).Rotation).Y;
        MotionTransform At(MotionClip clip, int i, int bone) => MotionEvaluator.ModelSpace(clip.Skeleton, Pose(clip, i))[bone];
        const float edge = .5f + 1e-3f;

        void Straightens(MotionClip source, int forearm, int hand, string name, string what)
        {
            var fixedClip = source.Clone();
            var marks = NaturalJoints.Apply(fixedClip, Layer(NaturalChecks.Bends), Enumerable.Range(0, source.Bones).ToArray(), 29, default);
            var side = Enumerable.Range(0, 30).Max(i => Math.Abs(SideSwing(fixedClip, i, forearm)));
            var drift = Enumerable.Range(0, 30).Max(i => Vector3.Distance(At(fixedClip, i, hand).Position, At(source, i, hand).Position));
            var turn = Enumerable.Range(0, 30).Max(i => Degrees(At(fixedClip, i, hand).Rotation, At(source, i, hand).Rotation));
            check(side <= edge && drift <= NaturalJoints.HeldDistance && turn <= NaturalJoints.HeldDegrees,
                $"{what} goes back onto its hinge and the hand stays (side swing {side:0.00}°, hand {drift * 1000:0.00} mm, {turn:0.00}°)");
            check(marks.Spans is [{ Moved: false, First: 0, Last: 29 } span] && span.Bone == name, $"and its frames make one held mark on the forearm ({string.Join("; ", marks.Spans)})");
        }

        var sideways = Clip(30, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 14, 5)));
        Straightens(sideways, ForearmL, HandL, "j_ude_b_l", "a nearly straight elbow bent 14° sideways");
        Straightens(Clip(30, (_, pose) => pose[ForearmR] = Turned(ForearmR, new(0, -14, 5))), ForearmR, HandR, "j_ude_b_r", "the right arm's");
        Straightens(Clip(30, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 10, -80))), ForearmL, HandL, "j_ude_b_l", "a well bent elbow swung 10° sideways");

        // The side swing coming and going over the clip: the hold turns the upper arm a little each sample, never in a jump.
        var waving = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 14 * MathF.Sin(2 * MathF.PI * i / 29), 5)));
        var waved = Applied(waving, Layer(NaturalChecks.Bends));
        var upperStep = Enumerable.Range(1, 29).Max(i => Degrees(waved.Get(i, UpperArmL).Rotation, waved.Get(i - 1, UpperArmL).Rotation));
        var handDrift = Enumerable.Range(1, 29).Max(i => Vector3.Distance(At(waved, i, HandL).Position, At(waving, i, HandL).Position));
        check(upperStep < 3 && handDrift <= NaturalJoints.HeldDistance && Enumerable.Range(0, 30).All(i => Math.Abs(SideSwing(waved, i, ForearmL)) <= edge),
            $"a side swing that comes and goes straightens with no jump (upper arm at most {upperStep:0.00}° a sample, hand {handDrift * 1000:0.00} mm)");

        check(Applied(sideways, Layer(NaturalChecks.All & ~NaturalChecks.Bends)).Values.SequenceEqual(sideways.Values), "without Bends on, a sideways elbow stays");
        var hinge = Clip(30, (i, pose) =>
        {
            pose[ForearmL] = Turned(ForearmL, new(0, 0, -60 + i));
            pose[ForearmR] = Turned(ForearmR, new(0, 0, -30));
        });
        check(Applied(hinge, Layer(NaturalChecks.All)).Values.SequenceEqual(hinge.Values), "an elbow that only bends on its hinge stays bit for bit");
        check(NaturalJoints.Limit(plain, ForearmL)!.Value.SwingY == new JointRange(-.5f, .5f) && JointLimits.For(plain, ForearmL)!.Value.SwingY == new JointRange(-55, 40),
            "only the fix's own range loses the forearm's side swing, not Turn with IK's");

        // The elbow helpers on their forearms, after the body's own bones.
        var (elbow, elbowR) = (plain.Bones.Length, plain.Bones.Length + 1);
        var body = plain with
        {
            Bones = plain.Bones.AddRange(new SkeletonBone[]
            {
                new("n_hhiji_l", ForearmL, 0, new BoneTransform(Vector3.Zero, Q(Vector3.UnitZ, 6.3f), Vector3.One)),
                new("n_hhiji_r", ForearmR, 0, new BoneTransform(Vector3.Zero, Q(Vector3.UnitZ, 6.3f), Vector3.One)),
            }),
        };
        var all = Enumerable.Range(0, body.Bones.Length).ToArray();
        Quaternion Halfway(int forearm, int helper, Quaternion turn) => Quaternion.Normalize(
            Quaternion.Slerp(Quaternion.Identity, Quaternion.Inverse(Quaternion.Inverse(body.Bones[forearm].Reference.Rotation) * turn), .5f) * body.Bones[helper].Reference.Rotation);
        var bent = Turned(ForearmL, new(0, 14, 5)).Rotation;
        var bentR = Turned(ForearmR, new(0, -14, 5)).Rotation;
        // The right helper starts 3° off halfway, about its own Y.
        var off = Q(Vector3.UnitY, 3);
        var withHelpers = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = pose[ForearmL] with { Rotation = bent };
            pose[elbow] = pose[elbow] with { Rotation = Halfway(ForearmL, elbow, bent) };
            pose[ForearmR] = pose[ForearmR] with { Rotation = bentR };
            pose[elbowR] = pose[elbowR] with { Rotation = Quaternion.Normalize(Halfway(ForearmR, elbowR, bentR) * off) };
        }, skeleton: body);
        var followed = withHelpers.Clone();
        var helperMarks = NaturalJoints.Apply(followed, Layer(NaturalChecks.Bends), all, 29, default);
        var fromHalfway = Enumerable.Range(0, 30).Max(i => Degrees(followed.Get(i, elbow).Rotation, Halfway(ForearmL, elbow, followed.Get(i, ForearmL).Rotation)));
        var helperTurned = Enumerable.Range(0, 30).Min(i => Degrees(followed.Get(i, elbow).Rotation, withHelpers.Get(i, elbow).Rotation));
        check(fromHalfway < .5f && helperTurned > 1,
            $"with only Bends on, an elbow helper halfway between the upper arm and the forearm stays halfway as the forearm straightens ({fromHalfway:0.000}° off, turned {helperTurned:0.0}°)");
        var keptOff = Enumerable.Range(0, 30).Max(i =>
            Degrees(Quaternion.Inverse(Halfway(ForearmR, elbowR, followed.Get(i, ForearmR).Rotation)) * followed.Get(i, elbowR).Rotation, off));
        check(keptOff < .05f, $"and one that started 3° off halfway keeps that offset ({keptOff:0.000}° from it)");
        check(helperMarks.Spans is [{ Moved: false, First: 0, Last: 29 } forearmSpan] && forearmSpan.Bone.StartsWith("j_ude_b_", StringComparison.Ordinal),
            $"the helpers add no marks of their own: one held mark on a forearm ({string.Join("; ", helperMarks.Spans)})");
        var leftOut = Applied(withHelpers, Layer(NaturalChecks.Bends) with { Bones = ["j_ude_a_l", "j_ude_b_l", "j_te_l"] });
        check(Enumerable.Range(0, 30).All(i => leftOut.Get(i, elbow) == withHelpers.Get(i, elbow)) && leftOut.Get(15, ForearmL) != withHelpers.Get(15, ForearmL),
            "an elbow helper the layer leaves out stays");

        var (forearmRest, helperRest) = (body.Bones[ForearmL].Reference.Rotation, body.Bones[elbow].Reference.Rotation);
        var helperTurn = Q(new Vector3(.3f, -.5f, .8f), 23);
        check(Degrees(NaturalJoints.ElbowFollow(forearmRest, helperRest, bent, bent, helperTurn), helperTurn) < 1e-3f, "a forearm that didn't turn leaves its elbow helper's turn");
    }

    /// <summary>
    /// A body turned as a whole: the hips and the lower spine turned together under an unturned body bone, about the up axis as a
    /// clip whose pelvis is keyed half round imports, or tipped back as a lying pose lays the body down. The lower spine reads
    /// against the hips, so the turn is no twisted or bent spine.
    /// </summary>
    private static void Facing(Action<bool, string> check)
    {
        var body = Body();
        var round = Q(Vector3.UnitY, 180);
        MotionTransform Faced(int bone, Vector3 angles, Quaternion? by = null)
        {
            var turned = Turned(bone, angles);
            return turned with { Rotation = Quaternion.Normalize((by ?? round) * turned.Rotation) };
        }
        var spine = JointLimits.For(body, SpineA)!.Value;

        var bowed = Clip(30, (_, pose) =>
        {
            pose[Kosi] = Faced(Kosi, Vector3.Zero);
            pose[SpineA] = Faced(SpineA, new(0, 0, 70));
        });
        check(Applied(bowed, Layer(NaturalChecks.All)).Values.SequenceEqual(bowed.Values), "a body facing back as a whole, its spine bent, stays as it is");

        var over = Clip(30, (_, pose) =>
        {
            pose[Kosi] = Faced(Kosi, Vector3.Zero);
            pose[SpineA] = Faced(SpineA, new(spine.Twist.Hi + 25, 0, 0));
        });
        var back = Applied(over, Layer(NaturalChecks.All));
        var relative = JointLimits.Angles(body.Bones[SpineA].Reference.Rotation, Quaternion.Inverse(round) * back.Get(15, SpineA).Rotation).X;
        check(Math.Abs(relative - spine.Twist.Hi) < .1f && back.Get(15, Kosi) == over.Get(15, Kosi),
            $"a spine twisted too far from the facing hips comes back to its range's edge against them ({relative - spine.Twist.Hi:0.0}° past)");

        // Tipped back about the spine's own bend axis, as the lying pose measured in game (2026-11-18) turns both about 95°.
        var tipped = Q(Vector3.Transform(Vector3.UnitZ, body.Bones[SpineA].Reference.Rotation), -95);
        var laid = Clip(30, (_, pose) =>
        {
            pose[Kosi] = Faced(Kosi, Vector3.Zero, tipped);
            pose[SpineA] = Faced(SpineA, new(0, 0, 20), tipped);
        });
        check(Applied(laid, Layer(NaturalChecks.All)).Values.SequenceEqual(laid.Values), "a body laid back as a whole, its spine bent a little, stays as it is");

        var arched = Clip(30, (_, pose) =>
        {
            pose[Kosi] = Faced(Kosi, Vector3.Zero, tipped);
            pose[SpineA] = Faced(SpineA, new(0, 0, spine.SwingZ.Lo - 25), tipped);
        });
        var eased = Applied(arched, Layer(NaturalChecks.All));
        var bend = JointLimits.Angles(body.Bones[SpineA].Reference.Rotation, Quaternion.Inverse(tipped) * eased.Get(15, SpineA).Rotation).Z;
        check(Math.Abs(bend - spine.SwingZ.Lo) < .1f && eased.Get(15, Kosi) == arched.Get(15, Kosi),
            $"a spine bent too far from the laid-back hips comes back to its range's edge against them ({spine.SwingZ.Lo - bend:0.0}° past)");

        // A dance's pelvis tilted under an upright torso (review 2026-11-19): the hips tilted 40° about both level axes, every way
        // round, the lower spine at rest under the body bone. The spine shares none of the tilt: no bend to fix, the torso stays.
        Quaternion ChestAt(MotionClip clip) =>
            MotionEvaluator.ModelSpace(body, [.. Enumerable.Range(0, body.Bones.Length).Select(b => clip.Get(15, b))])[Chest].Rotation;
        var probes = new List<string>();
        var stays = true;
        foreach (var (side, ahead) in new[] { (40f, 40f), (40f, -40f), (-40f, 40f), (-40f, -40f) })
        {
            var tilt = Q(Vector3.UnitX, side) * Q(Vector3.UnitZ, ahead);
            var dance = Clip(30, (_, pose) => pose[Kosi] = pose[Kosi] with { Rotation = Quaternion.Normalize(tilt * pose[Kosi].Rotation) });
            var danced = Applied(dance, Layer(NaturalChecks.All));
            stays &= danced.Values.SequenceEqual(dance.Values);
            var whole = JointLimits.Angles(body.Bones[SpineA].Reference.Rotation, Quaternion.Inverse(tilt) * dance.Get(15, SpineA).Rotation);
            probes.Add($"{side:+0;-0}/{ahead:+0;-0}: against the whole hips ({whole.X:0}, {whole.Y:0}, {whole.Z:0}), chest turned {Degrees(ChestAt(danced), ChestAt(dance)):0.0}°");
        }
        check(stays, $"a pelvis tilted under an upright torso leaves the torso alone ({string.Join("; ", probes)})");

        // The spine sharing a part of the hips' tilt, from none to all of it: no bend to fix anywhere along.
        var leaning = Q(Vector3.UnitX, 40) * Q(Vector3.UnitZ, 40);
        var shared = Enumerable.Range(0, 11).Select(k =>
        {
            var part = Quaternion.Slerp(Quaternion.Identity, leaning, k / 10f);
            var lean = Clip(30, (_, pose) =>
            {
                pose[Kosi] = pose[Kosi] with { Rotation = Quaternion.Normalize(leaning * pose[Kosi].Rotation) };
                pose[SpineA] = pose[SpineA] with { Rotation = Quaternion.Normalize(part * pose[SpineA].Rotation) };
            });
            return Applied(lean, Layer(NaturalChecks.All)).Values.SequenceEqual(lean.Values);
        }).ToArray();
        check(shared.All(same => same), $"a spine sharing part of the hips' tilt has no bend to fix ({string.Join("", shared.Select(same => same ? '.' : 'x'))})");
    }

    /// <summary>The user's rulings: no margins (2026-11-17), hands left out by default, spins left alone.</summary>
    private static void Rulings(Action<bool, string> check)
    {
        var body = Body();
        var all = Enumerable.Range(0, body.Bones.Length).ToArray();
        float Twist(MotionClip clip, int bone, int i = 15) => JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(i, bone).Rotation).X;
        var upper = JointLimits.For(body, UpperArmL)!.Value;

        var near = Clip(30, (_, pose) => pose[UpperArmL] = Turned(UpperArmL, new(upper.Twist.Hi + 5, 0, 0)));
        var nearBack = Twist(Applied(near, Layer(NaturalChecks.All)), UpperArmL);
        check(Math.Abs(nearBack - upper.Twist.Hi) < .1f, $"a joint 5° past its range comes back to the range's edge: no margin ({nearBack - upper.Twist.Hi:0.0}° past)");
        var inside = Clip(30, (_, pose) => pose[UpperArmL] = Turned(UpperArmL, new(upper.Twist.Hi - 1, 0, 0)));
        check(Applied(inside, Layer(NaturalChecks.All)).Values.SequenceEqual(inside.Values), "a joint 1° inside its range stays");

        var elbow = JointLimits.For(body, ForearmL)!.Value;
        var hyper = Clip(30, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 5)));
        var straightened = JointLimits.Angles(body.Bones[ForearmL].Reference.Rotation, Applied(hyper, Layer(NaturalChecks.All)).Get(15, ForearmL).Rotation).Z;
        check(straightened <= elbow.SwingZ.Hi + .01f, $"an elbow 5° past straight straightens ({straightened:0.0}°)");

        var wrist = JointLimits.For(body, HandL)!.Value;
        var bentWrist = Clip(30, (_, pose) => pose[HandL] = Turned(HandL, new(wrist.Twist.Hi + 30, 0, 0)));
        check(Applied(bentWrist, Layer(NaturalChecks.All)).Values.SequenceEqual(bentWrist.Values), "by default the layer leaves wrists and fingers alone");
        var listed = Twist(Applied(bentWrist, Layer(NaturalChecks.All) with { Bones = ["j_te_l"] }), HandL);
        check(Math.Abs(listed - wrist.Twist.Hi) < .1f, $"a wrist the layer lists is fixed ({listed:0.0}°)");
        var finger = JointLimits.For(body, IndexBL)!.Value;
        var curled = Clip(30, (_, pose) => pose[IndexBL] = Turned(IndexBL, new(0, 0, finger.SwingZ.Lo - 30)));
        check(Applied(curled, Layer(NaturalChecks.All)).Values.SequenceEqual(curled.Values), "by default fingers stay as they are");

        var head = NaturalJoints.Limit(body, Head)!.Value;
        var turnedHead = Clip(30, (_, pose) => pose[Head] = Turned(Head, new(28, 0, 0)));
        var headBack = Twist(Applied(turnedHead, Layer(NaturalChecks.All)), Head);
        check(head.Twist.Hi < JointLimits.For(body, Head)!.Value.Twist.Hi && Math.Abs(headBack - head.Twist.Hi) < .1f,
            $"the head takes the vanilla emotes' range, tighter than Turn with IK's: a 28° twist comes back to its edge ({headBack:0.0}°)");

        var clavicle = NaturalJoints.Limit(body, ClavicleR)!.Value;
        var rolled = Clip(30, (_, pose) => (pose[ClavicleL], pose[ClavicleR]) = (Turned(ClavicleL, new(-17, 0, 0)), Turned(ClavicleR, new(17, 0, 0))));
        var unrolled = Applied(rolled, Layer(NaturalChecks.All));
        var (left, right) = (Twist(unrolled, ClavicleL), Twist(unrolled, ClavicleR));
        check(clavicle.Twist.Hi < JointLimits.For(body, ClavicleR)!.Value.Twist.Hi && Math.Abs(left - clavicle.Twist.Lo) < .1f && Math.Abs(right - clavicle.Twist.Hi) < .1f,
            $"clavicles twisted 17° come back to the vanilla emotes' range, tighter than Turn with IK's ({left:0.0}°, {right:0.0}°)");
        var shrug = Clip(30, (_, pose) => pose[ClavicleR] = Turned(ClavicleR, new(4, 0, 20)));
        check(Applied(shrug, Layer(NaturalChecks.All)).Values.SequenceEqual(shrug.Values), "a clavicle raised 20° and twisted 4° stays as it is");

        Vector3 HeadAngles(MotionClip clip) => JointLimits.Angles(body.Bones[Head].Reference.Rotation, clip.Get(15, Head).Rotation);
        var cornered = new Vector3(-19, -36, -43);
        var tipped = Clip(30, (_, pose) => pose[Head] = Turned(Head, cornered));
        var eased = HeadAngles(Applied(tipped, Layer(NaturalChecks.All)));
        var share = eased / cornered;
        var limit = NaturalJoints.Limit(body, Head)!.Value;
        var reach = new Vector3(eased.X / limit.Twist.Lo, eased.Y / limit.SwingY.Lo, eased.Z / limit.SwingZ.Lo).Length();
        check(share.X < .9f && Math.Abs(share.X - share.Y) < .01f && Math.Abs(share.X - share.Z) < .01f && Math.Abs(reach - 1) < .01f,
            $"a head turned, tilted and tipped back at once shrinks on all three together onto the limit's edge ({eased.X:0.0}, {eased.Y:0.0}, {eased.Z:0.0})");
        var nodded = Clip(30, (_, pose) => pose[Head] = Turned(Head, new(4, 8, -12)));
        check(Applied(nodded, Layer(NaturalChecks.All)).Values.SequenceEqual(nodded.Values), "a head bent on several axes well inside the limit stays as it is");
        var reached = Clip(30, (_, pose) => pose[UpperArmL] = Turned(UpperArmL, new(upper.Twist.Hi - 1, upper.SwingY.Hi - 1, upper.SwingZ.Hi - 1)));
        check(Applied(reached, Layer(NaturalChecks.All)).Values.SequenceEqual(reached.Values), "other joints count each axis on its own: an arm 1° inside on all three stays");

        // The head against the chest: the neck and head each nod forward-back on their swing Y, inside their own ranges.
        var restModel = MotionEvaluator.ModelSpace(body, Rest());
        float AgainstChest(MotionClip clip, int i)
        {
            var model = MotionEvaluator.ModelSpace(body, Pose(clip, i));
            var turn = Quaternion.Inverse(model[Chest].Rotation * Quaternion.Inverse(restModel[Chest].Rotation)) * model[Head].Rotation * Quaternion.Inverse(restModel[Head].Rotation);
            return 2 * MathF.Acos(Math.Min(1, MathF.Abs(Quaternion.Normalize(turn).W))) * 180 / MathF.PI;
        }
        MotionClip Nod(float neck, float head) => Clip(30, (_, pose) =>
        {
            pose[Neck] = Turned(Neck, new(0, neck, 0));
            pose[Head] = Turned(Head, new(0, head, 0));
        });
        var vanilla = Nod(30, 25);
        check(Applied(vanilla, Layer(NaturalChecks.All)).Values.SequenceEqual(vanilla.Values), "a head nodded 55° against the chest, within vanilla's, stays");
        var far = Nod(36, 27);
        var nodBack = Applied(far, Layer(NaturalChecks.All));
        var against = AgainstChest(nodBack, 15);
        float Y(MotionClip clip, int bone) => JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(15, bone).Rotation).Y;
        var (neckNod, headNod) = (36 - Y(nodBack, Neck), 27 - Y(nodBack, Head));
        check(Math.Abs(AgainstChest(far, 15) - 63) < .1f && (Math.Abs(against - 60.1f) < .2f || Math.Abs(against - 53.8f) < .2f) &&
              headNod > .5f && Math.Abs(neckNod - 2 * headNod) < .1f,
            $"a head nodded 63° against the chest, each joint inside its own range, comes back to vanilla's edge, a third of it at the head ({against:0.0}°; neck {neckNod:0.00}°, head {headNod:0.00}°)");
        // A loop's last sample is its first again: a pull just before the end or just after the start eases across the seam.
        MotionClip NodLoop(int farAt, float last) => Clip(30, (i, pose) =>
        {
            pose[Neck] = Turned(Neck, new(0, i == farAt ? 36 : 30, 0));
            pose[Head] = Turned(Head, new(0, i == farAt ? 27 : i == 29 ? last : 25, 0));
        }, loops: true);
        // The ends exactly alike, then a little apart, as a compressed clip's are.
        foreach (var (farAt, last) in new[] { (26, 25f), (3, 25f), (26, 25.1f) })
        {
            var nodLoop = NodLoop(farAt, last);
            var eased0 = Applied(nodLoop, Layer(NaturalChecks.All));
            float Pulled(int i) => AgainstChest(nodLoop, i) - AgainstChest(eased0, i);
            check(Pulled(0) > .2f && Math.Abs(Pulled(0) - Pulled(29)) < .05f,
                $"a loop's head pulled back at frame {farAt} eases the same at both ends ({Pulled(0):0.00}°, {Pulled(29):0.00}°)");
        }
        var openNod = NodLoop(3, 15);
        var openBack = Applied(openNod, Layer(NaturalChecks.All));
        check(Enumerable.Range(20, 10).All(i => openBack.Get(i, Head) == openNod.Get(i, Head) && openBack.Get(i, Neck) == openNod.Get(i, Neck)),
            "a loop whose head ends elsewhere than it starts doesn't ease across the seam");
        float Z(MotionClip clip, int bone) => JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(15, bone).Rotation).Z;
        var leaned = Clip(30, (_, pose) =>
        {
            pose[Neck] = Turned(Neck, new(0, 0, -35));
            pose[Head] = Turned(Head, new(0, 0, -20));
        });
        var tiltBack = Applied(leaned, Layer(NaturalChecks.All));
        var (neckTilt, headTilt) = (Z(tiltBack, Neck) + 35, Z(tiltBack, Head) + 20);
        check(headTilt > .1f && Math.Abs(neckTilt - 7 * headTilt) < .2f && AgainstChest(tiltBack, 15) < Math.Max(36.7f, 33.1f) + .2f,
            $"a head tilted 55° against the chest comes back mostly at the neck, an eighth at the head (neck {neckTilt:0.00}°, head {headTilt:0.00}°)");
        var headOnly = AgainstChest(Applied(far, Layer(NaturalChecks.All) with { Bones = ["j_kao"] }), 15);
        check(Math.Abs(headOnly - against) < .2f && Applied(far, Layer(NaturalChecks.All) with { Bones = ["j_kao"] }).Get(15, Neck) == far.Get(15, Neck),
            "a layer listing only the head turns only the head back");
        check(NaturalJoints.Apply(far.Clone(), Layer(NaturalChecks.All), all, 29, default).Spans is [{ Bone: "j_kao" } span] && span.Degrees > 2,
            "the frames are marked on the head");
        // Against the chest the layer limits only what it checks: Twist the turn, Bends the pitch and the tilt (user ruling 2026-11-18).
        check(Applied(far, Layer(NaturalChecks.Twist)).Values.SequenceEqual(far.Values), "a Twist-only layer leaves a head nodded 63° against the chest alone");
        var turnedFar = Clip(30, (_, pose) =>
        {
            pose[Neck] = Turned(Neck, new(48, 0, 0));
            pose[Head] = Turned(Head, new(32, 0, 0));
        });
        var turnedBack = AgainstChest(Applied(turnedFar, Layer(NaturalChecks.All)), 15);
        check(AgainstChest(turnedFar, 15) > 75.4f + 1 && Applied(turnedFar, Layer(NaturalChecks.Bends)).Values.SequenceEqual(turnedFar.Values) && turnedBack < 75.4f + .2f,
            $"a Bends-only layer leaves a head turned {AgainstChest(turnedFar, 15):0.0}° against the chest alone; with both on it turns back ({turnedBack:0.0}°)");
        check(AgainstChest(Applied(far, Layer(NaturalChecks.Bends)), 15) < 60.1f + .2f, "a Bends-only layer still limits the nod");

        var spin = Clip(30, (i, pose) => pose[SpineA] = Turned(SpineA, new(540f * i / 29, 0, 0)));
        check(Applied(spin, Layer(NaturalChecks.All)).Values.SequenceEqual(spin.Values), "a body that spins past 180° beyond its range is a deliberate spin and stays");

        var restForearm = body.Bones[ForearmL].Reference.Position;
        var little = Clip(30, (_, pose) => pose[ForearmL] = pose[ForearmL] with { Position = restForearm * 1.003f });
        check(Applied(little, Layer(NaturalChecks.All)).Values.SequenceEqual(little.Values), "a bone 0.3% off its length is float noise and stays");
        check(NaturalJoints.Apply(little.Clone(), Layer(NaturalChecks.All), all, 29, default).Spans.IsEmpty, "and has no marks");
        var longer = Clip(30, (_, pose) => pose[ForearmL] = pose[ForearmL] with { Position = restForearm * 1.03f });
        check(!Applied(longer, Layer(NaturalChecks.All)).Values.SequenceEqual(longer.Values), "a bone 3% off its length is fixed: no stretch margin");
    }

    /// <summary>The final review's findings, each failing before its fix.</summary>
    private static void Review(Action<bool, string> check, Action<Action, string> reject)
    {
        var body = Body();
        var all = Enumerable.Range(0, body.Bones.Length).ToArray();
        MotionTransform At(MotionClip clip, int i, int bone) => MotionEvaluator.ModelSpace(clip.Skeleton, Pose(clip, i))[bone];
        float Step(MotionClip clip, int bone) => Enumerable.Range(1, clip.Samples - 1).Max(i => Degrees(clip.Get(i, bone).Rotation, clip.Get(i - 1, bone).Rotation));

        // The wrist bends further and further: once the mirrored elbow needs more wrist than it has, only the hand's turn gives.
        var ramp = Clip(30, (i, pose) =>
        {
            pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
            pose[HandL] = Turned(HandL, new(0, 0, 50 + 78f * i / 29));
        });
        var held = ramp.Clone();
        NaturalJoints.Apply(held, Layer(NaturalChecks.All), all, 29, default);
        var drift = Enumerable.Range(0, 30).Max(i => Vector3.Distance(At(held, i, HandL).Position, At(ramp, i, HandL).Position));
        check(drift < .001f && Step(held, ForearmL) < 5, $"a hand whose turn can't be kept still keeps its place, with no jump ({drift * 1000:0.0} mm, elbow step {Step(held, ForearmL):0.0}°)");

        var twisted = Clip(30, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(120, 0, ElbowStraight + 20)));
        var twistOnly = twisted.Clone();
        NaturalJoints.Apply(twistOnly, Layer(NaturalChecks.Twist), all, 29, default);
        var z = JointLimits.Angles(body.Bones[ForearmL].Reference.Rotation, twistOnly.Get(15, ForearmL).Rotation).Z;
        check(Math.Abs(z - (ElbowStraight + 20)) < .05f && twistOnly.Get(15, UpperArmL) == twisted.Get(15, UpperArmL), $"with only Twist on, the elbow's bend stays ({z:0.0}°)");

        var roll = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(150 + 180f * i / 29, 0, 0)));
        var half = roll.Clone();
        MotionEvaluator.Apply(half, [Layer(NaturalChecks.All, .5f) with { Bones = ["j_ude_b_l"] }]);
        check(Step(half, ForearmL) < 10, $"at half strength a correction past 180° doesn't flip sides (largest step {Step(half, ForearmL):0.0}°)");

        var kneeBack = Clip(30, (_, pose) => pose[KneeL] = Turned(KneeL, new(0, 0, -30)));
        var faded = kneeBack.Clone();
        NaturalJoints.Apply(faded, Layer(NaturalChecks.All) with { FadeIn = 20 }, all, 29, default);
        var slide = Enumerable.Range(0, 30).Max(i => Vector3.Distance(At(faded, i, FootL).Position, At(kneeBack, i, FootL).Position));
        check(slide < .001f, $"a held foot doesn't slide while the layer fades in ({slide * 1000:0.0} mm)");

        var open = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 0, i <= 2 ? ElbowStraight + 20 : -20)), loops: true);
        var seamless = Applied(open, Layer(NaturalChecks.All) with { Bones = ["j_ude_b_l"] });
        check(Enumerable.Range(20, 10).All(i => seamless.Get(i, ForearmL) == open.Get(i, ForearmL)), "a loop whose last sample isn't its first doesn't ease across the seam");

        var flat = body;
        foreach (var bone in new[] { ForearmL, HandL, HelperL })
            flat = flat with { Bones = flat.Bones.SetItem(bone, flat.Bones[bone] with { Reference = flat.Bones[bone].Reference with { Position = Vector3.Zero } }) };
        var folded = Clip(30, (_, pose) => pose[ForearmL] = pose[ForearmL] with { Rotation = Q(Vector3.UnitZ, 40) }, skeleton: flat);
        NaturalJoints.Apply(folded, Layer(NaturalChecks.All), Enumerable.Range(0, flat.Bones.Length).ToArray(), 29, default);
        check(Enumerable.Range(0, 30).All(i => Enumerable.Range(0, flat.Bones.Length).All(b => float.IsFinite(folded.Get(i, b).Rotation.W) && float.IsFinite(folded.Get(i, b).Position.X))),
            "zero-length arm bones never put NaN into the clip");

        reject(() => MotionEvaluator.Validate([Layer((NaturalChecks)16)]), "unknown joint checks are refused");
    }

    /// <summary>
    /// The arm's helper bones held to their joints as game-made clips hold them: the shoulder and wrist helpers only roll, and the
    /// elbow helper sits halfway between the upper arm and the forearm. The wrist helper goes with the wrists: only when listed.
    /// </summary>
    private static void Helpers(Action<bool, string> check)
    {
        // The body with each arm's shoulder helper on its upper arm and the left elbow helper on the forearm, after its own bones.
        var plain = Body();
        var (shoulder, elbow, shoulderR) = (plain.Bones.Length, plain.Bones.Length + 1, plain.Bones.Length + 2);
        var body = plain with
        {
            Bones = plain.Bones.AddRange(new SkeletonBone[]
            {
                new("n_hkata_l", UpperArmL, 0, new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)),
                new("n_hhiji_l", ForearmL, 0, new BoneTransform(Vector3.Zero, Q(Vector3.UnitZ, 6.3f), Vector3.One)),
                new("n_hkata_r", UpperArmR, 0, new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)),
            }),
        };
        var all = Enumerable.Range(0, body.Bones.Length).ToArray();
        const float slack = NaturalJoints.HelperSlack + .01f;
        MotionTransform At(int bone, Vector3 angles)
        {
            var rest = body.Bones[bone].Reference;
            return new MotionTransform(rest.Position, JointLimits.FromAngles(rest.Rotation, angles), rest.Scale);
        }
        Vector3 Read(MotionClip clip, int bone) => JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(15, bone).Rotation);
        bool OnlyChanged(MotionClip now, MotionClip before, int bone) => Enumerable.Range(0, now.Samples).All(i =>
            now.Get(i, bone) != before.Get(i, bone) && all.All(b => b == bone || now.Get(i, b) == before.Get(i, b)));

        // A shoulder helper trailing the arm: swung 18° off it, with a roll of its own.
        var trailing = Clip(30, (_, pose) => pose[shoulder] = At(shoulder, new(20, -16, 8)), skeleton: body);
        var held = trailing.Clone();
        var marks = NaturalJoints.Apply(held, Layer(NaturalChecks.All), all, 29, default);
        var onArm = Read(held, shoulder);
        check(Math.Abs(onArm.X - 20) < .05f && Math.Abs(onArm.Y) <= slack && Math.Abs(onArm.Z) <= slack && OnlyChanged(held, trailing, shoulder),
            $"a shoulder helper swung off the upper arm goes back onto it and keeps its roll ({onArm})");
        check(marks.Spans is [{ Bone: "n_hkata_l", Moved: false, First: 0, Last: 29 } span] && span.Degrees > 15,
            $"and its frames are marked on the helper ({string.Join("; ", marks.Spans)})");
        var mirrored = Clip(30, (_, pose) => pose[shoulderR] = At(shoulderR, new(-25, 12, 9)), skeleton: body);
        var onRight = Read(Applied(mirrored, Layer(NaturalChecks.All)), shoulderR);
        check(Math.Abs(onRight.X + 25) < .05f && Math.Abs(onRight.Y) <= slack && Math.Abs(onRight.Z) <= slack, $"the right shoulder helper as well ({onRight})");

        // A joint's own mark stays among a helper's: an elbow bent past straight for five frames while the helper trails all through.
        var both = Clip(30, (i, pose) =>
        {
            pose[shoulder] = At(shoulder, new(20, -16, 8));
            if (i is >= 10 and <= 14)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
        }, skeleton: body);
        var apart = NaturalJoints.Apply(both, Layer(NaturalChecks.All), all, 29, default);
        check(apart.Spans is [{ Bone: "n_hkata_l", First: 0 }, { Bone: "j_ude_b_l" } joint, { Bone: "n_hkata_l", Last: 29 }] && joint.First <= 10 && joint.Last >= 14 &&
            Math.Abs(joint.Degrees - 20) < .5f,
            $"a joint's mark stays its own among a helper's marks ({string.Join("; ", apart.Spans)})");

        var game = Clip(30, (i, pose) =>
        {
            pose[ForearmL] = Turned(ForearmL, new(0, 0, -20 - 2 * i));
            pose[shoulder] = At(shoulder, new(40, 0, 0));
            pose[elbow] = At(elbow, new(0, 0, 11 + i));
            pose[HelperL] = Turned(HelperL, new(30, 0, 0));
        }, skeleton: body);
        check(Applied(game, Layer(NaturalChecks.All)).Values.SequenceEqual(game.Values), "helpers rolled and bent as game-made clips hold them stay bit for bit");

        // A forearm bent by a layer that left its elbow helper behind, rolled and off to the side.
        var behind = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = Turned(ForearmL, new(0, 0, -80));
            pose[elbow] = At(elbow, new(6, -5, 0));
        }, skeleton: body);
        var caught = Applied(behind, Layer(NaturalChecks.All));
        var bent = Read(caught, elbow);
        check(Math.Abs(bent.X) <= slack && Math.Abs(bent.Y) <= slack && Math.Abs(bent.Z - 40) <= NaturalJoints.HelperBendSlack + .01f && OnlyChanged(caught, behind, elbow),
            $"an elbow helper left behind bends half the forearm's bend the other way, with no roll or side swing ({bent})");

        // A forearm that rolls as it bends: its elbow helper halfway between the upper arm and the forearm stays, and one that
        // only bends goes there.
        var rolled = Turned(ForearmL, new(24, 10, -40)).Rotation;
        var halfway = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, Quaternion.Inverse(Quaternion.Inverse(body.Bones[ForearmL].Reference.Rotation) * rolled), .5f) *
            body.Bones[elbow].Reference.Rotation);
        var between = JointLimits.Angles(body.Bones[elbow].Reference.Rotation, halfway);
        var rolling = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = pose[ForearmL] with { Rotation = rolled };
            pose[elbow] = pose[elbow] with { Rotation = halfway };
        }, skeleton: body);
        check(Math.Abs(between.X) > 5 && Applied(rolling, Layer(NaturalChecks.Helpers)).Values.SequenceEqual(rolling.Values),
            $"an elbow helper halfway between the upper arm and a rolled forearm stays bit for bit ({between})");
        var flat = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = pose[ForearmL] with { Rotation = rolled };
            pose[elbow] = At(elbow, new(0, 0, between.Z));
        }, skeleton: body);
        var followed = Read(Applied(flat, Layer(NaturalChecks.Helpers)), elbow);
        check(Math.Abs(followed.X - between.X) <= slack && Math.Abs(followed.Y - between.Y) <= slack, $"and one that only bends takes half the forearm's roll ({followed})");

        var wrist = Clip(30, (_, pose) => pose[HelperL] = Turned(HelperL, new(30, 4, -3)), skeleton: body);
        var straight = Read(Applied(wrist, Layer(NaturalChecks.All) with { Bones = ["n_hte_l"] }), HelperL);
        check(Math.Abs(straight.X - 30) < .05f && Math.Abs(straight.Y) <= slack && Math.Abs(straight.Z) <= slack,
            $"a wrist helper the layer lists goes back onto the forearm and keeps its roll ({straight})");
        check(Applied(wrist, Layer(NaturalChecks.All)).Values.SequenceEqual(wrist.Values), "a layer listing no bones leaves the wrist helper, as the wrists");

        check(Applied(trailing, Layer(NaturalChecks.Bends | NaturalChecks.Twist | NaturalChecks.Stretch)).Values.SequenceEqual(trailing.Values),
            "without Helpers on, the helpers stay");
        check(Applied(trailing, Layer(NaturalChecks.All) with { Bones = ["j_ude_b_l"] }).Values.SequenceEqual(trailing.Values), "a helper the layer leaves out stays");
        var half = Read(Applied(trailing, Layer(NaturalChecks.Helpers, .5f)), shoulder);
        check(Math.Abs(half.Y + 8.25f) < .1f && Math.Abs(half.Z - 4.25f) < .1f, $"at strength 50% a helper goes half way ({half})");

        // A skeleton that hangs the shoulder helper from the clavicle: not the bone its rule was measured on.
        var hung = body with { Bones = body.Bones.SetItem(shoulder, body.Bones[shoulder] with { Parent = ClavicleL }) };
        var elsewhere = Clip(30, (_, pose) => pose[shoulder] = At(shoulder, new(20, -16, 8)), skeleton: hung);
        check(Applied(elsewhere, Layer(NaturalChecks.All)).Values.SequenceEqual(elsewhere.Values), "a helper that hangs from another bone stays");

        check(MotionEvaluator.Active(Layer(NaturalChecks.Helpers)) && NaturalJoints.IsHelper("n_hte_r") && !NaturalJoints.IsHelper("j_te_r"),
            "a fix with only Helpers on acts, and the helpers are the three n_h bones");
        check(TimelineWindowViews.NaturalParts.Aggregate(NaturalChecks.None, (ticks, part) => ticks | part.Check) == NaturalChecks.All,
            "every Natural joints check has a tick");
    }

    private static void Marks(Action<bool, string> check)
    {
        var bent = Clip(30, (i, pose) =>
        {
            if (i is >= 10 and <= 14)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
        });
        var reported = new Dictionary<string, NaturalMarks>();
        MotionEvaluator.Apply(bent.Clone(), [Layer(NaturalChecks.All)], naturalMarks: (key, marks) => reported[key] = marks);
        check(reported.TryGetValue("m1", out var found) && found.Spans is [{ Bone: "j_ude_b_l" }], "applying the layers reports the layer's marks by its key");
        var calm = Clip(30, (_, _) => { });
        reported.Clear();
        MotionEvaluator.Apply(calm.Clone(), [Layer(NaturalChecks.All)], naturalMarks: (key, marks) => reported[key] = marks);
        check(reported.TryGetValue("m1", out var none) && none.Spans.IsEmpty, "a clean clip reports no marks");

        var search = new NaturalMarkSearch { Start = action => { action(); return Task.CompletedTask; } };
        var doc = new TimelineDocument(30, 30, null, [], 1) { Motion = [Layer(NaturalChecks.All)] };
        var first = search.Find("decode", bent, doc, gesture: false);
        check(first != null && first["m1"].Spans.Length == 1 && ReferenceEquals(search.Find("decode", bent, doc, gesture: false), first),
            "the search finds the marks once for an unchanged document");
        var edited = doc with { Motion = [Layer(NaturalChecks.Bends)] };
        var again = search.Find("decode", bent, edited, gesture: false);
        check(again != null && !ReferenceEquals(again, first), "an edited layer is searched again");
        check(search.Find("decode", bent, doc, gesture: true) == null && ReferenceEquals(search.Last("decode"), again), "a gesture searches nothing and shows the last marks");
        check(search.Find("decode", bent, new TimelineDocument(30, 30, null, [], 1), gesture: false) is { Count: 0 }, "a document without the layer has no marks");
    }

    private static void Hold(Action<bool, string> check)
    {
        var body = Body();
        var all = Enumerable.Range(0, body.Bones.Length).ToArray();
        bool InRange(MotionClip clip, int bone) => Enumerable.Range(0, clip.Samples).All(i =>
            JointLimits.Excess(JointLimits.For(body, bone)!.Value, JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(i, bone).Rotation), Vector3.Zero) <
            .05f);
        MotionTransform End(MotionClip clip, int i, int bone) => MotionEvaluator.ModelSpace(clip.Skeleton, Pose(clip, i))[bone];
        bool Kept(MotionClip a, MotionClip b, int bone) => Enumerable.Range(0, a.Samples).All(i =>
            Vector3.Distance(End(a, i, bone).Position, End(b, i, bone).Position) < .001f && Degrees(End(a, i, bone).Rotation, End(b, i, bone).Rotation) < .5f);

        // The knee eases from a forward bend through straight to 30° backward at sample 12 and back.
        var kneeBack = Clip(30, (i, pose) => pose[KneeL] = Turned(KneeL, new(0, 0, 30 - 60 * MathF.Max(0, 1 - MathF.Abs(i - 12) / 6f))));
        var footHeld = kneeBack.Clone();
        var footMarks = NaturalJoints.Apply(footHeld, Layer(NaturalChecks.All), all, 29, default);
        check(Kept(footHeld, kneeBack, FootL) && InRange(footHeld, KneeL) && InRange(footHeld, ThighL), "a knee bent backward goes forward and the foot stays where it was");
        check(!footMarks.Spans.IsEmpty && footMarks.Spans.All(span => !span.Moved), "a held foot is not marked as moved");
        var source = MotionEvaluator.ModelSpace(body, Pose(kneeBack, 12));
        var thighSaved = AnimationBakeRules.Changed(kneeBack.Get(12, ThighL), footHeld.Get(12, ThighL));
        check(thighSaved, "the thigh the hold turned counts as changed, so a save gives it a track");

        var first = Enumerable.Range(0, 30).First(i => footHeld.Get(i, KneeL) != kneeBack.Get(i, KneeL) || footHeld.Get(i, ThighL) != kneeBack.Get(i, ThighL));
        Vector3 Side(MotionClip clip, int i)
        {
            var model = MotionEvaluator.ModelSpace(body, Pose(clip, i));
            var (hip, knee, foot) = (model[ThighL].Position, model[KneeL].Position, model[FootL].Position);
            var line = Vector3.Normalize(foot - hip);
            var off = knee - hip - Vector3.Dot(knee - hip, line) * line;
            return off.Length() < 1e-4f ? Vector3.Zero : Vector3.Normalize(off);
        }
        var entry = MathF.Acos(Math.Clamp(Vector3.Dot(Side(footHeld, first - 1), Side(footHeld, first)), -1, 1)) * 180 / MathF.PI;
        check(first > 0 && entry < 2, $"the knee keeps its side where the hold starts ({entry:0.00}° at sample {first})");

        var arm = PinLayers.Chain(body, new MotionPin("j_te_l", Top: "j_ude_a_l"));
        var (local, model) = (Rest(), MotionEvaluator.ModelSpace(body, Rest()));
        local[ForearmL] = Turned(ForearmL, new(0, 0, -60));
        model = MotionEvaluator.ModelSpace(body, local);
        var before = local.ToArray();
        check(NaturalJoints.HoldLimb(body, local, model, arm, model[HandL], NaturalChecks.All) && arm.Bones.All(b => Degrees(local[b].Rotation, before[b].Rotation) < .01f),
            "a hold at the hand's own spot leaves the arm as it is");

        var forearmTwist = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = Turned(ForearmL, new(120, 0, -60));
            pose[HandL] = Turned(HandL, new(-40, 0, 0));
        });
        var handHeld = forearmTwist.Clone();
        NaturalJoints.Apply(handHeld, Layer(NaturalChecks.All), all, 29, default);
        check(Kept(handHeld, forearmTwist, HandL) && InRange(handHeld, ForearmL) && InRange(handHeld, HandL), "an over-twisted forearm comes back and the hand keeps its place and turn");

        var spine = Clip(30, (_, pose) =>
        {
            pose[SpineB] = Turned(SpineB, new(40, 0, 0));
            pose[ForearmL] = Turned(ForearmL, new(0, 0, -60));
        });
        var spineHeld = spine.Clone();
        NaturalJoints.Apply(spineHeld, Layer(NaturalChecks.All), all, 29, default);
        check(InRange(spineHeld, SpineB) && Kept(spineHeld, spine, HandL), "a spine twisted too far comes back and the bent arm keeps the hand in place");

        var thighUp = Clip(30, (_, pose) => pose[ThighL] = Turned(ThighL, new(0, 100, 0)));
        var reached = thighUp.Clone();
        var reachMarks = NaturalJoints.Apply(reached, Layer(NaturalChecks.All), all, 29, default);
        check(InRange(reached, ThighL) && InRange(reached, KneeL) && reachMarks.Spans.Any(span => span.Moved), "a foot out of reach moves, the joints stay in range and the frames are marked");

        var masked = kneeBack.Clone();
        var maskMarks = NaturalJoints.Apply(masked, Layer(NaturalChecks.All), all.Where(b => b != ThighL).ToArray(), 29, default);
        check(Enumerable.Range(0, 30).All(i => masked.Get(i, ThighL) == kneeBack.Get(i, ThighL)) && maskMarks.Spans.Any(span => span.Moved),
            "a hold that needs a bone the layer leaves out lets the foot move and marks it");

        var restFoot = body.Bones[FootL].Reference.Position;
        var longShin = Clip(30, (_, pose) => pose[FootL] = pose[FootL] with { Position = restFoot * 1.06f });
        var shortened = longShin.Clone();
        check(NaturalJoints.Apply(shortened, Layer(NaturalChecks.All), all, 29, default).Spans.Any(span => span.Moved), "a stretch fix that moves the foot is marked as moved");

        var noFoot = body with { Bones = body.Bones.SetItem(FootL, body.Bones[FootL] with { Name = "j_asi_x_l" }) };
        var footless = Clip(30, (_, pose) => pose[KneeL] = Turned(KneeL, new(0, 0, -30)), skeleton: noFoot);
        NaturalJoints.Apply(footless, Layer(NaturalChecks.All), Enumerable.Range(0, noFoot.Bones.Length).ToArray(), 29, default);
        check(JointLimits.Angles(noFoot.Bones[KneeL].Reference.Rotation, footless.Get(5, KneeL).Rotation).Z >= -5.01f, "a leg without a foot bone still has its knee fixed");
    }

    private static MotionTransform[] Pose(MotionClip clip, int sample) => [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(sample, b))];

    private static void Pass(Action<bool, string> check)
    {
        var body = Body();
        var elbow = JointLimits.For(body, ForearmL)!.Value;
        var knee = JointLimits.For(body, KneeL)!.Value;
        float Z(MotionClip clip, int i, int bone) => JointLimits.Angles(body.Bones[bone].Reference.Rotation, clip.Get(i, bone).Rotation).Z;

        var calm = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(10, 0, -60 + i)));
        check(Applied(calm, Layer(NaturalChecks.All)).Values.SequenceEqual(calm.Values), "a clip inside every range comes out bit for bit the same");

        var bent = Clip(30, (i, pose) =>
        {
            if (i is >= 10 and <= 14)
            {
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
                pose[KneeL] = Turned(KneeL, new(0, 0, -30));
            }
        });
        var fixedBent = Applied(bent, Layer(NaturalChecks.All));
        check(Enumerable.Range(0, 30).All(i => Z(fixedBent, i, ForearmL) <= elbow.SwingZ.Hi + .01f), "an elbow bent backward comes back inside its range");
        check(Enumerable.Range(0, 30).All(i => Z(fixedBent, i, KneeL) >= knee.SwingZ.Lo - .01f), "a knee bent backward comes back inside its range");

        var twisted = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(150 + 80f * i / 29, 0, 0)));
        var untwisted = NaturalJoints.Twist(Applied(twisted, Layer(NaturalChecks.All)), ForearmL);
        check(untwisted.All(value => Math.Abs(value - elbow.Twist.Hi) < .5f), $"a twist past 180° stays at the end it went past, with no jump ({untwisted.Min():0.0} to {untwisted.Max():0.0})");

        var bump = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight - 10 + 30 * MathF.Sin(MathF.PI * i / 29))));
        var rounded = Applied(bump, Layer(NaturalChecks.All) with { Bones = ["j_ude_b_l"] });
        float Bend(Func<int, float> at) => Enumerable.Range(1, 28).Max(i => Math.Abs(at(i + 1) - 2 * at(i) + at(i - 1)));
        var soft = Bend(i => Z(rounded, i, ForearmL));
        var hard = Bend(i => Math.Min(Z(bump, i, ForearmL), elbow.SwingZ.Hi));
        check(soft < hard && Enumerable.Range(0, 30).All(i => Z(rounded, i, ForearmL) <= elbow.SwingZ.Hi + .01f),
            $"the correction rounds the corner where the elbow meets its range ({soft:0.00} against {hard:0.00})");

        var restForearm = body.Bones[ForearmL].Reference.Position;
        var stretched = Clip(30, (_, pose) => pose[ForearmL] = pose[ForearmL] with { Position = restForearm * 1.06f });
        var restored = Applied(stretched, Layer(NaturalChecks.All)).Get(15, ForearmL).Position;
        var allowed = Math.Max(NaturalJoints.StretchFraction * restForearm.Length(), NaturalJoints.StretchDistance);
        check(Math.Abs(restored.Length() - (restForearm.Length() + allowed)) < 1e-5f &&
              Vector3.Cross(Vector3.Normalize(restored), Vector3.Normalize(restForearm)).Length() < .01f * MathF.PI / 180,
            "a stretched forearm goes back to its rest length, within float noise, along the same line");

        var both = Clip(30, (_, pose) =>
        {
            pose[ForearmL] = pose[ForearmL] with { Position = restForearm * 1.06f };
            pose[HandL] = Turned(HandL, new(120, 0, 0));
        });
        var bendsOnly = Applied(both, Layer(NaturalChecks.Bends));
        check(bendsOnly.Values.SequenceEqual(both.Values), "with only Bends on, stretch and twist stay");

        var masked = Applied(bent, Layer(NaturalChecks.All) with { Bones = ["j_asi_b_l"] });
        check(Enumerable.Range(0, 30).All(i => masked.Get(i, ForearmL) == bent.Get(i, ForearmL)) && Z(masked, 12, KneeL) >= knee.SwingZ.Lo - .01f,
            "a bone the layer leaves out stays as it is");

        check(Applied(bent, Layer(NaturalChecks.All, 0)).Values.SequenceEqual(bent.Values), "at strength 0 nothing changes");
        var spineTwist = Clip(30, (_, pose) => pose[SpineB] = Turned(SpineB, new(40, 0, 0)));
        var halfSpine = Applied(spineTwist, Layer(NaturalChecks.All, .5f));
        var spineHalf = JointLimits.Angles(body.Bones[SpineB].Reference.Rotation, halfSpine.Get(12, SpineB).Rotation).X;
        check(Math.Abs(spineHalf - 30) < .5f, $"at strength 50% a joint goes half way back to its range ({spineHalf:0.0}°)");

        var late = Clip(30, (i, pose) =>
        {
            if (i is >= 15 and <= 22)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
        });
        var spanned = Applied(late, Layer(NaturalChecks.All, 1, 20, 29));
        check(Enumerable.Range(0, 20).All(i => Enumerable.Range(0, body.Bones.Length).All(b => spanned.Get(i, b) == late.Get(i, b))) &&
              Z(spanned, 21, ForearmL) <= elbow.SwingZ.Hi + .01f, "frames before the layer starts stay as they are");

        var two = Applied(Clip(2, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20))), Layer(NaturalChecks.All));
        check(Z(two, 0, ForearmL) <= elbow.SwingZ.Hi + .01f && Z(two, 1, ForearmL) <= elbow.SwingZ.Hi + .01f, "a two-sample clip is corrected too");

        var seam = Clip(30, (i, pose) =>
        {
            if (i is <= 2 or >= 27)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + (i is 0 or 29 ? 20 : 10)));
        }, loops: true);
        var joined = Applied(seam, Layer(NaturalChecks.All));
        check(Degrees(joined.Get(0, ForearmL).Rotation, joined.Get(29, ForearmL).Rotation) < 1e-3f, "a loop's first and last samples stay the same");

        var zeroLength = body with { Bones = body.Bones.SetItem(IndexBL, body.Bones[IndexBL] with { Reference = body.Bones[IndexBL].Reference with { Position = Vector3.Zero } }) };
        var tip = Clip(30, (_, pose) => pose[IndexBL] = pose[IndexBL] with { Position = new Vector3(.01f, 0, 0) }, skeleton: zeroLength);
        check(Applied(tip, Layer(NaturalChecks.All)).Values.SequenceEqual(tip.Values), "a bone with no rest length is not stretched");

        var marked = Clip(30, (i, pose) =>
        {
            if (i is >= 10 and <= 14)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
        });
        var marks = NaturalJoints.Apply(marked, Layer(NaturalChecks.Bends), Enumerable.Range(0, body.Bones.Length).ToArray(), 29, default);
        check(marks.Spans is [{ Moved: false, Bone: "j_ude_b_l" } span] && span.First <= 10 && span.Last >= 14 && Math.Abs(span.Degrees - 20) < .5f,
            $"the changed frames make one mark naming the elbow ({string.Join("; ", marks.Spans)})");
        check(NaturalJoints.Apply(calm.Clone(), Layer(NaturalChecks.All), Enumerable.Range(0, body.Bones.Length).ToArray(), 29, default).Spans.IsEmpty,
            "a clean clip has no marks");
    }

    private static MotionClip Applied(MotionClip source, MotionLayer layer)
    {
        var clip = source.Clone();
        MotionEvaluator.Apply(clip, [layer]);
        return clip;
    }

    private static void Model(Action<bool, string> check, Action<Action, string> reject)
    {
        check(!MotionEvaluator.Active(Layer(NaturalChecks.None)) && MotionEvaluator.Active(Layer(NaturalChecks.Bends)), "a Natural joints fix acts only with a check on");
        reject(() => MotionEvaluator.Validate([Layer(NaturalChecks.None) with { Fix = new MotionFix(MotionFixKind.SmoothJitter, Checks: NaturalChecks.Bends) }]),
            "another fix can't have Natural joints checks");
        MotionEvaluator.Validate([Layer(NaturalChecks.All)]);
        check(!MotionEdits.Same(Layer(NaturalChecks.Bends), Layer(NaturalChecks.Twist)) && MotionEdits.Same(Layer(NaturalChecks.Bends), Layer(NaturalChecks.Bends)),
            "layers with other checks are not the same");

        var temp = Path.Combine(Path.GetTempPath(), "ie-natural-joints-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var resource = new AnimationResource("chara/human/c0801/animation/a0001/bt_common/emote/pose06_start.pap", "pose06_start.pap", "hash");
            var clip = new AnimationClip(resource.GamePath, "start", 0, 0, 42, "chara/test.sklb");
            var capture = new AnimationCapture("clip", 1, 1, Guid.NewGuid(), "Test", "Idle", clip, null, [resource.GamePath], [resource], DateTime.UtcNow, true);
            var layer = Layer(NaturalChecks.Bends | NaturalChecks.Stretch);
            var request = new AnimationBakeRequest(Guid.NewGuid(), capture, AnimationDestination.NewMod, "Motion", false, AnimationOperation.EditTimeline,
                Timeline: new AnimationTimelineEdit(true, 0, null, [layer]));
            new AnimationJournalStore(temp).Save(new AnimationEditJournal { Id = request.Id, Request = AnimationCommitService.RecoveryRequest(request) });
            var loaded = new AnimationJournalStore(temp).Load().Single().Request.Timeline!.Motion.Single();
            check(MotionEdits.Same(loaded, layer) && loaded.Fix is { Kind: MotionFixKind.NaturalJoints, Checks: NaturalChecks.Bends | NaturalChecks.Stretch },
                "a journal keeps a Natural joints fix and its checks");
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    /// <summary>A Natural joints fix over the whole of a 30-frame clip, at <paramref name="amount"/>.</summary>
    internal static MotionLayer Layer(NaturalChecks checks, float amount = 1, int start = 0, int end = 30) =>
        new("m1", MotionLayerKind.Fix, "Natural joints", start, end, 0, 0, amount, PoseComponents.Rotation | PoseComponents.Position,
            MotionInterpolation.Smooth, Fix: new MotionFix(MotionFixKind.NaturalJoints, Checks: checks));

    private static void Survey(Action<bool, string> check)
    {
        var clean = NaturalJoints.Survey(Clip(30, (_, _) => { }), NaturalChecks.All);
        check(clean.Length > 0 && clean.All(bone => bone.Outside == 0 && bone.Samples == 30), "a clip at rest has no joint past its range");

        var bent = NaturalJoints.Survey(Clip(30, (i, pose) =>
        {
            if (i is >= 10 and <= 14)
                pose[ForearmL] = Turned(ForearmL, new(0, 0, ElbowStraight + 20));
        }), NaturalChecks.All);
        var elbow = bent.Single(bone => bone.Bone == "j_ude_b_l");
        check(elbow.Outside == 5 && Math.Abs(elbow.MaxDegrees - 20) < .1f, $"an elbow bent backward on five samples reads 20° past ({elbow.Outside}, {elbow.MaxDegrees:0.00})");
        check(bent.Where(bone => bone.Bone != "j_ude_b_l").All(bone => bone.Outside == 0), "only the bent elbow reads past its range");
    }

    private static void Twist(Action<bool, string> check)
    {
        var rising = Clip(30, (i, pose) => pose[ForearmL] = Turned(ForearmL, new(150 + 80f * i / 29, 0, 0)));
        var twist = NaturalJoints.Twist(rising, ForearmL);
        var steps = twist.Zip(twist.Skip(1), (a, b) => b - a).ToArray();
        check(steps.All(step => step > 0 && step < 10) && Math.Abs(twist[^1] - 230) < .1f,
            $"a twist past 180° reads on along time, with no jump ({twist[0]:0.0} to {twist[^1]:0.0})");

        var held = Clip(30, (_, pose) => pose[ForearmL] = Turned(ForearmL, new(200, 0, 0)), loops: true);
        check(NaturalJoints.Twist(held, ForearmL).All(value => Math.Abs(value + 160) < .1f), "a constant 200° twist reads -160 the short way, across the loop too");
    }

    private static void Stretch(Action<bool, string> check)
    {
        var bone = new Vector3(.1f, 0, 0);
        check(NaturalJoints.StretchOf(bone * 1.004f, bone) == 0, "0.4 percent longer is within the threshold");
        var small = new Vector3(.05f, 0, 0);
        check(NaturalJoints.StretchOf(small + new Vector3(.0004f, 0, 0), small) == 0, "0.4 mm longer on a 5 cm bone is within the threshold");
        check(Math.Abs(NaturalJoints.StretchOf(bone * 1.06f, bone) - .06f) < 1e-4f, "6 percent longer reads 0.06");
        check(NaturalJoints.StretchOf(new Vector3(.01f, 0, 0), Vector3.Zero) == 0, "a bone with no rest length is never stretched");
    }

    /// <summary>The elbow's straight end in the body: its rest bend, 12.6°.</summary>
    internal const float ElbowStraight = 12.6f;

    /// <summary><paramref name="bone"/> at its rest place, turned by (twist, swing Y, swing Z) degrees from its rest turn.</summary>
    internal static MotionTransform Turned(int bone, Vector3 angles)
    {
        var rest = Body().Bones[bone].Reference;
        return new MotionTransform(rest.Position, JointLimits.FromAngles(rest.Rotation, angles), rest.Scale);
    }

    /// <summary>A clip of <paramref name="samples"/> samples, one a frame, on the body at rest, each pose changed by <paramref name="pose"/>.</summary>
    internal static MotionClip Clip(int samples, Action<int, MotionTransform[]> pose, bool loops = false, SkeletonDescription? skeleton = null)
    {
        skeleton ??= Body();
        var clip = new MotionClip(skeleton, (samples - 1) / (float)TimelineDocument.Fps, samples) { Loops = loops };
        for (var i = 0; i < samples; i++)
        {
            var at = Rest(skeleton);
            pose(i, at);
            for (var b = 0; b < at.Length; b++)
                clip.Set(i, b, at[b]);
        }
        return clip;
    }
}
