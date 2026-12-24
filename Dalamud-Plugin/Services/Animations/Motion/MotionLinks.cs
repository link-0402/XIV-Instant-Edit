using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A link's partner input: <see cref="Width"/> of the partner's model transforms at each of the partner clip's samples, in sample
/// order (a bone's for a link, a shaft's joints and tip for a penetration), <see cref="Before"/> as the clip plays and
/// <see cref="After"/> with the partner's own edits, positions already in this character's size. The samples sit on a uniform grid
/// from 0 to <see cref="Duration"/> seconds, as a <see cref="MotionClip"/>'s. Immutable.
/// </summary>
internal sealed class LinkTrack
{
    public LinkTrack(ImmutableArray<MotionTransform> before, ImmutableArray<MotionTransform> after, float duration, int width = 1, int opening = -1,
        SkinPoint? skin = null)
    {
        if (before.IsDefaultOrEmpty || after.IsDefault || before.Length != after.Length)
            throw new ArgumentException("A link track needs the same number of frames after the partner's edits as before, at least one.");
        if (width < 1 || before.Length % width != 0)
            throw new ArgumentException("A link track needs a whole number of transforms per sample.", nameof(width));
        if (opening < -1 || opening >= width)
            throw new ArgumentOutOfRangeException(nameof(opening), "The opening has to be one of a sample's transforms.");
        Width = width;
        Opening = opening;
        Before = before;
        After = after;
        Duration = float.IsFinite(duration) && duration > 0 ? duration : 0;
        Skin = skin;
        Print = Fingerprint(before, after, Duration, width, opening, skin);
        for (var i = 0; i < before.Length && !Carries; i++)
            Carries = before[i] != after[i];
    }

    /// <summary>Whether the partner's edits move the bone at some sample: a track that carries nothing changes nothing.</summary>
    public bool Carries { get; }

    public ImmutableArray<MotionTransform> Before { get; }
    public ImmutableArray<MotionTransform> After { get; }
    public float Duration { get; }

    /// <summary>How many transforms each sample holds.</summary>
    public int Width { get; }

    /// <summary>
    /// Which of a sample's transforms is the opening the partner's shaft aimed at, -1 for none: a shaft track carries it last when the
    /// partner's giving layer ran (<see cref="MotionPenetrations.ShaftTrack"/>).
    /// </summary>
    public int Opening { get; }

    /// <summary>
    /// The skin opening of the side that reads the track, for a receiving layer whose partner has no giving layer: its depth is read
    /// there (<see cref="MotionPenetrations.ShaftTrack"/>). Null for every other track.
    /// </summary>
    public SkinPoint? Skin { get; }

    public int Samples => Before.Length / Width;

    /// <summary>
    /// The track's content as 16 hex digits: the same for two tracks with the same samples, width, opening, skin and duration, bit for
    /// bit, whatever their instances. What a save remembers of a link, so a partner rebuilt to the same content doesn't make the clip unsaved.
    /// </summary>
    public string Print { get; }

    // FNV-1a over the float bits, 64 bits wide: stable across runs and machines, so a journal can keep it. The width goes in only
    // when it isn't 1, the opening only when there is one and the skin only when it is set, so other tracks print as they did before
    // tracks had them.
    private static string Fingerprint(ImmutableArray<MotionTransform> before, ImmutableArray<MotionTransform> after, float duration, int width, int opening,
        SkinPoint? skin)
    {
        var hash = 14695981039346656037UL;
        void Add(float value)
        {
            var bits = BitConverter.SingleToUInt32Bits(value);
            for (var i = 0; i < 4; i++, bits >>= 8)
                hash = (hash ^ (bits & 0xFF)) * 1099511628211UL;
        }
        void AddAll(ImmutableArray<MotionTransform> samples)
        {
            foreach (var t in samples)
            {
                Add(t.Position.X); Add(t.Position.Y); Add(t.Position.Z);
                Add(t.Rotation.X); Add(t.Rotation.Y); Add(t.Rotation.Z); Add(t.Rotation.W);
                Add(t.Scale.X); Add(t.Scale.Y); Add(t.Scale.Z);
            }
        }
        Add(duration);
        Add(before.Length);
        if (width != 1)
            Add(width);
        if (opening >= 0)
            Add(opening);
        if (skin != null)
            foreach (var c in skin.Print)
                hash = (hash ^ c) * 1099511628211UL;
        AddAll(before);
        AddAll(after);
        return hash.ToString("x16");
    }

    /// <summary>
    /// The partner bone at timeline <paramref name="frame"/>, between the partner's samples there: its first sample before
    /// the partner's start and its last from the partner's end on, so a shorter partner holds where it ended. A wide track's first transform.
    /// </summary>
    public (MotionTransform Before, MotionTransform After) At(float frame) => At(frame, 0);

    /// <summary>Transform <paramref name="part"/> (0 to <see cref="Width"/> - 1) of each sample at timeline <paramref name="frame"/>, as <see cref="At(float)"/> gives the first.</summary>
    public (MotionTransform Before, MotionTransform After) At(float frame, int part)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(part);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(part, Width);
        var at = Duration <= 0 || !float.IsFinite(frame) ? 0 : Math.Clamp(frame / TimelineDocument.Fps / Duration, 0, 1) * (Samples - 1);
        var low = Math.Min((int)at, Samples - 1);
        var high = Math.Min(low + 1, Samples - 1);
        var t = at - low;
        (low, high) = (low * Width + part, high * Width + part);
        return (MotionEvaluator.Lerp(Before[low], Before[high], t), MotionEvaluator.Lerp(After[low], After[high], t));
    }
}

/// <summary>
/// The partner tracks of a document's link layers, by layer key. A layer without one stays off. Callers compare sets by
/// reference, so a set is replaced only when a track was added, replaced or removed.
/// </summary>
internal sealed class MotionLinkSet
{
    public static readonly MotionLinkSet Empty = new(ImmutableDictionary<string, LinkTrack>.Empty.WithComparers(StringComparer.Ordinal));

    public MotionLinkSet(ImmutableDictionary<string, LinkTrack> tracks) => Tracks = tracks;

    public ImmutableDictionary<string, LinkTrack> Tracks { get; }

    /// <summary>The track of the link layer keyed <paramref name="layerKey"/>; null when it has none.</summary>
    public LinkTrack? For(string layerKey) => Tracks.GetValueOrDefault(layerKey);
}

/// <summary>What link layers do with their partner tracks. Pure.</summary>
internal static class MotionLinks
{
    /// <summary>
    /// Whether link layer <paramref name="layer"/> may change the motion once its partner's track is there: on, with some
    /// weight and a pull, and with its link. What code that has no tracks asks; false for other kinds.
    /// </summary>
    public static bool MayChange(MotionLayer layer) =>
        layer.Kind == MotionLayerKind.Link && layer.Amount > 0 && layer.Link != null && MotionEvaluator.Weighted(layer);

    /// <summary>No prints: the one empty instance.</summary>
    public static readonly ImmutableDictionary<string, string> NoPrints = ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// The <see cref="LinkTrack.Print"/> of each partner track an active layer of <paramref name="motion"/> follows with <paramref name="links"/>
    /// (<see cref="Following"/>), by track key: what a save or a preview bakes the links as. Layers that are off have none.
    /// </summary>
    public static ImmutableDictionary<string, string> Prints(IReadOnlyList<MotionLayer> motion, MotionLinkSet? links)
    {
        if (links == null || links.Tracks.IsEmpty)
            return NoPrints;
        var prints = NoPrints.ToBuilder();
        foreach (var layer in motion)
            foreach (var (key, track) in Following(layer, links))
                prints[key] = track.Print;
        return prints.Count == 0 ? NoPrints : prints.ToImmutable();
    }

    /// <summary>
    /// Whether <paramref name="layer"/> follows a partner track: a link layer, a look-at layer that follows a partner, a pin layer with a pin
    /// on a partner's bone, a penetration layer, an impact layer a partner hits, or a Fix clipping layer that keeps out of a partner's body.
    /// </summary>
    public static bool Tracked(MotionLayer layer) => layer.Kind == MotionLayerKind.Link || MotionLooks.FollowsPartner(layer) || MotionPins.FollowsPartner(layer) ||
                                                     MotionPenetrations.FollowsPartner(layer) || MotionImpacts.FollowsPartner(layer) || ClipPartners.FollowsPartner(layer);

    /// <summary>
    /// The keys of the partner tracks <paramref name="layer"/> follows: a link's, a look's or a penetration's own key, a pin layer's
    /// <see cref="MotionPins.TrackKey"/> per pin on a partner's bone.
    /// </summary>
    public static IEnumerable<string> TrackKeys(MotionLayer layer) =>
        layer.Kind == MotionLayerKind.Pin ? layer.Pins.Where(MotionPins.FollowsPartner).Select(pin => MotionPins.TrackKey(layer.Key, pin.Bone))
        : Tracked(layer) ? [layer.Key] : [];

    /// <summary>
    /// The partner tracks in <paramref name="links"/> that change what active <paramref name="layer"/> does, by track key: a link's or a
    /// look's, and the track of each acting pin on a partner's bone (<see cref="PinLayers.Acting"/>).
    /// </summary>
    private static IEnumerable<(string Key, LinkTrack Track)> Following(MotionLayer layer, MotionLinkSet links)
    {
        if (!Tracked(layer) || !MotionEvaluator.Active(layer, links))
            yield break;
        if (layer.Kind != MotionLayerKind.Pin)
        {
            // An impact layer also hit by its own hands, and a Fix clipping layer, are on without their partner's track.
            if (links.For(layer.Key) is { } track)
                yield return (layer.Key, track);
            yield break;
        }
        foreach (var pin in PinLayers.Acting(layer))
            if (pin.Partner != null && links.For(MotionPins.TrackKey(layer.Key, pin.Bone)) is { } track)
                yield return (MotionPins.TrackKey(layer.Key, pin.Bone), track);
    }

    /// <summary>Whether two sets of prints hold the same links with the same content.</summary>
    public static bool SamePrints(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        ReferenceEquals(a, b) || a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var print) && print == pair.Value);

    /// <summary>
    /// Whether an active layer of <paramref name="motion"/> that follows a partner track (<see cref="Tracked"/>) follows one in
    /// <paramref name="links"/> whose content isn't the print <paramref name="saved"/> holds for it, or has no saved print (it was off
    /// when saved) and carries something, or is a look at a partner or a pin on one, which move the bone whether or not the partner has
    /// edits: the partner changed since. A layer that is off now counts for nothing.
    /// </summary>
    public static bool Unsaved(IReadOnlyList<MotionLayer> motion, MotionLinkSet links, IReadOnlyDictionary<string, string> saved)
    {
        if (links.Tracks.IsEmpty)
            return false;
        foreach (var layer in motion)
            foreach (var (key, track) in Following(layer, links))
                if (saved.TryGetValue(key, out var print) ? print != track.Print : track.Carries || layer.Kind != MotionLayerKind.Link)
                    return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="motion"/> already has a link layer joining <paramref name="link"/>'s bone to the same partner's same bone,
    /// on or off: a second one would move the bone twice as far. A prop's link to its owner (<see cref="MotionLink.Owner"/>) is never a link to You.
    /// </summary>
    public static bool HasLink(IReadOnlyList<MotionLayer> motion, MotionLink link)
    {
        foreach (var layer in motion)
            if (layer is { Kind: MotionLayerKind.Link, Link: { } known } && known.Partner == link.Partner && known.Owner == link.Owner &&
                known.Bone == link.Bone && known.PartnerBone == link.PartnerBone)
                return true;
        return false;
    }

    /// <summary>
    /// Where the partner's edit takes this bone, <paramref name="current"/> in model space, as if it were attached to the partner's bone:
    /// the partner's move from <paramref name="before"/> to <paramref name="after"/>, and its turn about the partner bone's spot. With
    /// <paramref name="holdTurn"/> the bone turns with it too, else it keeps its own turn. <paramref name="current"/> itself when the
    /// partner didn't move.
    /// </summary>
    public static MotionTransform Aim(MotionTransform current, MotionTransform before, MotionTransform after, bool holdTurn)
    {
        if (before == after)
            return current;
        var turn = Quaternion.Normalize(Quaternion.Normalize(after.Rotation) * Quaternion.Inverse(Quaternion.Normalize(before.Rotation)));
        return current with
        {
            Position = after.Position + Vector3.Transform(current.Position - before.Position, turn),
            Rotation = holdTurn ? Quaternion.Normalize(turn * current.Rotation) : current.Rotation,
        };
    }

    /// <summary>The pin on <paramref name="link"/>'s bone whose chain it bends: its top, bend and turn, relative to the character.</summary>
    public static MotionPin AsPin(MotionLink link) => new(link.Bone, link.HoldTurn, null, link.Top, false, PinSensitivity.Normal, link.Bend);

    /// <summary>
    /// The bones link layer <paramref name="layer"/> may write, by index, ascending: on the hips, the hips, the back they carry and
    /// what bends round the held bones; on another bone, the chain it bends and the bone. None when nothing can bend or for other
    /// kinds. For the views and <see cref="MotionSymmetry.Animated"/>. Throws for a linked bone or top the skeleton lacks; held bones
    /// it lacks are left out. A link to the owner's bone (<see cref="MotionLink.Owner"/>) writes its own bone only.
    /// </summary>
    public static ImmutableArray<int> Moved(SkeletonDescription skeleton, MotionLayer layer)
    {
        if (layer is not { Kind: MotionLayerKind.Link, Link: { } link })
            return [];
        if (link.Owner)
            return [MotionEvaluator.Index(skeleton).TryGetValue(link.Bone, out var own) ? own : throw MotionEvaluator.Missing(link.Bone)];
        if (link.Bone != PinChains.Hips)
            return [.. PinLayers.Changed(skeleton, AsPin(link)).Order()];
        var index = MotionEvaluator.Index(skeleton);
        var bones = new SortedSet<int> { index.TryGetValue(PinChains.Hips, out var hips) ? hips : throw MotionEvaluator.Missing(PinChains.Hips) };
        if (HipSolver.Carried(skeleton) is >= 0 and var carried)
            bones.Add(carried);
        var anchors = HipSolver.Anchors(skeleton, link.Holds).AsSpan();
        bones.UnionWith(HipSolver.Back(anchors));
        bones.UnionWith(HipSolver.Turned(anchors));
        return [.. bones];
    }

    /// <summary>
    /// The partner's link back to <paramref name="link"/>: the first of <paramref name="partnerLayers"/> that links from the workspace
    /// <paramref name="self"/> (null for You), with this link's bones the other way round. Null when the partner doesn't link back.
    /// </summary>
    public static MotionLayer? LinkBack(IReadOnlyList<MotionLayer> partnerLayers, MotionLink link, Guid? self)
    {
        foreach (var layer in partnerLayers)
            if (layer is { Kind: MotionLayerKind.Link, Link: { } back } && back.Partner == self &&
                back.Bone == link.PartnerBone && back.PartnerBone == link.Bone)
                return layer;
        return null;
    }

    /// <summary>
    /// The partner's own edits, what a link carries: its layers above <paramref name="linkBack"/> (all of them when it is null), in
    /// order, without links, looks at a partner, penetrations or pins on a partner's bone. Links never carry what follows a partner track,
    /// so two links between the same clips, or a link and a look, a pin or a penetration, can't feed each other.
    /// A Fix clipping layer stays in, and keeps out of its partner when <see cref="Track"/> gets its body track: that one is built from
    /// <see cref="MotionLooks.PartnerOwn"/> with no track at all (<see cref="ClipPartners.Track"/>), so it never comes back round.
    /// </summary>
    public static ImmutableArray<MotionLayer> Own(IReadOnlyList<MotionLayer> partnerLayers, MotionLayer? linkBack)
    {
        var own = ImmutableArray.CreateBuilder<MotionLayer>();
        foreach (var layer in partnerLayers)
        {
            if (linkBack != null && ReferenceEquals(layer, linkBack))
                break;
            // An impact may read a partner too, and only jiggles soft bones no partner reads.
            if (layer.Kind is not (MotionLayerKind.Link or MotionLayerKind.Penetration or MotionLayerKind.Impact) && !MotionLooks.FollowsPartner(layer))
                own.Add(layer);
        }
        return MotionPins.WithoutPartnerPins(own);
    }

    /// <summary>
    /// The track of a link to <paramref name="partnerBone"/> on the partner's clip as <paramref name="played"/>: the bone in model space
    /// as played and with the partner's <paramref name="own"/> edits, positions times <paramref name="ratio"/> (partner size over this
    /// character's). Leaves <paramref name="played"/> as it was. Throws <see cref="MotionEvaluator.Missing"/> for a bone the partner's
    /// skeleton lacks. With <paramref name="buffer"/> the edits apply to the clip it holds when that fits (<see cref="MotionClip.CloneInto"/>),
    /// and it then holds the clip they applied to, for the next build. <paramref name="fixes"/> holds the body tracks the partner's Fix
    /// clipping layers follow, so its hands are where it shows and saves them.
    /// </summary>
    public static LinkTrack Track(MotionClip played, IReadOnlyList<MotionLayer> own, string partnerBone, float ratio, CancellationToken token,
        System.Runtime.CompilerServices.StrongBox<MotionClip?>? buffer = null, MotionLinkSet? fixes = null)
    {
        if (!float.IsFinite(ratio) || ratio <= 0)
            throw new ArgumentOutOfRangeException(nameof(ratio), "The partners' size ratio is invalid.");
        var bone = MotionEvaluator.Index(played.Skeleton).TryGetValue(partnerBone, out var found) ? found : throw MotionEvaluator.Missing(partnerBone);
        var edited = played.CloneInto(buffer?.Value);
        if (buffer != null)
            buffer.Value = edited;
        MotionEvaluator.Apply(edited, own, token, fixes);
        return new LinkTrack(Sampled(played, bone, ratio, token), Sampled(edited, bone, ratio, token), played.Duration);
    }

    /// <summary><paramref name="clip"/>'s <paramref name="bone"/> in model space at each sample, as <see cref="MotionEvaluator.ModelSpace"/> gives it, positions times <paramref name="ratio"/>.</summary>
    private static ImmutableArray<MotionTransform> Sampled(MotionClip clip, int bone, float ratio, CancellationToken token)
    {
        // The bone and its parents, root first: composing just them gives what ModelSpace does for the bone.
        var chain = new List<int>();
        for (var b = bone; b >= 0; b = clip.Skeleton.Bones[b].Parent)
            chain.Add(b);
        chain.Reverse();
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples);
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var model = clip.Get(i, chain[0]);
            for (var c = 1; c < chain.Count; c++)
                model = MotionEvaluator.Compose(model, clip.Get(i, chain[c]));
            samples.Add(model with { Position = model.Position * ratio });
        }
        return samples.MoveToImmutable();
    }
}
