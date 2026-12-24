using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// One bone's reading in <see cref="NaturalJoints.Survey"/>: of its <paramref name="Samples"/>, how many are past its range or
/// stretched (<paramref name="Outside"/>), the most degrees past in all its axes and the most stretch, as a fraction of its rest length.
/// </summary>
internal readonly record struct NaturalBoneSurvey(string Bone, int Samples, int Outside, float MaxDegrees, float MaxStretch);

/// <summary>
/// A run of timeline frames <paramref name="First"/> to <paramref name="Last"/> a Natural joints fix changed, with its worst bone:
/// the degrees it was past its range and its stretch. <paramref name="Moved"/> when a hand or foot could not stay where it was.
/// <paramref name="Partner"/> when the bone is a Fix clipping layer's partner's.
/// </summary>
internal readonly record struct NaturalSpan(int First, int Last, bool Moved, string Bone, float Degrees, float Stretch, bool Partner = false);

/// <summary>What a Natural joints fix changed, frame runs in order.</summary>
internal sealed record NaturalMarks(ImmutableArray<NaturalSpan> Spans)
{
    public static readonly NaturalMarks None = new(ImmutableArray<NaturalSpan>.Empty);
}

/// <summary>
/// The Natural joints fix: joints past their human ranges (<see cref="JointLimits"/>, read without the start a drag widens them
/// to) and bones away from their rest length. Pure.
/// </summary>
internal static class NaturalJoints
{
    /// <summary>A bone counts as stretched past the larger of these: a share of its rest length, and a distance.</summary>
    public const float StretchFraction = .005f, StretchDistance = .0005f;

    /// <summary>How near a held hand or foot stays to where it was: metres and degrees.</summary>
    public const float HeldDistance = .001f, HeldDegrees = .5f;

    // No margins (user ruling 2026-11-17): a joint past its range goes back to the range's edge, a bone off its rest length by more
    // than StretchFraction and StretchDistance goes back to that.

    /// <summary>A twist further than this past its range is a spin the clip means (a dance turning the body): the fix leaves that bone's twist.</summary>
    public const float Spin = 180;

    // The wrists and fingers, which the fix leaves alone unless the layer lists them (user ruling 2026-11-15).
    private static readonly string[] Hands = ["j_te_", "j_hito_", "j_oya_", "j_naka_", "j_kusu_", "j_ko_", "iv_"];

    /// <summary>Whether <paramref name="name"/> is a wrist or a finger, which a layer listing no bones leaves alone.</summary>
    public static bool IsHand(string name) => Hands.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    // The neck and head take the vanilla emotes' extremes (Knowledge Vault, Arm and Leg Joint Ranges), tighter than the shared ranges
    // Turn with IK reaches with, and count their axes together (Reach): a head turned, tilted and tipped back at once, each just
    // inside its range, is past it as a whole (user rulings 2026-11-17).
    private static readonly Dictionary<string, JointLimit> Tighter = new(StringComparer.Ordinal)
    {
        ["j_kubi"] = new(new(-37, 42), new(-35, 37), new(-45, 33)),
        ["j_kao"] = new(new(-13, 12), new(-33, 28), new(-46, 25)),
    };

    // The clavicles twist only as far as the vanilla emotes do (Knowledge Vault, Arm and Leg Joint Ranges: right -3.7..4.6, the left
    // mirrored), far tighter than Turn with IK's shared range: a sit pose's clavicles twisted 17° read as in range (user ruling 2026-12-02).
    private static readonly JointRange ClavicleTwist = new(-4.6f, 4.6f);

    // The forearm bends only on its hinge: game-made clips never swing it sideways (Knowledge Vault, Arm and Leg Joint Ranges, 198
    // clips of six races, 2026-12-09), where Turn with IK's shared range lets it swing -55..40°. The slack is for their compression
    // noise. A clip whose elbow bends sideways goes back onto the hinge, and the hold keeps its hand.
    private static readonly JointRange ForearmSideSwing = new(-.5f, .5f);

    /// <summary>
    /// <paramref name="bone"/>'s range for this fix: <see cref="JointLimits.For"/>, but the neck's, head's and clavicles' twist tighter
    /// and the forearm's side swing none; null for a bone that turns freely.
    /// </summary>
    public static JointLimit? Limit(SkeletonDescription skeleton, int bone)
    {
        var name = skeleton.Bones[bone].Name;
        if (Tighter.TryGetValue(name, out var tight))
            return tight;
        if (JointLimits.For(skeleton, bone) is not { } shared)
            return null;
        return name switch
        {
            "j_sako_l" or "j_sako_r" => shared with { Twist = ClavicleTwist },
            "j_ude_b_l" or "j_ude_b_r" => shared with { SwingY = ForearmSideSwing },
            _ => shared,
        };
    }

    // The head against the chest, as (pitch: the face up, turn: toward +X, tilt) in degrees (HeadAngles), counted
    // together: the vanilla emotes' extremes (survey 2026-11-17, 39 clips on the Miqo'te player, Lying in bed left out).
    private static readonly JointLimit HeadOnChest = new(new(-53.8f, 60.1f), new(-72.9f, 75.4f), new(-36.7f, 33.1f));

    // The head's share of a correction against the chest, about the character's side, up and forward axes: as in a human neck, the
    // joints under the skull take about a third of a nod, half of a turn and about 5° of a 40° tilt; the neck takes the rest (user
    // ruling 2026-11-17).
    private static readonly Vector3 HeadShare = new(1 / 3f, 1 / 2f, 1 / 8f);
    private const string Chest = "j_sebo_c", Neck = "j_kubi", Head = "j_kao";

    // The arm's helper bones, each with the bone it hangs from, as game-made clips hold them (Knowledge Vault, Arm and Leg Joint
    // Ranges, 22 dances and 6 other clips, 2026-12-09): the shoulder and wrist helpers only ever twist, and the elbow helper bends
    // by half of the forearm's bend from rest the other way. That is halfway between the upper arm and the forearm, and where it is
    // held when the forearm rolls as well (theirs never does).
    private const string ElbowHelper = "n_hhiji", WristHelper = "n_hte";
    private static readonly (string Helper, string Parent)[] Helpers = [("n_hkata", "j_ude_a"), (ElbowHelper, "j_ude_b"), (WristHelper, "j_ude_b")];
    private static readonly HashSet<string> HelperNames = [.. Helpers.SelectMany(helper => new[] { helper.Helper + "_l", helper.Helper + "_r" })];

    /// <summary>
    /// How far a helper may sit off its place before the fix moves it, in degrees: on an axis game-made clips never turn it on (their
    /// compression leaves 0.1°), and off its half of the elbow's bend (theirs stays within 5° in all but one of 28 clips, and within
    /// 2.3° on 99 of 100 samples).
    /// </summary>
    public const float HelperSlack = .5f, HelperBendSlack = 5;

    /// <summary>Whether <paramref name="name"/> is one of the arm's helper bones, which the Helpers check holds to their joint.</summary>
    public static bool IsHelper(string name) => HelperNames.Contains(name);

    // Degrees past a range below this are float noise.
    private const float Inside = 1e-3f;

    // How far apart in degrees the head's turns at a loop's two ends may be and still count as the same moment: compression moves them a little.
    private const float SeamDegrees = .5f;

    /// <summary>
    /// <paramref name="bone"/>'s twist about its own X in degrees at each sample, read along time: sample 0 the short way round,
    /// each later one the value nearest the sample before it, so a twist past 180° reads on instead of jumping to the other side.
    /// </summary>
    public static float[] Twist(MotionClip clip, int bone)
    {
        var rest = clip.Skeleton.Bones[bone].Reference.Rotation;
        var hips = HipsBeside(clip.Skeleton, bone);
        var twist = new float[clip.Samples];
        for (var i = 0; i < clip.Samples; i++)
        {
            var value = JointLimits.Angles(rest, Seen(clip, i, bone, hips)).X;
            if (i > 0)
                value += 360 * MathF.Round((twist[i - 1] - value) / 360);
            twist[i] = value;
        }
        return twist;
    }

    /// <summary>
    /// The hips beside <paramref name="bone"/> when it is the lower spine: both hang from the body bone, so the spine is read against
    /// the part of the hips' turn it shares (<see cref="Facing"/>); -1 for any other bone.
    /// </summary>
    private static int HipsBeside(SkeletonDescription skeleton, int bone)
    {
        if (skeleton.Bones[bone].Name != HipSolver.BackBase)
            return -1;
        for (var b = 0; b < skeleton.Bones.Length; b++)
            if (skeleton.Bones[b].Name == PinChains.Hips && skeleton.Bones[b].Parent == skeleton.Bones[bone].Parent)
                return b;
        return -1;
    }

    /// <summary>
    /// The part of the hips' turn from their rest at sample <paramref name="i"/>, in their parent's space, that the lower spine
    /// <paramref name="bone"/> shares, which its reading leaves out: the hips' heading about the spine's rest length whole, so a pelvis
    /// keyed half round is no twisted spine; of their tilt, as far along it as the spine's own turn goes, none to all, so a body laid
    /// on its back is no bent spine and neither is a pelvis tilted under an upright torso, as a dance has it (review 2026-11-19).
    /// Identity without <paramref name="hips"/>.
    /// </summary>
    private static Quaternion Facing(MotionClip clip, int i, int bone, int hips)
    {
        if (hips < 0)
            return Quaternion.Identity;
        var whole = Quaternion.Normalize(clip.Get(i, hips).Rotation * Quaternion.Inverse(Quaternion.Normalize(clip.Skeleton.Bones[hips].Reference.Rotation)));
        var rest = Quaternion.Normalize(clip.Skeleton.Bones[bone].Reference.Rotation);
        var heading = MotionFixes.Twist(whole, Vector3.Normalize(Vector3.Transform(Vector3.UnitX, rest)));
        var tilt = Quaternion.Normalize(whole * Quaternion.Inverse(heading));
        if (tilt.W < 0)
            tilt = -tilt;
        var half = MathF.Acos(Math.Min(1, tilt.W));
        if (half < 1e-6f)
            return heading;
        // The spine's own turn from its rest, without the heading: the point on the tilt's way from none to all nearest it.
        var own = Quaternion.Normalize(clip.Get(i, bone).Rotation * Quaternion.Inverse(rest) * Quaternion.Inverse(heading));
        if (own.W < 0)
            own = -own;
        var axis = new Vector3(tilt.X, tilt.Y, tilt.Z) / MathF.Sin(half);
        var shared = Math.Clamp(MathF.Atan2(Vector3.Dot(new Vector3(own.X, own.Y, own.Z), axis), own.W) / half, 0, 1);
        return Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, tilt, shared) * heading);
    }

    /// <summary><paramref name="bone"/>'s local turn at sample <paramref name="i"/> as the fix reads it: without the <see cref="Facing"/> of <paramref name="hips"/>.</summary>
    private static Quaternion Seen(MotionClip clip, int i, int bone, int hips) =>
        hips < 0 ? clip.Get(i, bone).Rotation : Quaternion.Inverse(Facing(clip, i, bone, hips)) * clip.Get(i, bone).Rotation;

    /// <summary>How far <paramref name="local"/>'s length is from <paramref name="rest"/>'s, as a share of the rest length; 0 within the threshold or for a bone with no rest length.</summary>
    public static float StretchOf(Vector3 local, Vector3 rest)
    {
        var length = rest.Length();
        if (length < 1e-6f)
            return 0;
        var off = MathF.Abs(local.Length() - length);
        return off <= Math.Max(StretchFraction * length, StretchDistance) ? 0 : off / length;
    }

    /// <summary>Each bone with a range: how many of <paramref name="clip"/>'s samples have it past its range or stretched, for the <paramref name="checks"/> asked.</summary>
    public static ImmutableArray<NaturalBoneSurvey> Survey(MotionClip clip, NaturalChecks checks)
    {
        var result = ImmutableArray.CreateBuilder<NaturalBoneSurvey>();
        for (var b = 0; b < clip.Bones; b++)
        {
            if (Limit(clip.Skeleton, b) is not { } limit)
                continue;
            var rest = clip.Skeleton.Bones[b].Reference;
            var twist = Twist(clip, b);
            var hips = HipsBeside(clip.Skeleton, b);
            var (outside, most, stretched) = (0, 0f, 0f);
            for (var i = 0; i < clip.Samples; i++)
            {
                var local = clip.Get(i, b);
                var degrees = Past(limit, Angles(rest.Rotation, Seen(clip, i, b, hips), twist[i]), checks, Together(clip.Skeleton, b));
                var stretch = checks.HasFlag(NaturalChecks.Stretch) ? StretchOf(local.Position, rest.Position) : 0;
                if (degrees > Inside || stretch > 0)
                    outside++;
                most = Math.Max(most, degrees);
                stretched = Math.Max(stretched, stretch);
            }
            result.Add(new NaturalBoneSurvey(clip.Skeleton.Bones[b].Name, clip.Samples, outside, most, stretched));
        }
        return result.ToImmutable();
    }

    /// <summary>How many samples either side of a corrected one the correction blends over, so the motion has no corner where it meets a range.</summary>
    public const int Window = 4;

    /// <summary>
    /// The fix on <paramref name="clip"/> over <paramref name="bones"/> (those with a range), by <paramref name="layer"/>'s weight
    /// (<see cref="MotionEvaluator.Weight"/>): each axis its checks look at goes back inside its range, blended over <see cref="Window"/>
    /// samples around each correction; with Stretch, each bone goes back to within <see cref="StretchFraction"/> and
    /// <see cref="StretchDistance"/> of its rest length along the same line; an elbow helper the layer allows follows its turned
    /// forearm (<see cref="ElbowFollow"/>), whichever checks are on; then the head against the chest (<see cref="HeadOnChest"/>);
    /// then, with Helpers, the arm's helper bones onto their joints (<see cref="HoldHelpers"/>).
    /// A joint inside its range is left bit for bit, and so are wrists, their helpers and fingers when the layer lists no bones. Returns
    /// the frames it changed.
    /// </summary>
    public static NaturalMarks Apply(MotionClip clip, MotionLayer layer, IReadOnlyCollection<int> bones, float end, CancellationToken token)
    {
        var checks = layer.Fix?.Checks ?? NaturalChecks.None;
        var weights = new float[clip.Samples];
        for (var i = 0; i < clip.Samples; i++)
            weights[i] = MotionEvaluator.Weight(layer, clip.Frame(i), end);
        var fixes = new List<BoneFix>();
        var listed = !layer.Bones.IsDefaultOrEmpty;
        foreach (var b in bones.Order())
        {
            token.ThrowIfCancellationRequested();
            if (!listed && IsHand(clip.Skeleton.Bones[b].Name))
                continue;
            if (Limit(clip.Skeleton, b) is { } limit && Correct(clip, b, limit, checks) is { } fix)
                fixes.Add(fix);
        }

        var skeleton = clip.Skeleton;
        var allowed = bones as IReadOnlySet<int> ?? bones.ToHashSet();
        var limbs = Limbs(skeleton, allowed);
        var elbows = Elbows(skeleton, allowed);
        var worst = new (string Bone, float Degrees, float Stretch)?[clip.Samples];
        var moved = new bool[clip.Samples];
        // One sample's poses, refilled for each corrected one: this call's own, so bakes on two threads never share them.
        MotionTransform[] Buffer() => new MotionTransform[clip.Bones];
        MotionTransform[] source = Buffer(), local = Buffer(), kept = Buffer(), unstretched = Buffer(), targets = Buffer(), model = Buffer();
        // Read only for the fixes that change the sample, which write theirs first; the others' are left from samples before.
        var turns = new Quaternion[fixes.Count];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            if (weights[i] <= 0 || !fixes.Any(fix => fix.Changes(i)))
                continue;
            for (var b = 0; b < source.Length; b++)
                source[b] = clip.Get(i, b);
            source.CopyTo(local, 0);
            // The weight goes onto the corrections themselves, in angles: a slerp afterwards would take a correction past 180° the
            // short way round, and the hold below then keeps the hand or foot exact at any strength.
            for (var f = 0; f < fixes.Count; f++)
            {
                var fix = fixes[f];
                if (!fix.Changes(i))
                    continue;
                (var position, turns[f]) = fix.At(i, source[fix.Bone], weights[i]);
                local[fix.Bone] = local[fix.Bone] with { Position = position };
                if (worst[i] is not { } was || fix.Past[i] > was.Degrees || fix.Past[i] == was.Degrees && fix.Stretch[i] > was.Stretch)
                    worst[i] = (skeleton.Bones[fix.Bone].Name, fix.Past[i], fix.Stretch[i]);
            }
            // Hands and feet hold where the stretch fix left them: a limb back at its rest length can't also keep its old reach.
            MotionEvaluator.ModelSpace(skeleton, source, unstretched);
            MotionEvaluator.ModelSpace(skeleton, local, targets);
            for (var f = 0; f < fixes.Count; f++)
                if (fixes[f].Changes(i))
                    local[fixes[f].Bone] = local[fixes[f].Bone] with { Rotation = turns[f] };
            MotionEvaluator.ModelSpace(skeleton, local, model);
            foreach (var limb in limbs)
            {
                var tip = limb.Chain.End;
                moved[i] |= Off(unstretched[tip], targets[tip]);
                if (!Off(model[tip], targets[tip]))
                    continue;
                if (!limb.Held)
                {
                    moved[i] = true;
                    continue;
                }
                local.CopyTo(kept, 0);
                // Out of reach within the ranges, the limb keeps the hold's last try, the nearest it came with its joints in range,
                // so the hand or foot moves as little as it must and its neighbours' holds don't jump away from it.
                if (HoldLimb(skeleton, local, model, limb.Chain, targets[tip], checks))
                    continue;
                moved[i] = true;
                if (limb.Chain.Bones.Append(tip).All(b => Finite(local[b])))
                    continue;
                kept.CopyTo(local, 0);
                MotionEvaluator.ModelSpace(skeleton, local, model);
            }
            // The elbow helpers keep their place against their forearms, whatever turned them.
            foreach (var (forearm, helper) in elbows)
                if (local[forearm].Rotation != source[forearm].Rotation)
                    local[helper] = local[helper] with
                    {
                        Rotation = ElbowFollow(skeleton.Bones[forearm].Reference.Rotation, skeleton.Bones[helper].Reference.Rotation,
                            source[forearm].Rotation, local[forearm].Rotation, source[helper].Rotation),
                    };
            for (var b = 0; b < local.Length; b++)
                if (local[b] != source[b])
                    clip.Set(i, b, local[b]);
        }
        if (checks.HasFlag(NaturalChecks.Bends) || checks.HasFlag(NaturalChecks.Twist))
            HoldHead(clip, weights, allowed, checks, worst, token);
        if (checks.HasFlag(NaturalChecks.Helpers))
            HoldHelpers(clip, weights, allowed, listed, worst, token);
        return Spans(clip, worst, moved);
    }

    /// <summary>
    /// Brings the arm's helper bones back to how game-made clips hold them (<see cref="Helpers"/>), after the joints' own fixes: the
    /// shoulder and wrist helpers lose their swing and keep their twist; the elbow helper goes halfway between the upper arm and the
    /// forearm as the fixes left them, half of the forearm's turn from rest back. Each goes to the nearest place within
    /// <see cref="HelperSlack"/> and, for the elbow's bend, <see cref="HelperBendSlack"/>, by the layer's weight, so a helper already
    /// there stays bit for bit. Only helpers the layer allows that hang from their joint's bone, and the wrist helper only when the
    /// layer lists bones (<paramref name="listed"/>), as the wrists. A mark goes on the helper, where no joint has one.
    /// </summary>
    private static void HoldHelpers(MotionClip clip, float[] weights, IReadOnlySet<int> allowed, bool listed,
        (string Bone, float Degrees, float Stretch)?[] worst, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        foreach (var (name, above) in Helpers)
            foreach (var side in new[] { "_l", "_r" })
            {
                token.ThrowIfCancellationRequested();
                if (name == WristHelper && !listed || !index.TryGetValue(name + side, out var helper) || !allowed.Contains(helper) ||
                    !index.TryGetValue(above + side, out var parent) || skeleton.Bones[helper].Parent != parent)
                    continue;
                var (rest, parentRest, halfway) = (skeleton.Bones[helper].Reference.Rotation, skeleton.Bones[parent].Reference.Rotation, name == ElbowHelper);
                for (var i = 0; i < clip.Samples; i++)
                {
                    if (weights[i] <= 0)
                        continue;
                    var local = clip.Get(i, helper);
                    var at = JointLimits.Angles(rest, local.Rotation);
                    var want = halfway ? JointLimits.Angles(rest, Halfway(parentRest, rest, clip.Get(i, parent).Rotation)) : at with { Y = 0, Z = 0 };
                    var slack = new Vector3(HelperSlack, HelperSlack, halfway ? HelperBendSlack : HelperSlack);
                    var to = Vector3.Clamp(at, want - slack, want + slack);
                    var past = Vector3.Distance(at, to);
                    if (past <= Inside)
                        continue;
                    clip.Set(i, helper, local with { Rotation = JointLimits.FromAngles(rest, Vector3.Lerp(at, to, Math.Min(weights[i], 1))) });
                    if (worst[i] is not { } was || IsHelper(was.Bone) && past > was.Degrees)
                        worst[i] = (skeleton.Bones[helper].Name, past, 0);
                }
            }
    }

    /// <summary>
    /// The elbow helper's local turn halfway between the upper arm and <paramref name="forearm"/> (its local turn): half of the
    /// forearm's turn from <paramref name="forearmRest"/>, back, on <paramref name="helperRest"/>.
    /// </summary>
    private static Quaternion Halfway(Quaternion forearmRest, Quaternion helperRest, Quaternion forearm) =>
        MotionEvaluator.Pow(Quaternion.Inverse(forearm) * forearmRest, .5f) * helperRest;

    /// <summary>
    /// The elbow helper's local turn <paramref name="helper"/> after its forearm turned from <paramref name="before"/> to
    /// <paramref name="after"/> (local turns): it keeps its place against halfway between the upper arm and the forearm
    /// (<see cref="Halfway"/>), so a helper halfway stays halfway and one off it stays as far off.
    /// </summary>
    internal static Quaternion ElbowFollow(Quaternion forearmRest, Quaternion helperRest, Quaternion before, Quaternion after, Quaternion helper)
    {
        var (rest, own) = (Quaternion.Normalize(forearmRest), Quaternion.Normalize(helperRest));
        return Quaternion.Normalize(Halfway(rest, own, Quaternion.Normalize(after)) * Quaternion.Inverse(Halfway(rest, own, Quaternion.Normalize(before))) *
                                    Quaternion.Normalize(helper));
    }

    /// <summary>Each arm's forearm with the elbow helper that hangs from it, where the layer allows the helper.</summary>
    private static List<(int Forearm, int Helper)> Elbows(SkeletonDescription skeleton, IReadOnlySet<int> allowed)
    {
        var index = MotionEvaluator.Index(skeleton);
        var elbows = new List<(int, int)>();
        foreach (var side in new[] { "_l", "_r" })
            if (index.TryGetValue("j_ude_b" + side, out var forearm) && index.TryGetValue(ElbowHelper + side, out var helper) &&
                skeleton.Bones[helper].Parent == forearm && allowed.Contains(helper))
                elbows.Add((forearm, helper));
        return elbows;
    }

    /// <summary>
    /// The head's turn against the chest as (pitch, turn, tilt) in degrees: the face's rise and its heading off the chest's forward
    /// (the character faces +Z, Y up), and how far the head's top leans sideways. Both turns are from each bone's rest in model space.
    /// </summary>
    private static Vector3 HeadAngles(Quaternion chest, Quaternion head)
    {
        var turn = Quaternion.Normalize(Quaternion.Inverse(chest) * head);
        var (face, up) = (Vector3.Transform(Vector3.UnitZ, turn), Vector3.Transform(Vector3.UnitY, turn));
        return new Vector3(MathF.Asin(Math.Clamp(face.Y, -1, 1)), MathF.Atan2(face.X, face.Z), MathF.Atan2(-up.X, up.Y)) * (180 / MathF.PI);
    }

    /// <summary><paramref name="turn"/> as a rotation vector: its axis, as long as its angle in radians.</summary>
    private static Vector3 Vector(Quaternion turn)
    {
        turn = Quaternion.Normalize(turn.W < 0 ? -turn : turn);
        var half = MathF.Acos(Math.Min(1, turn.W));
        var sin = MathF.Sin(half);
        return sin < 1e-7f ? Vector3.Zero : new Vector3(turn.X, turn.Y, turn.Z) * (2 * half / sin);
    }

    /// <summary>The turn whose rotation vector is <paramref name="vector"/>.</summary>
    private static Quaternion Turn(Vector3 vector) =>
        vector.LengthSquared() < 1e-14f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.Normalize(vector), vector.Length());

    /// <summary>
    /// Brings the head back inside <see cref="HeadOnChest"/> against the chest, after the joints' own fixes: past it, the head's turn
    /// against the chest shrinks toward none, onto the limit's edge, eased over <see cref="Window"/> samples either side and split
    /// between the neck and the head by <see cref="HeadShare"/> (only the one the layer allows, when it leaves out the other). Only the
    /// axes <paramref name="checks"/> look at count: the turn for Twist, the pitch and the tilt for Bends. Marks go on the head.
    /// </summary>
    private static void HoldHead(MotionClip clip, float[] weights, IReadOnlySet<int> allowed, NaturalChecks checks,
        (string Bone, float Degrees, float Stretch)?[] worst, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        if (!index.TryGetValue(Chest, out var chest) || !index.TryGetValue(Neck, out var neck) || !index.TryGetValue(Head, out var head) ||
            skeleton.Bones[head].Parent != neck || skeleton.Bones[neck].Parent != chest)
            return;
        var (turnNeck, turnHead) = (allowed.Contains(neck), allowed.Contains(head));
        if (!turnNeck && !turnHead)
            return;
        var rest = MotionEvaluator.ModelSpace(skeleton, [.. skeleton.Bones.Select(b => new MotionTransform(b.Reference.Position, b.Reference.Rotation, Vector3.One))]);
        // HeadOnChest is (pitch, turn, tilt): Twist looks at the turn, Bends at the pitch and the tilt.
        var (twisting, bending) = (checks.HasFlag(NaturalChecks.Twist) ? 1f : 0, checks.HasFlag(NaturalChecks.Bends) ? 1f : 0);
        var looked = new Vector3(bending, twisting, bending);
        float HeadReach(Quaternion turn) => Reach(HeadOnChest, HeadAngles(Quaternion.Identity, turn) * looked, true, true);
        var n = clip.Samples;
        var pose = new MotionTransform[clip.Bones];
        // Each sample's chest and neck in model space, read once: the samples' poses aren't kept.
        var chestModels = new Quaternion[n];
        var neckModels = new Quaternion[n];
        var turns = new Quaternion[n];
        var chests = new Quaternion[n];
        // How far each sample's head turn against the chest may go, as a share of it: 1 inside the limit.
        var share = new float[n];
        for (var i = 0; i < n; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b < pose.Length; b++)
                pose[b] = clip.Get(i, b);
            var model = MotionEvaluator.ModelSpace(skeleton, pose);
            (chestModels[i], neckModels[i]) = (model[chest].Rotation, model[neck].Rotation);
            chests[i] = Quaternion.Normalize(model[chest].Rotation * Quaternion.Inverse(rest[chest].Rotation));
            var turn = Quaternion.Normalize(Quaternion.Inverse(chests[i]) * model[head].Rotation * Quaternion.Inverse(rest[head].Rotation));
            turns[i] = turn.W < 0 ? -turn : turn;
            share[i] = 1;
            if (HeadReach(turns[i]) <= 1)
                continue;
            var (lo, hi) = (0f, 1f);
            for (var step = 0; step < 24; step++)
            {
                var mid = (lo + hi) / 2;
                if (HeadReach(Quaternion.Slerp(Quaternion.Identity, turns[i], mid)) <= 1)
                    lo = mid;
                else
                    hi = mid;
            }
            share[i] = lo;
        }
        // A loop eases across its seam, as in Axis: its last sample is its first again.
        var period = clip.Loops && n > 2 &&
            2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(turns[0], turns[n - 1])), 0, 1)) * 180 / MathF.PI <= SeamDegrees ? n - 1 : 0;
        int? At(int j) => j >= 0 && j < n ? j : period > 0 ? ((j % period) + period) % period : null;
        for (var i = 0; i < n; i++)
        {
            // The deepest pull of any sample within the window, easing off with distance, so the head never jumps.
            var eased = 1f;
            for (var d = -Window; d <= Window; d++)
                if (At(i + d) is { } j)
                    eased = Math.Min(eased, 1 - (1 - share[j]) * Kernel(Math.Abs(d)));
            var keep = 1 - (1 - eased) * Math.Min(weights[i], 1);
            if (keep >= 1 - 1e-6f)
                continue;
            var kept = Quaternion.Slerp(Quaternion.Identity, turns[i], keep);
            var target = chests[i] * kept * rest[head].Rotation;
            // The pull against the chest, its head part by axis and the neck's the rest: the neck turns first, the head after it.
            var pull = Quaternion.Normalize(kept * Quaternion.Inverse(turns[i]));
            var headPart = turnHead && turnNeck ? Turn(Vector(pull) * HeadShare) : turnHead ? pull : Quaternion.Identity;
            var neckPull = Quaternion.Normalize(chests[i] * Quaternion.Inverse(headPart) * pull * Quaternion.Inverse(chests[i]));
            var neckModel = turnNeck ? Quaternion.Normalize(neckPull * neckModels[i]) : neckModels[i];
            if (turnNeck)
                clip.Set(i, neck, clip.Get(i, neck) with { Rotation = Quaternion.Normalize(Quaternion.Inverse(chestModels[i]) * neckModel) });
            if (turnHead)
                clip.Set(i, head, clip.Get(i, head) with { Rotation = Quaternion.Normalize(Quaternion.Inverse(neckModel) * target) });
            var angle = 2 * MathF.Acos(Math.Clamp(turns[i].W, -1, 1)) * 180 / MathF.PI;
            var past = angle * (1 - share[i]);
            if (worst[i] is not { } was || past > was.Degrees)
                worst[i] = (skeleton.Bones[head].Name, past, 0);
        }
    }

    /// <summary>
    /// The arms and legs a hold can bend: each hand or foot with its upper and lower bone, never the bones above the limb.
    /// <c>Held</c> is false when the layer leaves out one of them, so the hand or foot moves with the fix instead.
    /// </summary>
    private static List<(PinChain Chain, bool Held)> Limbs(SkeletonDescription skeleton, IReadOnlySet<int> allowed)
    {
        var index = MotionEvaluator.Index(skeleton);
        var limbs = new List<(PinChain, bool)>();
        foreach (var (end, upper, lower) in new[]
                 {
                     ("j_te_l", "j_ude_a_l", "j_ude_b_l"), ("j_te_r", "j_ude_a_r", "j_ude_b_r"),
                     (PinChains.FootL, "j_asi_a_l", "j_asi_b_l"), (PinChains.FootR, "j_asi_a_r", "j_asi_b_r"),
                 })
        {
            if (!index.TryGetValue(end, out var e) || !index.TryGetValue(upper, out var u) || !index.TryGetValue(lower, out var l) ||
                !PinChains.IsBelow(skeleton, l, u) || !PinChains.IsBelow(skeleton, e, l))
                continue;
            var chain = PinChains.Chain(skeleton, index, new PinSpec(end, upper));
            limbs.Add((chain, allowed.Contains(e) && chain.Bones.All(allowed.Contains)));
        }
        return limbs;
    }

    /// <summary>
    /// Whether <paramref name="at"/> is off <paramref name="target"/> by more than a hold keeps: <see cref="HeldDistance"/> or
    /// <see cref="HeldDegrees"/>. A transform that isn't finite is off.
    /// </summary>
    private static bool Off(MotionTransform at, MotionTransform target) =>
        !(Vector3.Distance(at.Position, target.Position) <= HeldDistance) ||
        !(2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(at.Rotation), Quaternion.Normalize(target.Rotation))), 0, 1)) * 180 / MathF.PI <= HeldDegrees);

    private static bool Finite(MotionTransform value) =>
        float.IsFinite(value.Position.X + value.Position.Y + value.Position.Z) &&
        float.IsFinite(value.Rotation.X + value.Rotation.Y + value.Rotation.Z + value.Rotation.W);

    /// <summary>
    /// Bends <paramref name="chain"/>'s limb so its end comes back to <paramref name="target"/> (model space) with every joint inside the
    /// axes <paramref name="checks"/> look at: with Bends, the knee or elbow bent on its own hinge to the reach the target needs; the
    /// upper bone turned the least way to aim the end at it; the end turned to the target's turn; the limb's joints brought back in
    /// range; up to three rounds. Each range takes in where the pose had the joint when the hold began, so a layer under full strength
    /// keeps its partly corrected joints where it put them. Not <see cref="PinSolver.Reach"/>: it keeps the pose's own bend side, so a
    /// joint bent backward would stay backward. Whether the end ends within <see cref="HeldDistance"/> and <see cref="HeldDegrees"/>.
    /// </summary>
    internal static bool HoldLimb(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain,
        MotionTransform target, NaturalChecks checks)
    {
        var bones = chain.Bones.Append(chain.End).ToArray();
        var limits = bones.Select(b => Widened(skeleton, local, b)).ToArray();
        for (var round = 0; round < 3; round++)
        {
            // A fix that only turned the end (a twist about the forearm) needs no reach: only the end's turn.
            if (!(Vector3.Distance(model[chain.End].Position, target.Position) <= HeldDistance))
                Reach(skeleton, local, model, chain, target, checks, limits[Array.IndexOf(bones, chain.Mid)]);
            PinSolver.HoldTurn(skeleton, local, model, chain.End, target.Rotation);
            for (var k = 0; k < bones.Length; k++)
                if (limits[k] is { } limit)
                    Clamp(skeleton, local, model, bones[k], limit, checks);
            if (!Off(model[chain.End], target))
                return true;
        }
        return false;
    }

    /// <summary>The hold's reach: with Bends, the mid joint bent to the distance the target needs, then the upper bone turned the least way to aim the end at it.</summary>
    private static void Reach(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, MotionTransform target,
        NaturalChecks checks, JointLimit? mid)
    {
        if (checks.HasFlag(NaturalChecks.Bends) && mid is { } bend)
            BendTo(skeleton, local, model, chain, bend.SwingZ, Vector3.Distance(model[chain.Root].Position, target.Position));
        var root = model[chain.Root].Position;
        var (from, to) = (model[chain.End].Position - root, target.Position - root);
        if (from.LengthSquared() > 1e-12f && to.LengthSquared() > 1e-12f)
            PinSolver.HoldTurn(skeleton, local, model, chain.Root, Quaternion.Normalize(PinSolver.Between(from, to) * model[chain.Root].Rotation));
    }

    /// <summary><paramref name="bone"/>'s range, each axis taking in where <paramref name="local"/> has it; null for a bone that turns freely.</summary>
    private static JointLimit? Widened(SkeletonDescription skeleton, MotionTransform[] local, int bone)
    {
        if (Limit(skeleton, bone) is not { } limit)
            return null;
        var at = JointLimits.Angles(skeleton.Bones[bone].Reference.Rotation, local[bone].Rotation);
        return new JointLimit(limit.Twist.Taking(at.X), limit.SwingY.Taking(at.Y), limit.SwingZ.Taking(at.Z));
    }

    /// <summary>
    /// Bends the limb's mid joint about its own Z, inside <paramref name="range"/>, so the end lies <paramref name="reach"/> from the upper
    /// bone: of the bends that come nearest, the one nearest the joint's bend now. Its twist and side swing stay.
    /// </summary>
    private static void BendTo(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, JointRange range, float reach)
    {
        var mid = chain.Mid;
        var rest = skeleton.Bones[mid].Reference.Rotation;
        var now = JointLimits.Angles(rest, local[mid].Rotation);
        // The end in the mid joint's space, through any link between them (the leg's calf).
        var below = local[chain.End].Position;
        for (var b = (int)skeleton.Bones[chain.End].Parent; b != mid; b = skeleton.Bones[b].Parent)
            below = local[b].Position + Vector3.Transform(below, local[b].Rotation);
        float Cost(float z) =>
            MathF.Abs((local[mid].Position + Vector3.Transform(below, JointLimits.FromAngles(rest, now with { Z = z }))).Length() - reach) + 1e-5f * MathF.Abs(z - now.Z);
        var (best, least) = (range.Lo, Cost(range.Lo));
        for (var z = range.Lo; z <= range.Hi; z += 1)
            if (Cost(z) is var cost && cost < least)
                (best, least) = (z, cost);
        var (lo, hi) = (Math.Max(range.Lo, best - 1), Math.Min(range.Hi, best + 1));
        for (var step = 0; step < 30; step++)
        {
            var (a, b) = (lo + (hi - lo) * .382f, lo + (hi - lo) * .618f);
            if (Cost(a) < Cost(b))
                hi = b;
            else
                lo = a;
        }
        local[mid] = local[mid] with { Rotation = JointLimits.FromAngles(rest, now with { Z = (lo + hi) / 2 }) };
        PinSolver.Refresh(skeleton, local, model, mid);
    }

    /// <summary>Brings <paramref name="bone"/>'s local turn inside <paramref name="limit"/> on the axes <paramref name="checks"/> look at, and refreshes model space; nothing for a bone in range.</summary>
    private static void Clamp(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int bone, JointLimit limit, NaturalChecks checks)
    {
        var rest = skeleton.Bones[bone].Reference.Rotation;
        var angles = JointLimits.Angles(rest, local[bone].Rotation);
        var clamped = new Vector3(
            checks.HasFlag(NaturalChecks.Twist) ? limit.Twist.Clamp(angles.X) : angles.X,
            checks.HasFlag(NaturalChecks.Bends) ? limit.SwingY.Clamp(angles.Y) : angles.Y,
            checks.HasFlag(NaturalChecks.Bends) ? limit.SwingZ.Clamp(angles.Z) : angles.Z);
        if (Vector3.Distance(clamped, angles) <= Inside)
            return;
        local[bone] = local[bone] with { Rotation = JointLimits.FromAngles(rest, clamped) };
        PinSolver.Refresh(skeleton, local, model, bone);
    }

    /// <summary>The runs of samples with a change, as timeline frames, each with its worst bone.</summary>
    private static NaturalMarks Spans(MotionClip clip, (string Bone, float Degrees, float Stretch)?[] worst, bool[] moved)
    {
        var spans = ImmutableArray.CreateBuilder<NaturalSpan>();
        for (var i = 0; i < worst.Length; i++)
        {
            if (worst[i] is not { } first)
                continue;
            var (start, top, anyMoved, helpers) = (i, first, moved[i], IsHelper(first.Bone));
            // A moved run and a held run are separate marks: they show in their own colours. So are a run of joints and a run of only
            // helpers, or helpers off their joint all through a clip would take every joint's mark into one.
            while (i + 1 < worst.Length && worst[i + 1] is { } next && moved[i + 1] == anyMoved && IsHelper(next.Bone) == helpers)
            {
                i++;
                if (next.Degrees > top.Degrees || next.Degrees == top.Degrees && next.Stretch > top.Stretch)
                    top = next;
            }
            spans.Add(new NaturalSpan((int)MathF.Round(clip.Frame(start)), (int)MathF.Round(clip.Frame(i)), anyMoved, top.Bone, top.Degrees, top.Stretch));
        }
        return new NaturalMarks(spans.ToImmutable());
    }

    /// <summary>
    /// One bone's fix over the clip: its angles (twist read along time), the correction each sample's angles take to come inside
    /// <paramref name="limit"/>, its new position where it was stretched, and how far past the limit and how stretched it was, for the
    /// marks. Null when nothing changes.
    /// </summary>
    private static BoneFix? Correct(MotionClip clip, int bone, JointLimit limit, NaturalChecks checks)
    {
        var rest = clip.Skeleton.Bones[bone].Reference;
        var n = clip.Samples;
        var together = Together(clip.Skeleton, bone);
        var twist = Twist(clip, bone);
        var hips = HipsBeside(clip.Skeleton, bone);
        var facing = hips < 0 ? null : new Quaternion[n];
        var angles = new Vector3[n];
        var past = new float[n];
        var stretch = new float[n];
        var spins = false;
        for (var i = 0; i < n; i++)
        {
            var local = clip.Get(i, bone);
            if (facing != null)
                facing[i] = Facing(clip, i, bone, hips);
            angles[i] = Angles(rest.Rotation, Seen(clip, i, bone, hips), twist[i]);
            past[i] = Past(limit, angles[i], checks, together);
            spins |= limit.Twist.Outside(angles[i].X) > Spin;
            if (checks.HasFlag(NaturalChecks.Stretch))
                stretch[i] = OffLength(local.Position, rest.Position);
        }
        var correction = new Vector3[n];
        var any = false;
        var (twisting, bending) = (checks.HasFlag(NaturalChecks.Twist) && !spins, checks.HasFlag(NaturalChecks.Bends));
        // Counted together, a sample past the limit shrinks on every axis looked at by the same share, back onto its edge.
        float[] Hard(int axis, JointRange range) => [.. angles.Select(a => together
            ? a[axis] / Math.Max(1, Reach(limit, a, twisting, bending))
            : range.Clamp(a[axis]))];
        if (twisting)
            any |= Axis(angles, correction, 0, Hard(0, limit.Twist), clip.Loops);
        if (bending)
        {
            any |= Axis(angles, correction, 1, Hard(1, limit.SwingY), clip.Loops);
            any |= Axis(angles, correction, 2, Hard(2, limit.SwingZ), clip.Loops);
        }
        return any || stretch.Any(s => s > 0) ? new BoneFix(bone, rest, angles, correction, past, stretch, facing) : null;
    }

    /// <summary>How far <paramref name="local"/>'s length is from <paramref name="rest"/>'s, as a share of the rest length, when it counts as stretched (<see cref="Allowed"/>); else 0, and 0 for a bone with no rest length.</summary>
    private static float OffLength(Vector3 local, Vector3 rest)
    {
        var length = rest.Length();
        if (length < 1e-6f)
            return 0;
        var off = MathF.Abs(local.Length() - length);
        return off <= Allowed(length) ? 0 : off / length;
    }

    /// <summary>How far off its rest length <paramref name="length"/> a bone may be: the larger of <see cref="StretchFraction"/> and <see cref="StretchDistance"/>.</summary>
    private static float Allowed(float length) => Math.Max(StretchFraction * length, StretchDistance);

    /// <summary>
    /// Writes into <paramref name="correction"/>'s <paramref name="axis"/> what brings <paramref name="angles"/>' samples to
    /// <paramref name="hard"/> (each sample brought inside its limit): that value where a sample is past it, and around each such sample
    /// a blend toward the brought-back motion averaged over <see cref="Window"/> samples, so there is no corner. An average of values
    /// inside a range, or of points inside an ellipsoid, stays inside it. Returns whether any sample changes.
    /// </summary>
    private static bool Axis(Vector3[] angles, Vector3[] correction, int axis, float[] hard, bool loops)
    {
        var n = angles.Length;
        var value = new float[n];
        var near = new int[n];
        var any = false;
        for (var i = 0; i < n; i++)
        {
            value[i] = angles[i][axis];
            near[i] = MathF.Abs(hard[i] - value[i]) > Inside ? 0 : int.MaxValue;
            any |= near[i] == 0;
        }
        if (!any)
            return false;
        // A loop's last sample is its first again: wrap over the samples before it. A loop whose last sample isn't its first has a
        // jump at the seam of its own, so nothing eases across it.
        var period = loops && n > 2 && MathF.Abs(value[0] - value[n - 1]) <= Inside ? n - 1 : 0;
        int? At(int j) => j >= 0 && j < n ? j : period > 0 ? ((j % period) + period) % period : null;
        for (var i = 0; i < n; i++)
            if (near[i] == 0)
                for (var d = -Window; d <= Window; d++)
                    if (At(i + d) is { } j)
                        near[j] = Math.Min(near[j], Math.Abs(d));
        var changed = false;
        for (var i = 0; i < n; i++)
        {
            if (near[i] > Window)
                continue;
            var (sum, total) = (0f, 0f);
            for (var d = -Window; d <= Window; d++)
                if (At(i + d) is { } j)
                {
                    var k = Kernel(d);
                    sum += k * hard[j];
                    total += k;
                }
            var fixedValue = value[i] + (sum / total - value[i]) * Kernel(near[i]);
            var c = correction[i];
            c[axis] = fixedValue - value[i];
            correction[i] = c;
            changed |= MathF.Abs(c[axis]) > Inside;
        }
        return changed;
    }

    /// <summary>A bell over the window: 1 at no distance, falling to 0 just past <see cref="Window"/>.</summary>
    private static float Kernel(int distance) => .5f * (1 + MathF.Cos(MathF.PI * distance / (Window + 1)));

    /// <summary>One bone's fix; <paramref name="Facing"/> is the turn its angles leave out per sample (<see cref="NaturalJoints.Facing"/>), null for none.</summary>
    private sealed record BoneFix(int Bone, BoneTransform Rest, Vector3[] Angles, Vector3[] Correction, float[] Past, float[] Stretch, Quaternion[]? Facing)
    {
        public bool Changes(int i) => Stretch[i] > 0 || MathF.Abs(Correction[i].X) > Inside || MathF.Abs(Correction[i].Y) > Inside || MathF.Abs(Correction[i].Z) > Inside;

        /// <summary>Sample <paramref name="i"/>'s position and turn from its <paramref name="source"/>, corrected by <paramref name="weight"/> of the way.</summary>
        public (Vector3 Position, Quaternion Rotation) At(int i, MotionTransform source, float weight)
        {
            var position = source.Position;
            if (Stretch[i] > 0)
            {
                var along = position.LengthSquared() > 1e-18f ? Vector3.Normalize(position) : Vector3.Normalize(Rest.Position);
                var rest = Rest.Position.Length();
                var length = Math.Clamp(position.Length(), rest - Allowed(rest), rest + Allowed(rest));
                position = Vector3.Lerp(position, along * length, Math.Min(weight, 1));
            }
            if (Correction[i] == Vector3.Zero)
                return (position, source.Rotation);
            var turned = JointLimits.FromAngles(Rest.Rotation, Angles[i] + Correction[i] * Math.Min(weight, 1));
            return (position, Facing == null ? turned : Quaternion.Normalize(Facing[i] * turned));
        }
    }

    /// <summary>The (twist, swing Y, swing Z) angles of <paramref name="local"/>, with the twist read along time.</summary>
    private static Vector3 Angles(Quaternion rest, Quaternion local, float twist) => JointLimits.Angles(rest, local) with { X = twist };

    /// <summary>
    /// Degrees <paramref name="angles"/> lie past <paramref name="limit"/> on the axes <paramref name="checks"/> look at: swing for bends,
    /// X for twist. Counted <paramref name="together"/>, how far they would shrink to come back onto its edge.
    /// </summary>
    private static float Past(JointLimit limit, Vector3 angles, NaturalChecks checks, bool together = false)
    {
        var (twist, bends) = (checks.HasFlag(NaturalChecks.Twist), checks.HasFlag(NaturalChecks.Bends));
        if (!together)
            return (twist ? limit.Twist.Outside(angles.X) : 0) + (bends ? limit.SwingY.Outside(angles.Y) + limit.SwingZ.Outside(angles.Z) : 0);
        var reach = Reach(limit, angles, twist, bends);
        return reach <= 1 ? 0 : new Vector3(twist ? angles.X : 0, bends ? angles.Y : 0, bends ? angles.Z : 0).Length() * (1 - 1 / reach);
    }

    /// <summary>Whether <paramref name="bone"/>'s axes count together (<see cref="Reach"/>): the neck and head.</summary>
    private static bool Together(SkeletonDescription skeleton, int bone) => Tighter.ContainsKey(skeleton.Bones[bone].Name);

    /// <summary>
    /// How far <paramref name="angles"/> reach toward <paramref name="limit"/>'s ends on the axes looked at, together: each axis as a
    /// share of the end on its side, summed as a length, so 1 lies on the ellipsoid through the ends. The limit spans zero on every axis.
    /// </summary>
    private static float Reach(JointLimit limit, Vector3 angles, bool twist, bool bends)
    {
        static float Share(float value, JointRange range) => value < 0 ? value / range.Lo : value / range.Hi;
        var share = new Vector3(twist ? Share(angles.X, limit.Twist) : 0, bends ? Share(angles.Y, limit.SwingY) : 0, bends ? Share(angles.Z, limit.SwingZ) : 0);
        return share.Length();
    }
}
