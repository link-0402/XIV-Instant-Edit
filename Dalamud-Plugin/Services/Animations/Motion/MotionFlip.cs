using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A whole animation mirrored across the character's middle at rest (Mirror animation): every bone moves as its twin did, a bone in the
/// middle as its own reflection, and bone layers change so that they do to the mirrored motion what they did to the motion before it.
/// Each bone's change from its rest pose is mirrored rather than its rotation, which absorbs the flipped local axes of the game's
/// right-side bones, as symmetry layers do. A bone whose twin the skeleton lacks, or hangs elsewhere, keeps its own motion.
/// Mirroring twice gives the motion and the layers back.
/// </summary>
internal sealed class MotionFlip
{
    private const char MirroredSync = '~';
    private readonly SkeletonDescription skeleton;
    private readonly Dictionary<string, int> index;
    // Each bone's twin, itself in the middle, -1 for one that keeps its own motion.
    private readonly int[] twins;
    // How each bone, and the bone above it, is turned in the character's space at rest.
    private readonly Quaternion[] rest;
    private readonly Quaternion[] above;
    // For the bone the values go to: what goes before and after a mirrored local rotation.
    private readonly Quaternion[] before;
    private readonly Quaternion[] after;

    public MotionFlip(SkeletonDescription skeleton)
    {
        this.skeleton = skeleton;
        index = MotionEvaluator.Index(skeleton);
        var bones = skeleton.Bones;
        rest = [.. MotionSymmetry.RestModel(skeleton).Select(bone => Quaternion.Normalize(bone.Rotation))];
        above = [.. bones.Select(bone => bone.Parent >= 0 ? rest[bone.Parent] : Quaternion.Identity)];
        twins = new int[bones.Length];
        before = new Quaternion[bones.Length];
        after = new Quaternion[bones.Length];
        for (var b = 0; b < bones.Length; b++)
            twins[b] = MotionMirror.Twin(bones[b].Name) is not { } name ? b : index.TryGetValue(name, out var twin) && Hangs(b, twin) ? twin : -1;
        for (var b = 0; b < bones.Length; b++)
        {
            if (twins[b] is not (var from and >= 0))
                continue;
            before[b] = Quaternion.Inverse(above[b]) * MotionMirror.Rotation(above[from]);
            after[b] = MotionMirror.Rotation(Quaternion.Inverse(rest[from])) * rest[b];
        }

        // Twins hang from the same bone, from twins, or from bones that are both in the middle.
        bool Hangs(int a, int b)
        {
            int x = bones[a].Parent, y = bones[b].Parent;
            return x == y || x >= 0 && y >= 0 && MotionMirror.Twin(bones[x].Name) == bones[y].Name;
        }
    }

    /// <summary>The bone that does what <paramref name="bone"/> did once mirrored; <paramref name="bone"/> itself in the middle, without a twin, or off this skeleton.</summary>
    public string Bone(string bone) => index.TryGetValue(bone, out var at) && twins[at] is var twin and >= 0 ? skeleton.Bones[twin].Name : bone;

    /// <summary>A partner's bone mirrored, by its name alone: the partner's skeleton isn't this one.</summary>
    private static string Partners(string bone) => MotionMirror.Twin(bone) ?? bone;

    /// <summary><paramref name="names"/>, bone names of this skeleton, mirrored, in the same order.</summary>
    public ImmutableArray<string> Names(ImmutableArray<string> names) => [.. names.Select(Bone)];

    /// <summary>
    /// A prop held <paramref name="offset"/> from <paramref name="bone"/> in its space, turned by <paramref name="rotation"/>, on the bone's twin
    /// as its reflection is; null for a bone in the middle or without a twin.
    /// </summary>
    public (string Bone, Vector3 Offset, Quaternion Rotation)? Attached(string bone, Vector3 offset, Quaternion rotation)
    {
        if (!index.TryGetValue(bone, out var from) || twins[from] is not (var to and >= 0) || to == from)
            return null;
        var back = Quaternion.Inverse(rest[to]);
        return (skeleton.Bones[to].Name, Vector3.Transform(MotionMirror.Position(Vector3.Transform(offset, rest[from])), back),
            Quaternion.Normalize(back * MotionMirror.Rotation(rest[from] * rotation)));
    }

    /// <summary><paramref name="clip"/>'s motion mirrored, on the same skeleton and with the same timing and tracks. Refused for an additive clip, which holds changes to another motion.</summary>
    public MotionClip Clip(MotionClip clip, CancellationToken token = default)
    {
        if (clip.BlendHint != 0)
            throw new InvalidDataException("An additive animation can't be mirrored.");
        if (clip.Skeleton.Fingerprint != skeleton.Fingerprint)
            throw new InvalidDataException("The motion doesn't match this animation's skeleton.");
        var made = clip.Clone();
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b < clip.Bones; b++)
                if (twins[b] is var from and >= 0)
                    made.Set(i, b, Local(from, b, clip.Get(i, from)));
        }
        MotionEvaluator.Continuity(made);
        return made;
    }

    /// <summary>A local transform of bone <paramref name="from"/> as its twin <paramref name="to"/>'s.</summary>
    private MotionTransform Local(int from, int to, MotionTransform value) => new(Place(from, to, value.Position), Turn(from, to, value.Rotation), value.Scale);

    private Quaternion Turn(int from, int to, Quaternion rotation) => Quaternion.Normalize(before[to] * MotionMirror.Rotation(rotation) * after[to]);

    // What the bone moved from its rest place: a skeleton whose sides aren't alike to the last digit keeps each bone's own length.
    private Vector3 Place(int from, int to, Vector3 position) =>
        skeleton.Bones[to].Reference.Position + Move(from, to, position - skeleton.Bones[from].Reference.Position);

    /// <summary>A move in the space of the bone above <paramref name="from"/>, in that of the bone above its twin <paramref name="to"/>.</summary>
    private Vector3 Move(int from, int to, Vector3 move) =>
        Vector3.Transform(MotionMirror.Position(Vector3.Transform(move, above[from])), Quaternion.Inverse(above[to]));

    /// <summary><paramref name="layers"/> for the mirrored motion, keys, names and order kept.</summary>
    public ImmutableArray<MotionLayer> Layers(ImmutableArray<MotionLayer> layers) => layers.IsDefaultOrEmpty ? layers : [.. layers.Select(Layer)];

    /// <summary>
    /// <paramref name="layer"/> for the mirrored motion. The skin and body a layer was measured with stay: both sides are taken as alike.
    /// A partner's bones swap sides too, whether or not the partner is mirrored. A layer synced with another actor's keeps its twin while both
    /// clips are mirrored or neither is: between, the sync id differs, so an edit never lands on that actor's wrong side.
    /// </summary>
    public MotionLayer Layer(MotionLayer layer)
    {
        var made = layer with { Bones = Names(layer.Bones), Sync = layer.Sync is { } sync ? sync.StartsWith(MirroredSync) ? sync[1..] : MirroredSync + sync : null };
        return layer.Kind switch
        {
            MotionLayerKind.Offset => made with
            {
                Keys = Keys(layer.Keys, Offset),
                Timing = layer.Timing is { } timing
                    ? timing with { Moves = [.. timing.Moves.Select(move => move with { Bone = move.Bone is { } bone ? Bone(bone) : null })] } : null,
            },
            MotionLayerKind.Pose => made with { Keys = Keys(layer.Keys, Local) },
            MotionLayerKind.Symmetry when Other(layer.From) is var side => made with
            {
                From = side, Name = layer.Name == MotionSymmetry.DefaultName(layer.From) ? MotionSymmetry.DefaultName(side) : layer.Name,
            },
            MotionLayerKind.Pin => made with
            {
                Pins = [.. layer.Pins.Select(Pin)],
                Keys = Keys(layer.Keys, (from, to, value) => Held(from, to, value, layer.Pins.FirstOrDefault(pin => pin.Bone == skeleton.Bones[from].Name))),
            },
            MotionLayerKind.Fix when layer.Fix is { } fix => made with { Fix = Fix(fix) },
            MotionLayerKind.Idle when layer.Idle is { } idle => made with { Idle = Idle(idle) },
            MotionLayerKind.CopyMotion when layer.Copy is { } copy => made with
            {
                Copy = copy with
                {
                    Rotations = Tracks(copy.Rotations, 4, Turn), Positions = Tracks(copy.Positions, Place),
                    Scales = copy.Scales.ToImmutableDictionary(pair => Bone(pair.Key), pair => pair.Value, StringComparer.Ordinal),
                },
            },
            MotionLayerKind.Swing when layer.Swing is { } swing => made with
            {
                Swing = swing with { Direction = Across(swing.Direction), Holds = Other(swing.Holds), Mirrored = !swing.Mirrored },
            },
            MotionLayerKind.Noise when layer.Noise is { } noise => made with { Noise = noise with { Mirrored = !noise.Mirrored } },
            MotionLayerKind.LookAt => made with
            {
                Look = layer.Look is { Follow: { } follow } look ? look with { Follow = look.Partner != null ? Partners(follow) : Bone(follow) } : layer.Look,
                Keys = Keys(layer.Keys, (_, _, value) => value with { Position = MotionMirror.Position(value.Position) }),
            },
            MotionLayerKind.Link when layer.Link is { } link => made with
            {
                Link = link with
                {
                    Bone = Bone(link.Bone), PartnerBone = Partners(link.PartnerBone), Top = link.Top is { } top ? Bone(top) : null, Bend = -link.Bend,
                    Holds = Names(link.Holds),
                },
            },
            MotionLayerKind.Penetration when layer.Penetration is { } penetration => made with { Penetration = penetration with { Holds = Names(penetration.Holds) } },
            _ => made,
        };
    }

    private ImmutableArray<MotionKey> Keys(ImmutableArray<MotionKey> keys, Func<int, int, MotionTransform, MotionTransform> flip) =>
    [
        .. keys.Select(key => key with
        {
            Bones = key.Bones.ToImmutableDictionary(pair => Bone(pair.Key),
                pair => index.TryGetValue(pair.Key, out var from) && twins[from] is var to and >= 0 ? flip(from, to, MotionTransform.From(pair.Value)).ToBone() : pair.Value,
                StringComparer.Ordinal),
            Moved = Names(key.Moved),
        }),
    ];

    // An offset's turn comes after the bone's own, so it is in the bone's axes; its move is in the character's.
    private MotionTransform Offset(int from, int to, MotionTransform value) => new(MotionMirror.Position(value.Position),
        Quaternion.Normalize(Quaternion.Inverse(rest[to]) * MotionMirror.Rotation(rest[from] * value.Rotation * Quaternion.Inverse(rest[from])) * rest[to]), value.Scale);

    // A held spot is in the character's space, or in that of the bone it rides with.
    private MotionTransform Held(int from, int to, MotionTransform value, MotionPin? pin)
    {
        var riding = Rest(pin?.RelativeTo);
        var twin = Quaternion.Inverse(Rest(pin == null ? null : Riding(pin)));
        return new(Vector3.Transform(MotionMirror.Position(Vector3.Transform(value.Position, riding)), twin),
            Quaternion.Normalize(twin * MotionMirror.Rotation(riding * value.Rotation * Quaternion.Inverse(rest[from])) * rest[to]), value.Scale);
    }

    private Quaternion Rest(string? bone) => bone != null && index.TryGetValue(bone, out var at) ? rest[at] : Quaternion.Identity;

    // The bone a pin rides once mirrored: its own without a twin.
    private string? Riding(MotionPin pin) => pin.RelativeTo is { } relative ? pin.Partner != null ? Partners(relative) : Bone(relative) : null;

    private MotionPin Pin(MotionPin pin) => pin with
    {
        Bone = Bone(pin.Bone),
        RelativeTo = Riding(pin),
        Top = pin.Top is { } top ? Bone(top) : null,
        Bend = -pin.Bend,
    };

    // A hand shape's saved turns are the right hand's whichever hand it sets, and a root reset, a smooth and the checks have no side.
    private MotionFix Fix(MotionFix fix) => fix with
    {
        LoopFirst = Pose(fix.LoopFirst),
        LoopSecond = Pose(fix.LoopSecond),
        Hand = fix.Hand is { } hand ? hand with { Side = hand.Side switch { MotionHandSide.Left => MotionHandSide.Right, MotionHandSide.Right => MotionHandSide.Left, var both => both } } : null,
    };

    private ImmutableDictionary<string, BoneTransform>? Pose(ImmutableDictionary<string, BoneTransform>? pose) => pose?.ToImmutableDictionary(pair => Bone(pair.Key),
        pair => index.TryGetValue(pair.Key, out var from) && twins[from] is var to and >= 0 ? Local(from, to, MotionTransform.From(pair.Value)).ToBone() : pair.Value,
        StringComparer.Ordinal);

    // An idle's turns come before the bone's own, in the space of the bone above it, and its slide moves the body in that space too.
    private MotionIdle Idle(MotionIdle idle) => idle with
    {
        Turns = Tracks(idle.Turns, 4, (_, to, turn) => Quaternion.Normalize(before[to] * MotionMirror.Rotation(turn) * Quaternion.Inverse(before[to]))),
        Slide = index.TryGetValue(MotionHold.Body, out var body) && !idle.Slide.IsDefaultOrEmpty ? Track(idle.Slide, body, body, Move) : idle.Slide,
    };

    private ImmutableDictionary<string, ImmutableArray<float>> Tracks(ImmutableDictionary<string, ImmutableArray<float>> tracks, int stride,
        Func<int, int, Quaternion, Quaternion> flip) => tracks.ToImmutableDictionary(pair => Bone(pair.Key), pair =>
    {
        if (!index.TryGetValue(pair.Key, out var from) || twins[from] is not (var to and >= 0))
            return pair.Value;
        var made = new float[pair.Value.Length];
        var last = Quaternion.Identity;
        for (var i = 0; i + stride <= made.Length; i += stride)
        {
            var turn = flip(from, to, new Quaternion(pair.Value[i], pair.Value[i + 1], pair.Value[i + 2], pair.Value[i + 3]));
            // On the sample before's hemisphere, as they were read.
            if (i > 0)
                turn = MotionEvaluator.Align(turn, last);
            last = turn;
            (made[i], made[i + 1], made[i + 2], made[i + 3]) = (turn.X, turn.Y, turn.Z, turn.W);
        }
        return [.. made];
    }, StringComparer.Ordinal);

    private ImmutableDictionary<string, ImmutableArray<float>> Tracks(ImmutableDictionary<string, ImmutableArray<float>> tracks, Func<int, int, Vector3, Vector3> flip) =>
        tracks.ToImmutableDictionary(pair => Bone(pair.Key),
            pair => index.TryGetValue(pair.Key, out var from) && twins[from] is var to and >= 0 ? Track(pair.Value, from, to, flip) : pair.Value, StringComparer.Ordinal);

    private static ImmutableArray<float> Track(ImmutableArray<float> track, int from, int to, Func<int, int, Vector3, Vector3> flip)
    {
        var made = new float[track.Length];
        for (var i = 0; i + 3 <= made.Length; i += 3)
        {
            var place = flip(from, to, new Vector3(track[i], track[i + 1], track[i + 2]));
            (made[i], made[i + 1], made[i + 2]) = (place.X, place.Y, place.Z);
        }
        return [.. made];
    }

    private static MotionSide Other(MotionSide side) => side == MotionSide.Left ? MotionSide.Right : MotionSide.Left;

    private static SwingHolds Other(SwingHolds holds) =>
        (holds.HasFlag(SwingHolds.FootL) ? SwingHolds.FootR : 0) | (holds.HasFlag(SwingHolds.FootR) ? SwingHolds.FootL : 0) |
        (holds.HasFlag(SwingHolds.HandL) ? SwingHolds.HandR : 0) | (holds.HasFlag(SwingHolds.HandR) ? SwingHolds.HandL : 0);

    /// <summary>A way in the floor plane (degrees from the character's X, -180 to 180) mirrored.</summary>
    private static float Across(float degrees) => 180 - degrees is var across && across > 180 ? across - 360 : across;
}
