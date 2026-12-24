using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The soft areas an impact layer jiggles. Saved as numbers. No thighs: the game mutes every bone that could carry them (2026-12-08,
/// <see cref="BodyJiggleBones"/>).
/// </summary>
[Flags]
internal enum ImpactAreas : byte
{
    None = 0,
    Breasts = 1,
    Butt = 2,
    All = Breasts | Butt,
}

/// <summary>The partner's parts that hit an impact layer's areas. Saved as numbers.</summary>
[Flags]
internal enum ImpactHitters : byte
{
    None = 0,
    Hands = 1,
    /// <summary>The hips and the thighs.</summary>
    Hips = 2,
    Genitals = 4,
    All = Hands | Hips | Genitals,
}

/// <summary>One bone's share of a skin patch's point: the bone, its weight, and the point in that bone's rest space (<see cref="SkinPart"/>).</summary>
internal sealed record ImpactPart(string Bone, float Weight, Vector3 Point);

/// <summary>
/// A patch of an area's skin on one side, read from the drawn body: one point skinned across <paramref name="Parts"/> (as a
/// <see cref="SkinPoint"/>), standing for the skin within <paramref name="Radius"/> metres of it.
/// </summary>
internal sealed record ImpactPatch(JiggleArea Area, JiggleSide Side, ImmutableArray<ImpactPart> Parts, float Radius)
{
    public ImmutableArray<ImpactPart> Parts { get; init; } = Parts.IsDefault ? [] : Parts;
}

/// <summary>The skin an impact layer was read with: its areas' patches (<see cref="ImpactSkin"/>), none when the drawn body shows none of them.</summary>
internal sealed record ImpactBody(ImmutableArray<ImpactPatch> Patches)
{
    public ImmutableArray<ImpactPatch> Patches { get; init; } = Patches.IsDefault ? [] : Patches;
}

/// <summary>
/// What an impact layer jiggles and what hits it. <paramref name="Areas"/> are the soft areas it jiggles; <paramref name="OwnHands"/>
/// counts this clip's own palms as hitters. With <paramref name="PartnerClip"/> a partner's clip hits too: <paramref name="Partner"/> is
/// that workspace's preset Id, null for You, <paramref name="PartnerBinding"/> the clip's binding, as a link's (<see cref="MotionLink"/>),
/// and <paramref name="PartnerHits"/> the partner's parts that count. Each hit tilts the area's bones up to <paramref name="Tilt"/> degrees
/// and moves them up to <paramref name="Push"/> metres along the hit, wobbling back <paramref name="Wobble"/> times a second and dying away
/// over <paramref name="Settle"/> seconds. <paramref name="Sound"/> plays at each hit on this clip's sound lane, null for none.
/// <paramref name="Body"/> is the skin it was read with, null until read: without it the layer finds no hits.
/// </summary>
internal sealed record MotionImpact(ImpactAreas Areas, bool OwnHands = true, Guid? Partner = null, string? PartnerClip = null, int PartnerBinding = 0,
    ImpactHitters PartnerHits = ImpactHitters.All, float Tilt = MotionImpacts.DefaultTilt, float Push = MotionImpacts.DefaultPush,
    float Wobble = MotionImpacts.DefaultWobble, float Settle = MotionImpacts.DefaultSettle, StrokeSound? Sound = null, ImpactBody? Body = null);

/// <summary>
/// A hit an impact layer found: at <paramref name="Sample"/> (timeline <paramref name="Frame"/>) a hitter came onto <paramref name="Area"/>'s
/// <paramref name="Side"/> at <paramref name="Strength"/> (0 to 1), going <paramref name="Kick"/> (a unit way in model space, zero when
/// unknown) against the skin, which was at <paramref name="Skin"/>.
/// </summary>
internal readonly record struct ImpactHit(int Sample, float Frame, JiggleArea Area, JiggleSide Side, float Strength, Vector3 Kick, Vector3 Skin);

/// <summary>A hitter at one sample: a capsule from <paramref name="From"/> to <paramref name="To"/> (a ball when they meet), <paramref name="Radius"/> metres round.</summary>
internal readonly record struct ImpactShape(Vector3 From, Vector3 To, float Radius)
{
    /// <summary>A hitter that isn't there at this sample: a bone the skeleton lacks.</summary>
    public static readonly ImpactShape None = new(new Vector3(float.NaN), new Vector3(float.NaN), 0);

    public bool Present => float.IsFinite(From.X) && float.IsFinite(To.X);
}

/// <summary>What impact layers need, find and move. Pure.</summary>
internal static class MotionImpacts
{
    public const float DefaultTilt = 12, MaxTilt = 45;
    public const float DefaultPush = .015f, MaxPush = .05f;
    public const float DefaultWobble = 4, MinWobble = .5f, MaxWobble = 12;
    public const float DefaultSettle = .6f, MinSettle = .1f, MaxSettle = 3;

    /// <summary>A hitter touches the skin from this close, in metres. By eye.</summary>
    public const float Touch = .015f;
    /// <summary>A hitter that touched hits the same side again only once it is this much further off than <see cref="Touch"/>. By eye.</summary>
    public const float Release = .02f;
    /// <summary>The slowest a hitter comes onto the skin, in metres a second, for a hit: slower is a touch. By eye.</summary>
    public const float MinSpeed = .3f;
    /// <summary>The speed, in metres a second, of a hit at full strength. By eye.</summary>
    public const float FullSpeed = 2;
    /// <summary>The ball round a palm, in metres. By eye.</summary>
    public const float PalmRadius = .03f;
    /// <summary>The ball round a partner's hips (<c>j_kosi</c>), in metres. By eye.</summary>
    public const float HipsRadius = .1f;
    /// <summary>The capsule round a partner's thigh (<c>j_asi_a</c> to <c>j_asi_b</c>), in metres. By eye.</summary>
    public const float ThighRadius = .07f;
    /// <summary>The capsule round each piece of a partner's shaft, in metres. By eye.</summary>
    public const float ShaftRadius = .02f;
    /// <summary>The ball round each of a partner's testicles, in metres. By eye.</summary>
    public const float BallRadius = .03f;
    /// <summary>How far past a hit's own the hits on a bone may add up: the turn stays within this many times <see cref="MotionImpact.Tilt"/>.</summary>
    public const float Pile = 1.5f;

    /// <summary>
    /// The hitters a partner's hitter track holds at each sample (<see cref="HitterTrack"/>), each two transforms wide, by slot, with the
    /// part each belongs to: the palms, left first; the hips; the thighs, left first; the shaft's pieces, top first; the testicles, left first.
    /// </summary>
    public static readonly ImmutableArray<ImpactHitters> HitterSlots =
    [
        ImpactHitters.Hands, ImpactHitters.Hands,
        ImpactHitters.Hips, ImpactHitters.Hips, ImpactHitters.Hips,
        ImpactHitters.Genitals, ImpactHitters.Genitals, ImpactHitters.Genitals, ImpactHitters.Genitals, ImpactHitters.Genitals, ImpactHitters.Genitals,
        ImpactHitters.Genitals, ImpactHitters.Genitals,
    ];

    /// <summary>The bones a partner's thighs run between, per side: from the thigh's top to the knee.</summary>
    private static readonly ImmutableArray<(string From, string To)> ThighBones = [("j_asi_a_l", "j_asi_b_l"), ("j_asi_a_r", "j_asi_b_r")];
    private static readonly ImmutableArray<string> BallBones = ["iv_kougan_l", "iv_kougan_r"];

    private const float Tiny = 1e-6f;

    /// <summary>The bones a palm is the middle of, per side: the hand and the four fingers' first joints.</summary>
    private static readonly ImmutableArray<string> PalmBones = ["j_te", "j_hito_a", "j_naka_a", "j_kusu_a", "j_ko_a"];

    /// <summary>The areas an impact layer picks from, in the order a picker lists them.</summary>
    public static readonly ImmutableArray<JiggleArea> AreaList = [JiggleArea.Breasts, JiggleArea.Butt];

    /// <summary>The flag of <paramref name="area"/>; none for an area an impact layer doesn't jiggle.</summary>
    public static ImpactAreas Flag(JiggleArea area) => area switch
    {
        JiggleArea.Breasts => ImpactAreas.Breasts,
        JiggleArea.Butt => ImpactAreas.Butt,
        _ => ImpactAreas.None,
    };

    /// <summary>The areas of <see cref="AreaList"/> <paramref name="skeleton"/> has a bone of.</summary>
    public static ImpactAreas Present(SkeletonDescription skeleton) =>
        AreaList.Where(area => BodyJiggleBones.Has(skeleton, area)).Aggregate(ImpactAreas.None, (all, area) => all | Flag(area));

    /// <summary>Whether <paramref name="layer"/> is an impact layer with its record.</summary>
    public static bool IsImpact(MotionLayer layer) => layer is { Kind: MotionLayerKind.Impact, Impact: not null };

    /// <summary>Whether <paramref name="impact"/> names a partner's clip that hits.</summary>
    public static bool HasPartner(MotionImpact impact) => !string.IsNullOrEmpty(impact.PartnerClip);

    /// <summary>
    /// Whether <paramref name="layer"/> is an impact layer a partner's parts hit, on or off: it follows the partner's hitter track
    /// (<see cref="HitterTrack"/>), under its own key.
    /// </summary>
    public static bool FollowsPartner(MotionLayer layer) => IsImpact(layer) && HasPartner(layer.Impact!) && layer.Impact!.PartnerHits != ImpactHitters.None;

    /// <summary>Impact layer <paramref name="layer"/>'s partner as the link its track plans as (<see cref="FollowsPartner"/>): hips to hips.</summary>
    public static MotionLink AsLink(MotionLayer layer) => layer.Impact is { PartnerClip: { } clip } impact
        ? new MotionLink("j_kosi", impact.Partner, "j_kosi", clip, impact.PartnerBinding)
        : throw new ArgumentException("The layer doesn't follow a partner.", nameof(layer));

    /// <summary>
    /// Whether impact layer <paramref name="layer"/> may change the motion: on, with some weight and amount, an area ticked, its body
    /// read, and a hitter, own hands or a partner. What code that has no tracks asks; false for other layers.
    /// </summary>
    public static bool MayChange(MotionLayer layer) =>
        IsImpact(layer) && layer.Amount > 0 && MotionEvaluator.Weighted(layer) && Moves(layer.Impact!) &&
        (layer.Impact!.OwnHands || HasPartner(layer.Impact) && layer.Impact.PartnerHits != ImpactHitters.None);

    /// <summary>Whether <paramref name="impact"/> moves bones when hit: an area ticked, its body read, and a tilt or a push.</summary>
    public static bool Moves(MotionImpact impact) =>
        impact.Areas != ImpactAreas.None && impact.Body != null && (impact.Tilt > 0 || impact.Push > 0);

    /// <summary>
    /// Whether impact layer <paramref name="layer"/> looks for hits: it may change the motion (<see cref="MayChange"/>), or it has no tilt
    /// or push but a sound to play at each hit. What code that has no tracks asks; false for other layers.
    /// </summary>
    public static bool Searches(MotionLayer layer) =>
        MayChange(layer) || IsImpact(layer) && layer.Impact!.Sound != null && layer.Impact.Areas != ImpactAreas.None && layer.Impact.Body != null &&
        layer.Amount > 0 && MotionEvaluator.Weighted(layer) &&
        (layer.Impact.OwnHands || HasPartner(layer.Impact) && layer.Impact.PartnerHits != ImpactHitters.None);

    /// <summary>Throws when <paramref name="impact"/> can't be read: unknown areas or parts, a value out of range, a sound or a body that can't be read.</summary>
    public static void Validate(MotionImpact impact, string name)
    {
        if ((impact.Areas & ~ImpactAreas.All) != 0 || (impact.PartnerHits & ~ImpactHitters.All) != 0)
            throw new InvalidDataException($"{name} has impact settings that can't be read.");
        if (impact.PartnerClip is "" || impact.PartnerClip == null && impact.Partner != null || impact.PartnerBinding < 0)
            throw new InvalidDataException($"{name} follows a partner clip that can't be read.");
        if (!In(impact.Tilt, 0, MaxTilt) || !In(impact.Push, 0, MaxPush) || !In(impact.Wobble, MinWobble, MaxWobble) || !In(impact.Settle, MinSettle, MaxSettle))
            throw new InvalidDataException($"{name} has an impact setting out of range.");
        if (impact.Sound is { } sound && (string.IsNullOrEmpty(sound.Path) || sound.Entry < 0 || sound.Timing is < -PenetrationStrokes.MaxTiming or > PenetrationStrokes.MaxTiming))
            throw new InvalidDataException($"{name} has a hit sound that can't be read.");
        if (impact.Body is not { } body)
            return;
        if (body.Patches.Length > AreaList.Length * 2 * ImpactSkin.MaxPatches)
            throw new InvalidDataException($"{name} has too many skin patches.");
        foreach (var patch in body.Patches)
            if (patch == null || Flag(patch.Area) == ImpactAreas.None || patch.Side is not (JiggleSide.Left or JiggleSide.Right) || !In(patch.Radius, 0, 1) ||
                patch.Parts.IsEmpty || patch.Parts.Any(part => part == null || string.IsNullOrEmpty(part.Bone) || !float.IsFinite(part.Weight) || !(part.Weight > 0) ||
                                                               !Finite(part.Point)))
                throw new InvalidDataException($"{name} has a skin patch that can't be read.");
    }

    /// <summary>Whether two bodies hold the same patches, part for part.</summary>
    public static bool SameBody(ImpactBody? a, ImpactBody? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Patches.Length == b.Patches.Length &&
        a.Patches.Zip(b.Patches).All(pair => pair.First.Area == pair.Second.Area && pair.First.Side == pair.Second.Side && pair.First.Radius == pair.Second.Radius &&
                                             pair.First.Parts.SequenceEqual(pair.Second.Parts));

    /// <summary>Whether two impact records are alike, their bodies by content.</summary>
    public static bool Same(MotionImpact? a, MotionImpact? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a with { Body = null } == b with { Body = null } && SameBody(a.Body, b.Body);

    /// <summary>
    /// The bones impact layer <paramref name="layer"/> may write, by index, ascending: the topmost bones of each side of its areas
    /// (<see cref="BodyJiggleBones.Topmost"/>) the skeleton has. None for other layers.
    /// </summary>
    public static ImmutableArray<int> Moved(SkeletonDescription skeleton, MotionLayer layer)
    {
        if (layer is not { Kind: MotionLayerKind.Impact, Impact: { } impact })
            return [];
        var index = MotionEvaluator.Index(skeleton);
        var bones = new SortedSet<int>();
        foreach (var area in AreaList)
            if ((impact.Areas & Flag(area)) != 0)
                foreach (var side in BodyJiggleBones.Sides(area))
                    bones.UnionWith(BodyJiggleBones.Topmost(skeleton, index, area, side));
        return [.. bones];
    }

    // Skin points of patches, made once per patch.
    private static readonly ConditionalWeakTable<ImpactPatch, SkinPoint?> Points = new();

    /// <summary>The skin point of <paramref name="patch"/>, null when none of its parts can be read.</summary>
    public static SkinPoint? Point(ImpactPatch patch) =>
        Points.GetValue(patch, static patch => SkinPoint.From(patch.Parts.Select(part => new SkinPart(part.Bone, part.Weight, part.Point))));

    /// <summary>
    /// The hitters this clip's own palms are, at each sample of <paramref name="clip"/> as it stands (<paramref name="models"/> its rows in
    /// model space): per side, left first, a ball <see cref="PalmRadius"/> round the middle of the hand and the fingers' first joints the
    /// skeleton has; <see cref="ImpactShape.None"/> for a side without its hand.
    /// </summary>
    public static ImpactShape[][] OwnPalms(MotionClip clip, Dictionary<string, int> index, MotionTransform[][] models)
    {
        var sides = PalmSides(index);
        var palms = new ImpactShape[clip.Samples][];
        for (var i = 0; i < clip.Samples; i++)
        {
            palms[i] = new ImpactShape[sides.Length];
            for (var s = 0; s < sides.Length; s++)
                palms[i][s] = sides[s].Length == 0 || models[i] == null ? ImpactShape.None : new ImpactShape(Middle(models[i], sides[s]), Middle(models[i], sides[s]), PalmRadius);
        }
        return palms;
    }

    /// <summary>The bones each palm is the middle of, left first: none for a side without its hand.</summary>
    private static int[][] PalmSides(Dictionary<string, int> index) =>
        new[] { "_l", "_r" }.Select(suffix => index.ContainsKey("j_te" + suffix)
            ? PalmBones.Select(bone => index.TryGetValue(bone + suffix, out var b) ? b : -1).Where(b => b >= 0).ToArray()
            : []).ToArray();

    /// <summary>The middle of <paramref name="bones"/> in <paramref name="model"/>.</summary>
    private static Vector3 Middle(MotionTransform[] model, int[] bones)
    {
        var sum = Vector3.Zero;
        foreach (var b in bones)
            sum += model[b].Position;
        return sum / bones.Length;
    }

    /// <summary>
    /// The hitter track of a partner's clip as <paramref name="played"/>: its <see cref="HitterSlots"/> at each sample in model space, as
    /// played and with the partner's <paramref name="own"/> edits, positions times <paramref name="ratio"/> (partner size over this
    /// character's). Each slot is two transforms, the capsule's ends, both with the radius times the ratio as their scale; a slot whose
    /// bones the partner lacks has zero for both. Never throws for a missing bone. Leaves <paramref name="played"/> as it was; with
    /// <paramref name="buffer"/> and <paramref name="fixes"/> as <see cref="MotionLinks.Track"/>'s.
    /// </summary>
    public static LinkTrack HitterTrack(MotionClip played, IReadOnlyList<MotionLayer> own, float ratio, CancellationToken token,
        StrongBox<MotionClip?>? buffer = null, MotionLinkSet? fixes = null)
    {
        if (!float.IsFinite(ratio) || ratio <= 0)
            throw new ArgumentOutOfRangeException(nameof(ratio), "The partners' size ratio is invalid.");
        var edited = played.CloneInto(buffer?.Value);
        if (buffer != null)
            buffer.Value = edited;
        MotionEvaluator.Apply(edited, own, token, fixes);
        return new LinkTrack(Hitters(played, ratio, token), Hitters(edited, ratio, token), played.Duration, HitterSlots.Length * 2);
    }

    /// <summary><paramref name="clip"/>'s hitter slots at each sample, as <see cref="HitterTrack"/> holds them.</summary>
    private static ImmutableArray<MotionTransform> Hitters(MotionClip clip, float ratio, CancellationToken token)
    {
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        int Bone(string name) => index.TryGetValue(name, out var b) ? b : -1;
        var palms = PalmSides(index);
        var hips = Bone("j_kosi");
        var thighs = ThighBones.Select(pair => (From: Bone(pair.From), To: Bone(pair.To))).ToArray();
        var shaft = MotionPenetrations.Shaft(skeleton, index);
        var balls = BallBones.Select(Bone).ToArray();
        var points = new Vector3[shaft.Length + 1];
        var local = new MotionTransform[clip.Bones];
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(clip.Samples * HitterSlots.Length * 2);
        var absent = new MotionTransform(Vector3.Zero, Quaternion.Identity, Vector3.Zero);
        void Add(Vector3 from, Vector3 to, float radius)
        {
            var size = new Vector3(radius * ratio);
            samples.Add(new MotionTransform(from * ratio, Quaternion.Identity, size));
            samples.Add(new MotionTransform(to * ratio, Quaternion.Identity, size));
        }
        void Absent()
        {
            samples.Add(absent);
            samples.Add(absent);
        }
        var shaftSlots = HitterSlots.Length - palms.Length - 1 - thighs.Length - balls.Length;
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            foreach (var palm in palms)
                if (palm.Length > 0)
                    Add(Middle(model, palm), Middle(model, palm), PalmRadius);
                else
                    Absent();
            if (hips >= 0)
                Add(model[hips].Position, model[hips].Position, HipsRadius);
            else
                Absent();
            foreach (var (from, to) in thighs)
                if (from >= 0 && to >= 0)
                    Add(model[from].Position, model[to].Position, ThighRadius);
                else
                    Absent();
            if (!shaft.IsEmpty)
                PenetrationSolver.Points(skeleton, local, model, shaft.AsSpan(), points);
            for (var k = 0; k < shaftSlots; k++)
                if (k < shaft.Length)
                    Add(points[k], points[k + 1], ShaftRadius);
                else
                    Absent();
            foreach (var ball in balls)
                if (ball >= 0)
                    Add(model[ball].Position, model[ball].Position, BallRadius);
                else
                    Absent();
        }
        return samples.MoveToImmutable();
    }

    /// <summary>
    /// The partner's hitters at each sample of <paramref name="clip"/>, read from hitter track <paramref name="track"/>
    /// (<see cref="HitterTrack"/>) with the partner's edits at the sample's frame: one shape per slot, <see cref="ImpactShape.None"/> for
    /// a slot the partner lacks or of a part not in <paramref name="hits"/>. Null without a track or a part, or for a track of another shape.
    /// </summary>
    public static ImpactShape[][]? PartnerShapes(MotionClip clip, LinkTrack? track, ImpactHitters hits)
    {
        if (track == null || track.Width != HitterSlots.Length * 2 || (hits & ImpactHitters.All) == ImpactHitters.None)
            return null;
        var shapes = new ImpactShape[clip.Samples][];
        for (var i = 0; i < clip.Samples; i++)
        {
            var frame = clip.Frame(i);
            var row = shapes[i] = new ImpactShape[HitterSlots.Length];
            for (var slot = 0; slot < row.Length; slot++)
            {
                row[slot] = ImpactShape.None;
                if ((hits & HitterSlots[slot]) == 0)
                    continue;
                var from = track.At(frame, 2 * slot).After;
                var to = track.At(frame, 2 * slot + 1).After;
                if (from.Scale.X > 0 && float.IsFinite(from.Scale.X) && Finite(from.Position) && Finite(to.Position))
                    row[slot] = new ImpactShape(from.Position, to.Position, from.Scale.X);
            }
        }
        return shapes;
    }

    /// <summary>
    /// The hits impact layer <paramref name="layer"/> finds on <paramref name="clip"/> as it stands, in order of sample, then area and
    /// side. Hitters are the clip's own palms when it counts them (<see cref="OwnPalms"/>) and <paramref name="partner"/>'s shapes at
    /// each sample when given (one array per sample, the same length each). For each hitter and each ticked area's side with patches, the
    /// gap is the least distance from the hitter to a patch's point, less both radii. Over the samples inside the layer, in order (round
    /// once first when the layer wraps a loop, so the first sample carries on from the last), a hit is the sample where the gap first
    /// comes within <see cref="Touch"/> while closing at <see cref="MinSpeed"/> or faster over the step into it; slower, it only touches.
    /// The same hitter hits that side again only once the gap opened past <see cref="Touch"/> + <see cref="Release"/>. Its strength is
    /// the closing speed over <see cref="FullSpeed"/>, at most 1, and its kick the hitter's way against the skin over that step. None
    /// without a body or areas.
    /// </summary>
    public static ImmutableArray<ImpactHit> Hits(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float end, CancellationToken token,
        ImpactShape[][]? partner = null)
    {
        if (layer.Impact is not { Body: { } body } impact || impact.Areas == ImpactAreas.None)
            return [];
        var groups = body.Patches.Where(patch => (impact.Areas & Flag(patch.Area)) != 0 && Point(patch) != null)
            .GroupBy(patch => (patch.Area, patch.Side)).OrderBy(group => group.Key.Area).ThenBy(group => group.Key.Side)
            .Select(group => (group.Key.Area, group.Key.Side, Patches: group.ToArray())).ToArray();
        if (groups.Length == 0)
            return [];
        var skeleton = clip.Skeleton;
        var inside = new List<int>();
        var models = new MotionTransform[clip.Samples][];
        var local = new MotionTransform[clip.Bones];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            if (!MotionEvaluator.Inside(layer, clip.Frame(i), end))
                continue;
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            models[i] = MotionEvaluator.ModelSpace(skeleton, local);
            inside.Add(i);
        }
        if (inside.Count == 0)
            return [];
        var own = impact.OwnHands ? OwnPalms(clip, index, models) : null;
        var slots = (own?.FirstOrDefault(row => row != null)?.Length ?? 0) + (partner?.FirstOrDefault(row => row != null)?.Length ?? 0);
        ImpactShape Shape(int i, int slot)
        {
            var ownCount = own?[i]?.Length ?? 0;
            return slot < ownCount ? own![i][slot] : partner?[i] is { } row && slot - ownCount < row.Length ? row[slot - ownCount] : ImpactShape.None;
        }

        // Each pair's gap, its hitter's nearest point and the skin's at each sample inside.
        var pairs = slots * groups.Length;
        var gaps = new float[pairs, clip.Samples];
        var hitterAt = new Vector3[pairs, clip.Samples];
        var skinAt = new Vector3[pairs, clip.Samples];
        foreach (var i in inside)
        {
            for (var g = 0; g < groups.Length; g++)
            {
                var points = groups[g].Patches.Select(patch => (Point(patch)!.At(models[i], index), patch.Radius)).ToArray();
                for (var slot = 0; slot < slots; slot++)
                {
                    var pair = slot * groups.Length + g;
                    var shape = Shape(i, slot);
                    gaps[pair, i] = float.NaN;
                    if (!shape.Present)
                        continue;
                    foreach (var (at, radius) in points)
                    {
                        if (at is not { } skin)
                            continue;
                        var near = Nearest(shape.From, shape.To, skin);
                        var gap = Vector3.Distance(near, skin) - shape.Radius - radius;
                        if (float.IsNaN(gaps[pair, i]) || gap < gaps[pair, i])
                        {
                            gaps[pair, i] = gap;
                            hitterAt[pair, i] = near;
                            skinAt[pair, i] = skin;
                        }
                    }
                }
            }
        }

        var hits = new List<ImpactHit>();
        var wraps = MotionEvaluator.Wraps(layer, clip.Loops ? end : 0);
        var loop = clip.Frame(clip.Samples - 1);
        for (var pair = 0; pair < pairs; pair++)
        {
            var group = groups[pair % groups.Length];
            var armed = true;
            var last = -1;
            var lastFrame = 0f;
            void Step(int i, float frame, bool write)
            {
                var gap = gaps[pair, i];
                if (!float.IsFinite(gap))
                {
                    last = -1;
                    return;
                }
                if (last >= 0)
                {
                    var seconds = (frame - lastFrame) / TimelineDocument.Fps;
                    // The loop's last sample is its first, one loop on: the same instant, so nothing happens over it.
                    if (!(seconds > Tiny))
                        return;
                    if (armed && gap <= Touch)
                    {
                        var closing = (gaps[pair, last] - gap) / seconds;
                        if (closing >= MinSpeed && write)
                        {
                            var way = hitterAt[pair, i] - hitterAt[pair, last] - (skinAt[pair, i] - skinAt[pair, last]);
                            if (!(way.LengthSquared() > Tiny * Tiny))
                                way = skinAt[pair, i] - hitterAt[pair, i];
                            var kick = way.LengthSquared() > Tiny * Tiny ? Vector3.Normalize(way) : Vector3.Zero;
                            hits.Add(new ImpactHit(i, frame, group.Area, group.Side, Math.Min(1, closing / FullSpeed), kick, skinAt[pair, i]));
                        }
                        armed = false;
                    }
                }
                else if (gap <= Touch)
                    armed = false;
                if (gap > Touch + Release)
                    armed = true;
                last = i;
                lastFrame = frame;
            }
            if (wraps)
                foreach (var i in inside)
                    Step(i, clip.Frame(i) - loop, false);
            foreach (var i in inside)
                Step(i, clip.Frame(i), true);
        }
        return [.. hits.OrderBy(hit => hit.Sample).ThenBy(hit => hit.Area).ThenBy(hit => hit.Side)];
    }

    /// <summary>The point of the segment from <paramref name="from"/> to <paramref name="to"/> nearest <paramref name="point"/>.</summary>
    private static Vector3 Nearest(Vector3 from, Vector3 to, Vector3 point)
    {
        var line = to - from;
        var length = line.LengthSquared();
        if (!(length > Tiny * Tiny))
            return from;
        return from + line * Math.Clamp(Vector3.Dot(point - from, line) / length, 0, 1);
    }

    /// <summary>
    /// How far a hit of strength 1 swings its bones <paramref name="seconds"/> after it, as a share of the most it swings: a sine of
    /// <paramref name="wobble"/> a second dying away as e^(-3t / <paramref name="settle"/>), scaled so its first swing is 1. 0 before it.
    /// </summary>
    public static float Ring(float seconds, float wobble, float settle)
    {
        if (!(seconds > 0))
            return 0;
        var omega = 2 * MathF.PI * wobble;
        var decay = 3 / settle;
        // The first swing's top: where the sine's rise and the decay's fall even out.
        var top = MathF.Atan(omega / decay) / omega;
        var peak = MathF.Exp(-decay * top) * MathF.Sin(omega * top);
        return MathF.Exp(-decay * seconds) * MathF.Sin(omega * seconds) / peak;
    }

    /// <summary>
    /// What a hit does to one bone: <see cref="Axis"/> is the way it turns, in its parent's space at the hit, so the hit skin goes along
    /// the kick, or round to bounce down when the kick runs along the bone's reach; zero when the skin sits on the joint. <see cref="Move"/>
    /// is the kick in that space, the way the joint goes.
    /// </summary>
    private readonly record struct Swing(int Bone, float Frame, float Strength, Vector3 Axis, Vector3 Move);

    /// <summary>
    /// Impact layer <paramref name="layer"/> over <paramref name="clip"/>, sample by sample: finds its hits on the clip as it stands
    /// (<see cref="Hits"/>), then adds each hit's ring (<see cref="Ring"/>) to the topmost bones of the hit side, turning them by up to
    /// <see cref="MotionImpact.Tilt"/> and moving them by up to <see cref="MotionImpact.Push"/>, both times the strength and the layer's
    /// weight; the hits on a bone add, its turn and move held within <see cref="Pile"/> times one hit's. On a loop the layer wraps,
    /// a hit rings on into the rounds after it, so the loop's seam doesn't jump. Only those bones are written, and never their scale.
    /// <paramref name="partner"/> are the partner's hitters (<see cref="PartnerShapes"/>), null for none.
    /// </summary>
    public static void Apply(MotionClip clip, MotionLayer layer, Dictionary<string, int> index, float end, CancellationToken token, ImpactShape[][]? partner = null)
    {
        if (layer.Impact is not { } impact || !Moves(impact))
            return;
        var hits = Hits(clip, layer, index, end, token, partner);
        if (hits.IsEmpty)
            return;
        var skeleton = clip.Skeleton;
        var swings = new List<Swing>();
        var local = new MotionTransform[clip.Bones];
        var loop = clip.Frame(clip.Samples - 1);
        // On a loop a hit rings on into the rounds after it, as long as it takes to die down: past twice its settle it swings under 0.3%.
        var rounds = MotionEvaluator.Wraps(layer, clip.Loops ? end : 0) && loop > Tiny ? (int)MathF.Ceiling(2 * impact.Settle * TimelineDocument.Fps / MathF.Max(loop, 1)) : 0;
        foreach (var hit in hits)
        {
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(hit.Sample, b);
            var model = MotionEvaluator.ModelSpace(skeleton, local);
            foreach (var bone in BodyJiggleBones.Topmost(skeleton, index, hit.Area, hit.Side))
            {
                var parent = skeleton.Bones[bone].Parent;
                var into = parent >= 0 ? Quaternion.Inverse(Quaternion.Normalize(model[parent].Rotation)) : Quaternion.Identity;
                var axis = TurnAxis(hit.Skin - model[bone].Position, hit.Kick);
                var swing = new Swing(bone, hit.Frame, hit.Strength, Vector3.Transform(axis, into), Vector3.Transform(hit.Kick, into));
                swings.Add(swing);
                for (var round = 1; round <= rounds; round++)
                    swings.Add(swing with { Frame = hit.Frame - round * loop });
            }
        }
        var bones = swings.Select(swing => swing.Bone).Distinct().Order().ToArray();
        var tilt = impact.Tilt * MathF.PI / 180;
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            var weight = MotionEvaluator.Weight(layer, frame, end);
            if (!(weight > 0))
                continue;
            foreach (var bone in bones)
            {
                var turn = Vector3.Zero;
                var move = Vector3.Zero;
                foreach (var swing in swings)
                {
                    if (swing.Bone != bone || swing.Frame > frame)
                        continue;
                    var ring = swing.Strength * Ring((frame - swing.Frame) / TimelineDocument.Fps, impact.Wobble, impact.Settle);
                    turn += swing.Axis * (ring * tilt);
                    move += swing.Move * (ring * impact.Push);
                }
                turn = Held(turn, Pile * tilt) * weight;
                move = Held(move, Pile * impact.Push) * weight;
                var angle = turn.Length();
                if (!(angle > Tiny) && !(move.LengthSquared() > Tiny * Tiny))
                    continue;
                var value = clip.Get(i, bone);
                if (angle > Tiny && float.IsFinite(angle))
                    value = value with { Rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(turn / angle, angle) * value.Rotation) };
                if (Finite(move))
                    value = value with { Position = value.Position + move };
                clip.Set(i, bone, value);
            }
        }
    }

    /// <summary>
    /// The way a bone turns so the skin <paramref name="arm"/> from its joint goes along <paramref name="kick"/>: about the arm crossed with
    /// the kick's part across it, topped up with a bounce down as far as the kick runs along the arm. Zero for an arm too short to turn.
    /// </summary>
    private static Vector3 TurnAxis(Vector3 arm, Vector3 kick)
    {
        if (!(arm.LengthSquared() > 1e-8f) || !Finite(arm))
            return Vector3.Zero;
        var reach = Vector3.Normalize(arm);
        var across = kick - reach * Vector3.Dot(reach, kick);
        var down = -Vector3.UnitY - reach * Vector3.Dot(reach, -Vector3.UnitY);
        if (down.LengthSquared() > Tiny)
            down = Vector3.Normalize(down);
        var way = across + down * Math.Max(0, 1 - across.Length());
        var axis = Vector3.Cross(reach, way);
        return axis.LengthSquared() > Tiny * Tiny ? Vector3.Normalize(axis) : Vector3.Zero;
    }

    /// <summary><paramref name="value"/> made no longer than <paramref name="most"/>.</summary>
    private static Vector3 Held(Vector3 value, float most)
    {
        var length = value.Length();
        return length > most && length > 0 ? value * (most / length) : value;
    }

    private static bool In(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
