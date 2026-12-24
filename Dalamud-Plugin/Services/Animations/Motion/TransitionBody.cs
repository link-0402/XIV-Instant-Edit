using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A round stand-in for a piece of the body: a line between two bones and its thickness, in metres on a leg 0.86 m long.</summary>
internal readonly record struct BodyCapsule(int From, int To, float Radius);

/// <summary>
/// The bones a natural transition solves on: the trunk, arms and legs of a skeleton as a small skeleton of their own, so a solve that tries
/// several ways stays quick, with the soles, limb chains and round stand-ins it checks against the floor and the body. Pure.
/// </summary>
internal sealed class TransitionBody
{
    private static readonly string[] Names =
    [
        "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao",
        "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_naka_a_l", "j_sako_r", "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_naka_a_r",
        "j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_d_l", "j_asi_e_l", "j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_asi_d_r", "j_asi_e_r",
    ];

    // The skeletons these names lack still solve without: the hand and calf are only refinements.
    private static readonly string[] Optional = ["j_naka_a_l", "j_naka_a_r", "j_asi_c_l", "j_asi_c_r"];

    /// <summary>The leg length the capsules and distances are measured on, in metres.</summary>
    private const float MeasuredLeg = .86f;

    private static readonly ConditionalWeakTable<SkeletonDescription, Holder> Bodies = new();

    private sealed record Holder(TransitionBody? Body);

    /// <summary>The bones as a skeleton of their own, parents first.</summary>
    public SkeletonDescription Skeleton { get; }

    /// <summary>Each of <see cref="Skeleton"/>'s bones in the whole skeleton.</summary>
    public ImmutableArray<int> Full { get; }

    /// <summary>The bone <c>n_root</c>, -1 without one.</summary>
    public int Root { get; }

    public int Hara { get; }
    public int Hips { get; }

    /// <summary>The left leg, then the right.</summary>
    public ImmutableArray<HipAnchor> Legs { get; }

    public ImmutableArray<FootSole> Soles { get; }

    /// <summary>The left arm, then the right; one a skeleton lacks is left out.</summary>
    public ImmutableArray<(PinChain Chain, bool Left)> Arms { get; }

    /// <summary>This body's size: its leg length over the measured one's.</summary>
    public float Scale { get; }

    public float LegLength => Scale * MeasuredLeg;

    /// <summary>The forearms and hands (left, then right), what they stay out of, and the lower legs and feet of each side.</summary>
    public ImmutableArray<BodyCapsule>[] ArmParts { get; }
    public ImmutableArray<BodyCapsule> Trunk { get; }
    public ImmutableArray<BodyCapsule>[] LegParts { get; }

    /// <summary>The body of <paramref name="skeleton"/>; null for one without a person's trunk and limbs.</summary>
    public static TransitionBody? Of(SkeletonDescription skeleton) => Bodies.GetValue(skeleton, static s => new Holder(Make(s))).Body;

    private static TransitionBody? Make(SkeletonDescription skeleton)
    {
        var index = MotionEvaluator.Index(skeleton);
        var used = new SortedSet<int>();
        foreach (var name in Names)
        {
            if (!index.TryGetValue(name, out var bone))
            {
                if (Optional.Contains(name))
                    continue;
                return null;
            }
            for (var b = bone; b >= 0; b = skeleton.Bones[b].Parent)
                used.Add(b);
        }
        var body = new TransitionBody(skeleton, [.. used]);
        return body.Legs.Length == 2 && body.Legs.All(leg => leg.Chain.Shape == PinChainShape.Limb) && body.Soles.Length == 2 && body.Scale > .1f ? body : null;
    }

    private TransitionBody(SkeletonDescription skeleton, ImmutableArray<int> full)
    {
        Full = full;
        Skeleton = new SkeletonDescription("transition", "transition-" + skeleton.Fingerprint,
            [.. full.Select(b => skeleton.Bones[b] with { Parent = (short)(skeleton.Bones[b].Parent < 0 ? -1 : full.IndexOf(skeleton.Bones[b].Parent)) })], [], [], []);
        var index = MotionEvaluator.Index(Skeleton);
        (Root, Hara, Hips) = (index.GetValueOrDefault("n_root", -1), index["n_hara"], index["j_kosi"]);
        Legs = [.. HipSolver.Anchors(Skeleton, [PinChains.FootL, PinChains.FootR]).OrderBy(leg => Skeleton.Bones[leg.Bone].Name, StringComparer.Ordinal)];
        Soles = [.. Legs.Select(leg => PinPlanting.Sole(Skeleton, leg.Bone)).Where(sole => sole != null).Select(sole => sole!.Value)];
        var arms = ImmutableArray.CreateBuilder<(PinChain, bool)>();
        foreach (var left in new[] { true, false })
            if (ClipArm.Chain(Skeleton, index, left) is { } chain)
                arms.Add((chain, left));
        Arms = arms.ToImmutable();

        var rest = MotionEvaluator.ModelSpace(Skeleton, [.. Skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]);
        float Between(string a, string b) => Vector3.Distance(rest[index[a]].Position, rest[index[b]].Position);
        Scale = (Between("j_asi_a_l", "j_asi_b_l") + Between("j_asi_b_l", "j_asi_d_l")) / MeasuredLeg;

        BodyCapsule Part(string from, string to, float radius) => new(index[from], index[to], radius * Scale);
        Trunk =
        [
            Part("j_kosi", "j_sebo_a", .105f), Part("j_sebo_a", "j_sebo_b", .085f), Part("j_sebo_b", "j_sebo_c", .095f), Part("j_sebo_c", "j_kubi", .085f),
            Part("j_kubi", "j_kao", .06f), Part("j_asi_a_l", "j_asi_b_l", .065f), Part("j_asi_a_r", "j_asi_b_r", .065f),
        ];
        ImmutableArray<BodyCapsule> Arm(string side) => index.ContainsKey("j_naka_a" + side)
            ? [Part("j_ude_b" + side, "j_te" + side, .03f), Part("j_te" + side, "j_naka_a" + side, .025f)]
            : [Part("j_ude_b" + side, "j_te" + side, .03f)];
        ImmutableArray<BodyCapsule> Leg(string side) => [Part("j_asi_b" + side, "j_asi_d" + side, .045f), Part("j_asi_d" + side, "j_asi_e" + side, .035f)];
        ArmParts = [Arm("_l"), Arm("_r")];
        LegParts = [Leg("_l"), Leg("_r")];
    }

    /// <summary>How deep two pieces go into each other in the pose <paramref name="model"/> (model space), negative apart, in metres.</summary>
    public static float Depth(MotionTransform[] model, BodyCapsule a, BodyCapsule b)
    {
        var (p, q) = Nearest(model[a.From].Position, model[a.To].Position, model[b.From].Position, model[b.To].Position);
        return a.Radius + b.Radius - Vector3.Distance(p, q);
    }

    /// <summary>The way <paramref name="a"/> leaves <paramref name="b"/> the shortest, a unit vector; <paramref name="otherwise"/> when their lines cross.</summary>
    public static Vector3 Away(MotionTransform[] model, BodyCapsule a, BodyCapsule b, Vector3 otherwise)
    {
        var (p, q) = Nearest(model[a.From].Position, model[a.To].Position, model[b.From].Position, model[b.To].Position);
        var way = p - q;
        return way.Length() < 1e-3f ? otherwise : Vector3.Normalize(way);
    }

    /// <summary>The nearest points of two lines, on each.</summary>
    private static (Vector3 A, Vector3 B) Nearest(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
    {
        Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r), c = Vector3.Dot(d1, r), b = Vector3.Dot(d1, d2);
        var spread = a * e - b * b;
        var s = spread > 1e-9f ? Math.Clamp((b * f - c * e) / spread, 0, 1) : 0;
        var t = e > 1e-9f ? (b * s + f) / e : 0;
        if (t < 0)
            (s, t) = (a > 1e-9f ? Math.Clamp(-c / a, 0, 1) : 0, 0);
        else if (t > 1)
            (s, t) = (a > 1e-9f ? Math.Clamp((b - c) / a, 0, 1) : 0, 1);
        return (p1 + d1 * s, p2 + d2 * t);
    }

    /// <summary>The height of the lower end of the sole of leg <paramref name="leg"/> with the foot at <paramref name="foot"/> (model space).</summary>
    public float Low(MotionTransform foot, int leg) => foot.Position.Y + Math.Min(
        Vector3.Transform(Soles[leg].Heel, foot.Rotation).Y, Vector3.Transform(Soles[leg].Ball, foot.Rotation).Y);

    /// <summary>The middle of the sole of leg <paramref name="leg"/> (model space).</summary>
    public Vector3 Middle(MotionTransform foot, int leg) => foot.Position + Vector3.Transform((Soles[leg].Heel + Soles[leg].Ball) / 2, foot.Rotation);

    /// <summary>Whether the pose stands: the hips well over a bent leg's height above the lower foot.</summary>
    public bool Stands(MotionTransform[] model)
    {
        var hips = Math.Max(model[Legs[0].Chain.Root].Position.Y, model[Legs[1].Chain.Root].Position.Y);
        var foot = Math.Min(model[Legs[0].Bone].Position.Y, model[Legs[1].Bone].Position.Y);
        return hips - foot > .8f * LegLength;
    }

    /// <summary>Which way the hips face on the floor, in radians about the way up.</summary>
    public float Facing(MotionTransform[] model)
    {
        var across = model[Legs[0].Chain.Root].Position - model[Legs[1].Chain.Root].Position;
        return MathF.Atan2(-across.Z, across.X);
    }
}
