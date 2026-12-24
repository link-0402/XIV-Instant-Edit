using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Which side of a penetration a layer plays: the shaft that aims, or the opening that opens. Saved as numbers.</summary>
internal enum PenetrationRole : byte
{
    Giving,
    Receiving,
}

/// <summary>Which opening a penetration goes into. Saved as numbers.</summary>
internal enum PenetrationTarget : byte
{
    Vagina,
    Anus,
}

/// <summary>How a giving layer reaches the opening: by turning the shaft only, or with the hips following too. Saved as numbers.</summary>
internal enum PenetrationMode : byte
{
    AngleOnly,
    Follow,
}

/// <summary>
/// What a penetration layer joins: this clip's shaft (<see cref="PenetrationRole.Giving"/>) or opening (<see cref="PenetrationRole.Receiving"/>)
/// with the other one on a partner's clip. <paramref name="Target"/> is the opening. <paramref name="Partner"/> is the partner workspace's
/// preset Id, null for You; <paramref name="PartnerClip"/> and <paramref name="PartnerBinding"/> are the clip it expects open there, as a
/// link's (<see cref="MotionLink"/>). <paramref name="Mode"/> and <paramref name="Holds"/> are a giving layer's: with Follow the hips move
/// too, keeping the held feet where they are. <paramref name="Spread"/> is how far each of the opening's sides moves, in metres (0 to
/// <see cref="MotionPenetrations.MaxSpread"/>), over the first 2 cm of depth; the opening bone goes
/// <see cref="PenetrationSolver.PullShare"/> times as far, the vagina's back along the skin, the anus's in. <paramref name="Sound"/> plays at
/// the deepest point of each stroke, on this clip's sound lane (<see cref="PenetrationStrokes"/>); null for none, as in journals written before it.
/// </summary>
internal sealed record MotionPenetration(PenetrationRole Role, PenetrationTarget Target, Guid? Partner, string PartnerClip, int PartnerBinding,
    PenetrationMode Mode = PenetrationMode.AngleOnly, ImmutableArray<string> Holds = default, float Spread = MotionPenetrations.DefaultSpread,
    StrokeSound? Sound = null)
{
    public ImmutableArray<string> Holds { get; init; } = Holds.IsDefault ? [] : Holds;
}

/// <summary>What penetration layers need, move and point at. Pure.</summary>
internal static class MotionPenetrations
{
    /// <summary>The spread a new layer starts with, and the most a layer takes, in metres.</summary>
    public const float DefaultSpread = 0.015f, MaxSpread = 0.05f;

    /// <summary>How long, in seconds, the opening takes to ease shut once the shaft no longer holds it open: it never snaps back.</summary>
    public const float CloseTime = 0.5f;

    /// <summary>How far, in metres, a giving follow lets a held foot slip off its spot: the hips go no further toward her than that (1 mm).</summary>
    public const float PlantedMiss = 0.001f;

    /// <summary>The IVCS shaft bones, top first.</summary>
    public static readonly ImmutableArray<string> ShaftBones = ["iv_ochinko_a", "iv_ochinko_b", "iv_ochinko_c", "iv_ochinko_d", "iv_ochinko_e", "iv_ochinko_f"];

    /// <summary>
    /// The opening bone of <paramref name="target"/>, whose -X is the canal and which a receiving layer pulls in. A giving layer aims at
    /// the skin it opens when the partner's body was read (<see cref="OpeningTrack"/>), else at its joint.
    /// </summary>
    public static string Opening(PenetrationTarget target) => target == PenetrationTarget.Anus ? "iv_koumon" : "iv_omanko";

    /// <summary>The two side bones of <paramref name="target"/>'s opening, which part by the spread.</summary>
    public static (string Left, string Right) Sides(PenetrationTarget target) =>
        target == PenetrationTarget.Anus ? ("iv_koumon_l", "iv_koumon_r") : ("iv_inshin_l", "iv_inshin_r");

    /// <summary>Whether <paramref name="layer"/> is a penetration layer with its record: it follows a partner track.</summary>
    public static bool FollowsPartner(MotionLayer layer) => layer is { Kind: MotionLayerKind.Penetration, Penetration: not null };

    /// <summary>
    /// Whether penetration layer <paramref name="layer"/> may change the motion once its partner's track is there: on, with some weight and
    /// amount, and giving or spreading. What code that has no tracks asks, as <see cref="MotionLinks.MayChange"/>; false for other layers.
    /// </summary>
    public static bool MayChange(MotionLayer layer) =>
        FollowsPartner(layer) && layer.Amount > 0 && MotionEvaluator.Weighted(layer) &&
        (layer.Penetration!.Role == PenetrationRole.Giving || layer.Penetration.Spread > 0);

    /// <summary>
    /// Whether penetration layer <paramref name="layer"/> plays a sound on its strokes once its partner's track is there: on, with some
    /// weight and amount, and a sound (<see cref="MotionPenetration.Sound"/>). A receiving layer with no spread needs its track for that alone.
    /// </summary>
    public static bool Sounds(MotionLayer layer) =>
        FollowsPartner(layer) && layer.Amount > 0 && MotionEvaluator.Weighted(layer) && layer.Penetration!.Sound != null;

    /// <summary>
    /// The link a penetration layer builds its track as: a giving layer's from the shaft's top to the partner's opening, a receiving
    /// layer's from the opening to the partner's shaft top. Only for the track builder: its bend settings mean nothing. Throws for a
    /// layer without its record.
    /// </summary>
    public static MotionLink AsLink(MotionLayer layer) => layer.Penetration switch
    {
        { Role: PenetrationRole.Giving } p => new MotionLink(ShaftBones[0], p.Partner, Opening(p.Target), p.PartnerClip, p.PartnerBinding),
        { } p => new MotionLink(Opening(p.Target), p.Partner, ShaftBones[0], p.PartnerClip, p.PartnerBinding),
        null => throw new ArgumentException("The layer doesn't follow a partner.", nameof(layer)),
    };

    /// <summary>Throws when <paramref name="penetration"/> can't be read: an unknown role, target or mode, no partner clip, a spread out of range, or holds other than the feet.</summary>
    public static void Validate(MotionPenetration penetration, string name)
    {
        if (!Enum.IsDefined(penetration.Role) || !Enum.IsDefined(penetration.Target) || !Enum.IsDefined(penetration.Mode))
            throw new InvalidDataException($"{name} has penetration settings that can't be read.");
        if (string.IsNullOrEmpty(penetration.PartnerClip))
            throw new InvalidDataException($"{name} follows a partner clip that can't be read.");
        if (!float.IsFinite(penetration.Spread) || penetration.Spread is < 0 or > MaxSpread)
            throw new InvalidDataException($"{name} has a spread out of range.");
        if (!penetration.Holds.IsEmpty && penetration.Role != PenetrationRole.Giving)
            throw new InvalidDataException($"{name} holds bones, but only the giving side can.");
        if (penetration.Holds.Any(hold => hold is not (PinChains.FootL or PinChains.FootR)) ||
            penetration.Holds.Distinct(StringComparer.Ordinal).Count() != penetration.Holds.Length)
            throw new InvalidDataException($"{name} holds a bone twice or a bone other than the feet.");
        if (penetration.Sound is { } sound && (string.IsNullOrEmpty(sound.Path) || sound.Entry < 0 || sound.Timing is < -PenetrationStrokes.MaxTiming or > PenetrationStrokes.MaxTiming))
            throw new InvalidDataException($"{name} has a stroke sound that can't be read.");
    }

    /// <summary>The shaft bones <paramref name="skeleton"/> has, by index, top first: each the child of the one before. Empty without <c>iv_ochinko_a</c>.</summary>
    public static ImmutableArray<int> Shaft(SkeletonDescription skeleton, Dictionary<string, int> index)
    {
        var shaft = ImmutableArray.CreateBuilder<int>();
        foreach (var name in ShaftBones)
        {
            if (!index.TryGetValue(name, out var bone) || shaft.Count > 0 && skeleton.Bones[bone].Parent != shaft[^1])
                break;
            shaft.Add(bone);
        }
        return shaft.ToImmutable();
    }

    /// <summary>Whether <paramref name="skeleton"/> has what <paramref name="role"/> needs: for giving the shaft's top, for receiving the opening and both its sides.</summary>
    public static bool Has(SkeletonDescription skeleton, PenetrationRole role, PenetrationTarget target)
    {
        var index = MotionEvaluator.Index(skeleton);
        if (role == PenetrationRole.Giving)
            return index.ContainsKey(ShaftBones[0]);
        var (left, right) = Sides(target);
        return index.ContainsKey(Opening(target)) && index.ContainsKey(left) && index.ContainsKey(right);
    }

    /// <summary>
    /// Throws <see cref="MotionEvaluator.Missing"/> for a bone penetration layer <paramref name="layer"/> needs that the skeleton lacks: the
    /// shaft's top, or the opening and its sides; for a giving follow the hips and the held feet too, which must hang below the hips as a
    /// hips link's do. Does nothing for other layers.
    /// </summary>
    public static void Check(SkeletonDescription skeleton, Dictionary<string, int> index, MotionLayer layer)
    {
        if (layer is not { Kind: MotionLayerKind.Penetration, Penetration: { } penetration })
            return;
        if (penetration.Role == PenetrationRole.Receiving)
        {
            var (left, right) = Sides(penetration.Target);
            foreach (var bone in new[] { Opening(penetration.Target), left, right })
                if (!index.ContainsKey(bone))
                    throw MotionEvaluator.Missing(bone);
            return;
        }
        if (!index.ContainsKey(ShaftBones[0]))
            throw MotionEvaluator.Missing(ShaftBones[0]);
        if (penetration.Mode != PenetrationMode.Follow)
            return;
        if (!index.ContainsKey(PinChains.Hips))
            throw MotionEvaluator.Missing(PinChains.Hips);
        var name = string.IsNullOrWhiteSpace(layer.Name) ? "A bone layer" : $"The bone layer {layer.Name}";
        foreach (var hold in penetration.Holds)
        {
            if (!index.ContainsKey(hold))
                throw MotionEvaluator.Missing(hold);
            if (HipSolver.Candidates(skeleton, [hold]).Count == 0)
                throw new InvalidDataException($"{name} holds {AnimationPresentation.BoneName(hold)}, which isn't below the hips.");
        }
    }

    /// <summary>
    /// The bones penetration layer <paramref name="layer"/> may write, by index, ascending: a giving layer's shaft, with Follow also what a
    /// hips link holding the same feet moves (<see cref="MotionLinks.Moved"/>); a receiving layer's opening and its two sides. None for other layers. Throws
    /// <see cref="MotionEvaluator.Missing"/> for a bone it needs that the skeleton lacks.
    /// </summary>
    public static ImmutableArray<int> Moved(SkeletonDescription skeleton, MotionLayer layer)
    {
        if (layer is not { Kind: MotionLayerKind.Penetration, Penetration: { } penetration })
            return [];
        var index = MotionEvaluator.Index(skeleton);
        if (penetration.Role == PenetrationRole.Receiving)
        {
            var (left, right) = Sides(penetration.Target);
            var o = index.TryGetValue(Opening(penetration.Target), out var found) ? found : throw MotionEvaluator.Missing(Opening(penetration.Target));
            var l = index.TryGetValue(left, out found) ? found : throw MotionEvaluator.Missing(left);
            var r = index.TryGetValue(right, out found) ? found : throw MotionEvaluator.Missing(right);
            return [.. new[] { o, l, r }.Order()];
        }
        var shaft = Shaft(skeleton, index);
        if (shaft.IsEmpty)
            throw MotionEvaluator.Missing(ShaftBones[0]);
        if (penetration.Mode != PenetrationMode.Follow)
            return [.. shaft.Order()];
        var hips = new MotionLink(PinChains.Hips, penetration.Partner, PinChains.Hips, penetration.PartnerClip, penetration.PartnerBinding, Holds: penetration.Holds);
        var bones = new SortedSet<int>(shaft);
        bones.UnionWith(MotionLinks.Moved(skeleton, layer with { Kind = MotionLayerKind.Link, Link = hips, Penetration = null }));
        return [.. bones];
    }

    /// <summary>
    /// The first of <paramref name="partnerLayers"/> that gives into <paramref name="target"/> of the workspace <paramref name="self"/> (null
    /// for You) on its clip <paramref name="path"/> at <paramref name="binding"/>, and may change the motion (<see cref="MayChange"/>): what a
    /// receiving layer opens for. One for another clip of hers is off on his side, so it counts as none. Null when there is none.
    /// </summary>
    public static MotionLayer? Giving(IReadOnlyList<MotionLayer> partnerLayers, Guid? self, PenetrationTarget target, string path, int binding)
    {
        foreach (var layer in partnerLayers)
            if (MayChange(layer) && layer.Penetration is { Role: PenetrationRole.Giving } giving && giving.Partner == self && giving.Target == target &&
                string.Equals(giving.PartnerClip, path, StringComparison.OrdinalIgnoreCase) && giving.PartnerBinding == binding)
                return layer;
        return null;
    }

    /// <summary>
    /// The partner's layer playing the other side of <paramref name="penetration"/>: the first of <paramref name="partnerLayers"/> with the
    /// other role, pointing at the workspace <paramref name="self"/> (null for You), into the same opening, on or off. Null when there is none.
    /// </summary>
    public static MotionLayer? Counterpart(IReadOnlyList<MotionLayer> partnerLayers, MotionPenetration penetration, Guid? self)
    {
        foreach (var layer in partnerLayers)
            if (FollowsPartner(layer) && layer.Penetration is { } other && other.Role != penetration.Role && other.Partner == self &&
                other.Target == penetration.Target)
                return layer;
        return null;
    }

    /// <summary>
    /// The partner's side of <paramref name="penetration"/>: the other role into the same opening, pointing at the workspace
    /// <paramref name="self"/> (null for You) and its clip <paramref name="path"/> at <paramref name="binding"/>, every setting at its default.
    /// </summary>
    public static MotionPenetration Back(MotionPenetration penetration, Guid? self, string path, int binding) =>
        new(penetration.Role == PenetrationRole.Giving ? PenetrationRole.Receiving : PenetrationRole.Giving, penetration.Target, self, path, binding);

    /// <summary>
    /// Whether <paramref name="motion"/> already has a penetration layer of <paramref name="penetration"/>'s role, partner and opening, on or
    /// off: a second one would aim or spread twice.
    /// </summary>
    public static bool Has(IReadOnlyList<MotionLayer> motion, MotionPenetration penetration)
    {
        foreach (var layer in motion)
            if (FollowsPartner(layer) && layer.Penetration is { } known && known.Role == penetration.Role && known.Partner == penetration.Partner &&
                known.Target == penetration.Target)
                return true;
        return false;
    }

    /// <summary>
    /// The opening's track for a giving layer and for <see cref="ShaftTrack"/>: as <see cref="MotionLinks.Track"/> of
    /// <see cref="Opening"/>(<paramref name="target"/>) on <paramref name="played"/> (rotation the bone's, before and after
    /// <paramref name="own"/>), with each sample's position the skin opening <paramref name="skin"/> on that pose times
    /// <paramref name="ratio"/>; the bone's own joint where <paramref name="skin"/> is null or the skeleton has none of its bones. Without
    /// a skin it is <see cref="MotionLinks.Track"/>'s track bit for bit. Throws <see cref="MotionEvaluator.Missing"/> for a skeleton
    /// without the opening bone.
    /// </summary>
    public static LinkTrack OpeningTrack(MotionClip played, IReadOnlyList<MotionLayer> own, PenetrationTarget target, SkinPoint? skin,
        float ratio, CancellationToken token, StrongBox<MotionClip?>? buffer = null)
    {
        if (skin == null)
            return MotionLinks.Track(played, own, Opening(target), ratio, token, buffer);
        if (!float.IsFinite(ratio) || ratio <= 0)
            throw new ArgumentOutOfRangeException(nameof(ratio), "The partners' size ratio is invalid.");
        var index = MotionEvaluator.Index(played.Skeleton);
        var bone = index.TryGetValue(Opening(target), out var found) ? found : throw MotionEvaluator.Missing(Opening(target));
        var edited = played.CloneInto(buffer?.Value);
        if (buffer != null)
            buffer.Value = edited;
        MotionEvaluator.Apply(edited, own, token);
        return new LinkTrack(SkinSampled(played, bone, index, skin, ratio, token), SkinSampled(edited, bone, index, skin, ratio, token), played.Duration);
    }

    /// <summary>
    /// <paramref name="clip"/>'s opening <paramref name="bone"/> in model space at each sample, its position <paramref name="skin"/>'s
    /// there (the joint's when the skeleton has none of its bones), times <paramref name="ratio"/>.
    /// </summary>
    private static ImmutableArray<MotionTransform> SkinSampled(MotionClip clip, int bone, Dictionary<string, int> index, SkinPoint skin, float ratio,
        CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var model = new MotionTransform[clip.Bones];
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples);
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            // The skin reaches bones all over the hips and thighs: the whole row, as ModelSpace composes it.
            for (var b = 0; b < model.Length; b++)
            {
                var parent = skeleton.Bones[b].Parent;
                model[b] = parent < 0 ? clip.Get(i, b) : MotionEvaluator.Compose(model[parent], clip.Get(i, b));
            }
            var at = skin.At(model, index) ?? model[bone].Position;
            samples.Add(model[bone] with { Position = at * ratio });
        }
        return samples.MoveToImmutable();
    }

    /// <summary>
    /// Receiving's track: his shaft's joints and tip (<see cref="PenetrationSolver.Points"/>, rotations the bones' own, the tip's the last
    /// bone's) in model space times <paramref name="ratio"/> (his size over hers), as played and after his layers. His layers are
    /// <see cref="MotionLooks.PartnerOwn"/> of <paramref name="hisLayers"/> with <see cref="Giving"/>(<paramref name="hisLayers"/>,
    /// <paramref name="self"/>, <paramref name="target"/>, her clip <paramref name="herClip"/> at <paramref name="herBinding"/>) kept in its
    /// place; that layer runs against her opening's track, <see cref="OpeningTrack"/> of <paramref name="herPlayed"/> with
    /// <see cref="MotionLooks.PartnerOwn"/> of <paramref name="herLayers"/> and her skin opening <paramref name="herSkin"/> at 1 /
    /// <paramref name="ratio"/>, under its own key, and that opening, as he aimed at it at each of his samples and back in her space,
    /// rides along after the tip (<see cref="LinkTrack.Opening"/>). The track carries <paramref name="herSkin"/> (<see cref="LinkTrack.Skin"/>)
    /// either way. Width = shaft bones + 1, one more with the opening. With <paramref name="buffer"/> his layers apply to the clip it holds
    /// when that fits, as <see cref="MotionLinks.Track"/>'s do. Throws <see cref="MotionEvaluator.Missing"/> for a skeleton without a
    /// shaft, and, when he has a giving layer for her, for an opening bone her skeleton lacks.
    /// </summary>
    public static LinkTrack ShaftTrack(MotionClip hisPlayed, IReadOnlyList<MotionLayer> hisLayers, MotionClip herPlayed, IReadOnlyList<MotionLayer> herLayers,
        Guid? self, PenetrationTarget target, string herClip, int herBinding, float ratio, CancellationToken token, StrongBox<MotionClip?>? buffer = null,
        SkinPoint? herSkin = null)
    {
        if (!float.IsFinite(ratio) || ratio <= 0)
            throw new ArgumentOutOfRangeException(nameof(ratio), "The partners' size ratio is invalid.");
        var shaft = Shaft(hisPlayed.Skeleton, MotionEvaluator.Index(hisPlayed.Skeleton));
        if (shaft.IsEmpty)
            throw MotionEvaluator.Missing(ShaftBones[0]);
        var giving = Giving(hisLayers, self, target, herClip, herBinding);
        var layers = ShaftLayers(hisLayers, giving);
        MotionLinkSet? links = null;
        LinkTrack? opening = null;
        if (giving != null)
        {
            opening = OpeningTrack(herPlayed, MotionLooks.PartnerOwn(herLayers), target, herSkin, 1 / ratio, token);
            links = new MotionLinkSet(ImmutableDictionary<string, LinkTrack>.Empty.WithComparers(StringComparer.Ordinal).Add(giving.Key, opening));
        }
        var edited = hisPlayed.CloneInto(buffer?.Value);
        if (buffer != null)
            buffer.Value = edited;
        MotionEvaluator.Apply(edited, layers, token, links);
        return new LinkTrack(Sampled(hisPlayed, shaft, ratio, opening, false, token), Sampled(edited, shaft, ratio, opening, true, token), hisPlayed.Duration,
            shaft.Length + (opening != null ? 2 : 1), opening != null ? shaft.Length + 1 : -1, herSkin);
    }

    /// <summary>
    /// His layers that run for <see cref="ShaftTrack"/>, in order: his own edits, as a partner track carries them
    /// (<see cref="MotionLooks.PartnerOwn"/>), with <paramref name="giving"/>, the layer that gives into her, kept where it stands.
    /// </summary>
    internal static ImmutableArray<MotionLayer> ShaftLayers(IReadOnlyList<MotionLayer> hisLayers, MotionLayer? giving) =>
        MotionPins.WithoutPartnerPins(hisLayers.Where(layer => ReferenceEquals(layer, giving) ||
                                                               layer.Kind is not (MotionLayerKind.Link or MotionLayerKind.Penetration or MotionLayerKind.Impact) &&
                                                               !MotionLooks.FollowsPartner(layer)));

    /// <summary>
    /// <paramref name="clip"/>'s shaft joints and tip at each sample, in model space, positions times <paramref name="ratio"/>; the tip
    /// turned as the last bone. With <paramref name="opening"/>, its transform at the sample's frame follows the tip (<paramref name="after"/>
    /// her edits or before them), its position times <paramref name="ratio"/> too.
    /// </summary>
    private static ImmutableArray<MotionTransform> Sampled(MotionClip clip, ImmutableArray<int> shaft, float ratio, LinkTrack? opening, bool after, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        // The last shaft bone and its parents, root first: composing just them gives what ModelSpace does for the shaft.
        var chain = new List<int>();
        for (var b = shaft[^1]; b >= 0; b = skeleton.Bones[b].Parent)
            chain.Add(b);
        chain.Reverse();
        var local = new MotionTransform[clip.Bones];
        var model = new MotionTransform[clip.Bones];
        var points = new Vector3[shaft.Length + 1];
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples * (points.Length + (opening != null ? 1 : 0)));
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            // The whole row: the tip reads the last bone's children.
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            model[chain[0]] = local[chain[0]];
            for (var c = 1; c < chain.Count; c++)
                model[chain[c]] = MotionEvaluator.Compose(model[chain[c - 1]], local[chain[c]]);
            PenetrationSolver.Points(skeleton, local, model, shaft.AsSpan(), points);
            for (var k = 0; k < shaft.Length; k++)
                samples.Add(model[shaft[k]] with { Position = points[k] * ratio });
            samples.Add(model[shaft[^1]] with { Position = points[^1] * ratio });
            if (opening != null)
            {
                var (before, edited) = opening.At(clip.Frame(i));
                var at = after ? edited : before;
                samples.Add(at with { Position = at.Position * ratio });
            }
        }
        return samples.MoveToImmutable();
    }

    /// <summary>
    /// What a penetration layer works on in a skeleton, found once per clip: a giving layer's shaft, or a receiving layer's opening, its
    /// sides and the hips, with the body's left as <see cref="PenetrationSolver.Left"/> has it for hips turned to no rotation.
    /// <see cref="Back"/> says the opening bone goes back along the skin as the sides part (the vagina's,
    /// <see cref="PenetrationSolver.Backward"/>), not in along the canal. <see cref="Moved"/> is what it writes back.
    /// </summary>
    private sealed record Plan(ImmutableArray<int> Shaft, int Opening, int SideLeft, int SideRight, int Hips, Vector3 Left, int[] Moved, bool Back = false);

    /// <summary>Penetration layer <paramref name="penetration"/>'s plan on <paramref name="skeleton"/>. Throws <see cref="MotionEvaluator.Missing"/> for a bone it needs that the skeleton lacks.</summary>
    private static Plan PlanOf(SkeletonDescription skeleton, Dictionary<string, int> index, MotionPenetration penetration)
    {
        if (penetration.Role == PenetrationRole.Giving)
        {
            var shaft = Shaft(skeleton, index);
            return shaft.IsEmpty ? throw MotionEvaluator.Missing(ShaftBones[0]) : new Plan(shaft, -1, -1, -1, -1, Vector3.Zero, [.. shaft]);
        }
        int Bone(string name) => index.TryGetValue(name, out var found) ? found : throw MotionEvaluator.Missing(name);
        var (leftName, rightName) = Sides(penetration.Target);
        var opening = Bone(Opening(penetration.Target));
        var left = Bone(leftName);
        var right = Bone(rightName);
        var hips = index.TryGetValue(PinChains.Hips, out var kosi) ? kosi : -1;
        // Left builds the rest pose's model space on every call: once here with the hips unturned, then turned as each pose turns them.
        var unturned = new MotionTransform[skeleton.Bones.Length];
        Array.Fill(unturned, MotionTransform.Identity);
        return new Plan([], opening, left, right, hips, PenetrationSolver.Left(skeleton, index, unturned), [opening, left, right],
            penetration.Target == PenetrationTarget.Vagina);
    }

    /// <summary>
    /// The layer on one pose (<paramref name="local"/> and its <paramref name="model"/> space, kept in step) at timeline
    /// <paramref name="frame"/>, by <paramref name="weight"/>: giving curls the shaft through the opening <paramref name="track"/> has
    /// there after the partner's edits (the skin opening when her body was read); receiving parts the sides and pulls the opening bone
    /// (the vagina's back along the skin, the anus's in along the canal) for
    /// the shaft's points it has there, a track with fewer than two leaving them, its depth read in the opening the shaft aimed at when
    /// the track carries it (<see cref="LinkTrack.Opening"/>), else in her own skin opening (<see cref="LinkTrack.Skin"/>, turned as the
    /// opening bone), else at the opening bone's joint. Receiving holds the opening <paramref name="open"/> (0 to 1) when given: the
    /// bake's, eased shut over time (<see cref="Opens"/>); else as the shaft holds it on this pose (<see cref="Opened"/>). What the bake
    /// and the one-frame pass both run, so they differ only while the opening eases shut.
    /// </summary>
    private static void Pose(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, Dictionary<string, int> index,
        MotionPenetration penetration, Plan plan, LinkTrack track, float frame, float weight, float? open = null)
    {
        if (!(weight > 0))
            return;
        if (penetration.Role == PenetrationRole.Giving)
        {
            PenetrationSolver.Give(skeleton, local, model, plan.Shaft.AsSpan(), track.At(frame).After, weight);
            return;
        }
        var held = open ?? Opened(model, index, plan, track, frame);
        var left = plan.Hips < 0 ? plan.Left : Vector3.Transform(plan.Left, Quaternion.Normalize(model[plan.Hips].Rotation));
        Vector3? back = plan.Back ? PenetrationSolver.Backward(model[plan.Opening]) : null;
        PenetrationSolver.Part(skeleton, local, model, plan.Opening, plan.SideLeft, plan.SideRight, left, held, penetration.Spread, weight, back);
    }

    /// <summary>
    /// How far open the shaft's points <paramref name="track"/> has at <paramref name="frame"/> hold a receiving layer's opening on her
    /// pose <paramref name="model"/> (<see cref="PenetrationSolver.Open"/>): read in the opening the shaft aimed at when the track
    /// carries it, else in her own skin opening, else at the opening bone's joint. 0 for a track with fewer than two points.
    /// </summary>
    private static float Opened(MotionTransform[] model, Dictionary<string, int> index, Plan plan, LinkTrack track, float frame)
    {
        var count = track.Opening >= 0 ? track.Width - 1 : track.Width;
        if (count < 2)
            return 0;
        Span<Vector3> points = count <= 64 ? stackalloc Vector3[count] : new Vector3[count];
        for (int k = 0, n = 0; k < track.Width; k++)
            if (k != track.Opening)
                points[n++] = track.At(frame, k).After.Position;
        MotionTransform? aimed = track.Opening >= 0 ? track.At(frame, track.Opening).After
            : track.Skin?.At(model, index) is { } skin ? model[plan.Opening] with { Position = skin }
            : null;
        return PenetrationSolver.Open(points, model[plan.Opening], aimed);
    }

    /// <summary>
    /// How far open receiving layer <paramref name="layer"/> holds the opening at each sample of <paramref name="clip"/> as it stands, 0
    /// to 1 before its spread and weight; 0 outside the layer. Over the samples inside it, in order (round once first when the layer
    /// wraps a loop, so the first sample carries on from the last), it is how far the shaft holds it open (<see cref="Opened"/>)
    /// until that drops faster than the opening shuts: then it eases from where it was to shut over <see cref="CloseTime"/>, unless the
    /// shaft holds it wider again first.
    /// </summary>
    private static float[] Opens(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, Plan plan, LinkTrack track, float end, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var raw = new float[clip.Samples];
        var inside = new List<int>();
        var local = new MotionTransform[clip.Bones];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            if (!MotionEvaluator.Inside(layer, frame, end))
                continue;
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            raw[i] = Opened(MotionEvaluator.ModelSpace(skeleton, local), index, plan, track, frame);
            inside.Add(i);
        }
        var opens = new float[clip.Samples];
        var closing = CloseTime * TimelineDocument.Fps;
        float from = 0, since = 0;
        void Step(int i, float frame, bool write)
        {
            var easing = from * (1 - AnimationPoseRules.SmoothStep(Math.Clamp((frame - since) / closing, 0, 1)));
            var open = easing;
            if (raw[i] >= easing)
            {
                open = from = raw[i];
                since = frame;
            }
            if (write)
                opens[i] = open;
        }
        // The loop's last sample is its first, one loop on: round once ending there, then on from it.
        if (MotionEvaluator.Wraps(layer, clip.Loops ? end : 0))
        {
            var loop = clip.Frame(clip.Samples - 1);
            foreach (var i in inside)
                Step(i, clip.Frame(i) - loop, false);
        }
        foreach (var i in inside)
            Step(i, clip.Frame(i), true);
        return opens;
    }

    /// <summary>
    /// Penetration layer <paramref name="layer"/> over <paramref name="clip"/>, sample by sample, following <paramref name="track"/>; only
    /// the bones it moves are written back, so the rest keep their values exactly. A giving follow first moves the hips toward the
    /// opening by its weight (<see cref="FollowMoves"/>), the held feet planted where the sample has them, as a hips link moves them, and
    /// no further than the legs keep them planted (<see cref="FollowHips"/>); a
    /// sample whose hips moved writes every bone back. A receiving layer holds the opening as <see cref="Opens"/> eases it, so it
    /// never snaps shut as the shaft comes out. <paramref name="hipsOnHara"/> says <see cref="MotionEvaluator.Apply"/> moves the
    /// hips' move onto <c>n_hara</c> after this layer, which carries the back too, so the back keeps its own spot here. A giving layer
    /// does nothing with a track wider than one transform: a receiving layer's, left under its key after a role switch.
    /// </summary>
    public static void Apply(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, LinkTrack track, float end, bool hipsOnHara, CancellationToken token)
    {
        if (layer.Penetration is not { } penetration || Stale(penetration, track))
            return;
        var skeleton = clip.Skeleton;
        var plan = PlanOf(skeleton, index, penetration);
        Vector3[]? moves = null;
        int hips = -1, carried = -1;
        var anchors = ImmutableArray<HipAnchor>.Empty;
        if (penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow })
        {
            hips = index.TryGetValue(PinChains.Hips, out var kosi) ? kosi : throw MotionEvaluator.Missing(PinChains.Hips);
            carried = HipSolver.Carried(skeleton);
            anchors = HipSolver.Anchors(skeleton, penetration.Holds);
            moves = FollowMoves(clip, layer, plan.Shaft, track, end, token);
        }
        var opens = penetration.Role == PenetrationRole.Receiving ? Opens(clip, layer, index, plan, track, end, token) : null;
        var local = new MotionTransform[clip.Bones];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            var weight = MotionEvaluator.Weight(layer, frame, end);
            if (weight <= 0)
                continue;
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            var moved = moves != null && moves[i] != Vector3.Zero;
            if (moved)
            {
                var start = model.ToArray();
                var back = carried >= 0 ? local[carried].Position : Vector3.Zero;
                FollowHips(skeleton, local, model, hips, moves![i] * weight, anchors, start);
                if (hipsOnHara && carried >= 0)
                {
                    local[carried] = local[carried] with { Position = back };
                    PinSolver.Refresh(skeleton, local, model, carried);
                }
            }
            Pose(skeleton, local, model, index, penetration, plan, track, frame, weight, opens?[i]);
            if (moved)
                for (var b = 0; b < local.Length; b++)
                    clip.Set(i, b, local[b]);
            else
                foreach (var b in plan.Moved)
                    clip.Set(i, b, local[b]);
        }
    }

    /// <summary>How many halvings <see cref="FollowHips"/> takes to find how far the hips may go: within 1/4096 of the move.</summary>
    private const int FollowSteps = 12;

    /// <summary>
    /// Moves the hips by <paramref name="move"/> (model space) with the held feet planted (<see cref="HipSolver.Solve"/>), or by as much
    /// of it as keeps every held foot within <see cref="PlantedMiss"/> of its spot in <paramref name="start"/>: past the legs' reach the
    /// hips stop short, so the shaft goes shallower instead of the feet slipping. <paramref name="local"/> and <paramref name="model"/>
    /// (<paramref name="start"/> on entry) change in place, kept in step.
    /// </summary>
    private static void FollowHips(SkeletonDescription skeleton, MotionTransform[] local, MotionTransform[] model, int hips, Vector3 move,
        ImmutableArray<HipAnchor> anchors, MotionTransform[] start)
    {
        var was = anchors.IsEmpty ? local : local.ToArray();
        HipSolver.Solve(skeleton, local, model, hips, start[hips].Position + move, anchors.AsSpan(), start);
        if (anchors.IsEmpty || Slip(model, anchors, start) <= PlantedMiss)
            return;
        var trial = new MotionTransform[local.Length];
        var trialModel = new MotionTransform[model.Length];
        MotionTransform[]? best = null, bestModel = null;
        float low = 0, high = 1;
        for (var step = 0; step < FollowSteps; step++)
        {
            var share = (low + high) / 2;
            Array.Copy(was, trial, was.Length);
            Array.Copy(start, trialModel, start.Length);
            HipSolver.Solve(skeleton, trial, trialModel, hips, start[hips].Position + move * share, anchors.AsSpan(), start);
            if (Slip(trialModel, anchors, start) > PlantedMiss)
            {
                high = share;
                continue;
            }
            low = share;
            (best, bestModel) = ((MotionTransform[])trial.Clone(), (MotionTransform[])trialModel.Clone());
        }
        // Not even a sliver of the move keeps them planted: the hips stay.
        Array.Copy(best ?? was, local, local.Length);
        Array.Copy(bestModel ?? start, model, model.Length);
    }

    /// <summary>How far the held foot furthest off its spot in <paramref name="start"/> is.</summary>
    private static float Slip(MotionTransform[] model, ImmutableArray<HipAnchor> anchors, MotionTransform[] start)
    {
        var slip = 0f;
        foreach (var anchor in anchors)
            slip = Math.Max(slip, Vector3.Distance(model[anchor.Bone].Position, start[anchor.Bone].Position));
        return slip;
    }

    /// <summary>
    /// How far a giving follow moves the hips at each sample of <paramref name="clip"/> as it stands, in model space, before the layer's
    /// weight; nothing outside the layer. Over the samples inside it, in order (round once first when the layer wraps a loop, so the
    /// first sample carries on from the last), the shaft's own depth is its length less the distance from its top joint to the opening
    /// <paramref name="track"/> has there, and the depth kept starts at 0. While the shaft reaches (its depth at least 0, or once the
    /// hips follow, at least the depth kept) the hips stay and the depth kept is its depth; else the hips follow, moving the depth kept
    /// less its depth straight from the top joint toward the opening, so the top ends the depth kept short of the shaft's length from it
    /// and the hips never move away from her. A sample whose depth isn't finite moves nothing and changes nothing.
    /// </summary>
    private static Vector3[] FollowMoves(MotionClip clip, MotionLayer layer, ImmutableArray<int> shaft, LinkTrack track, float end, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var depths = new float[clip.Samples];
        var ways = new Vector3[clip.Samples];
        var inside = new List<int>();
        var local = new MotionTransform[clip.Bones];
        var points = new Vector3[shaft.Length + 1];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            if (!MotionEvaluator.Inside(layer, frame, end))
                continue;
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            PenetrationSolver.Points(skeleton, local, MotionEvaluator.ModelSpace(skeleton, local), shaft.AsSpan(), points);
            var toward = track.At(frame).After.Position - points[0];
            var reach = toward.Length();
            var depth = PenetrationSolver.Length(points) - reach;
            if (!float.IsFinite(depth))
                continue;
            depths[i] = depth;
            ways[i] = reach > 0 ? toward / reach : Vector3.Zero;
            inside.Add(i);
        }
        var moves = new Vector3[clip.Samples];
        var keep = 0f;
        var following = false;
        void Step(int i, bool write)
        {
            var depth = depths[i];
            if (following ? depth >= keep : depth >= 0)
            {
                following = false;
                keep = depth;
                return;
            }
            following = true;
            if (write)
                moves[i] = ways[i] * (keep - depth);
        }
        if (MotionEvaluator.Wraps(layer, clip.Loops ? end : 0))
            foreach (var i in inside)
                Step(i, false);
        foreach (var i in inside)
            Step(i, true);
        return moves;
    }

    /// <summary>
    /// Penetration layer <paramref name="layer"/> on one pose at <paramref name="frame"/>, by <paramref name="weight"/>, in place, as
    /// <see cref="Apply"/> does on a sample. A giving follow's hips stay, and a receiving layer opens as far as the shaft holds it on
    /// this pose, without the bake's easing shut: both come from the samples before, which one pose doesn't have, so the Bones window
    /// reads the bake for them (<c>BonePosing.TakesWholeClip</c>).
    /// </summary>
    public static void ApplyAt(SkeletonDescription skeleton, MotionTransform[] pose, MotionLayer layer, Dictionary<string, int> index, LinkTrack track, float frame, float weight)
    {
        if (layer.Penetration is not { } penetration || !(weight > 0) || Stale(penetration, track))
            return;
        Pose(skeleton, pose, MotionEvaluator.ModelSpace(skeleton, pose), index, penetration, PlanOf(skeleton, index, penetration), track, frame, weight);
    }

    /// <summary>Whether <paramref name="track"/> is another role's than <paramref name="penetration"/>'s: a giving layer follows a one-wide opening track.</summary>
    private static bool Stale(MotionPenetration penetration, LinkTrack track) => penetration.Role == PenetrationRole.Giving && track.Width != 1;
}
