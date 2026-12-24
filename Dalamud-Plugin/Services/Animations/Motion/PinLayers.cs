using System.Collections.Immutable;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// A pin layer's pins on the posing solvers: the chain a <see cref="MotionPin"/> bends (<see cref="PinChains"/>), the checks a saved pin
/// has to pass, the bones it changes and one pin on one pose (<see cref="PinSolver"/>). Pure.
/// </summary>
internal static class PinLayers
{
    /// <summary>
    /// The chain <paramref name="pin"/> bends. Throws <see cref="MotionEvaluator.Missing"/> for a pinned,
    /// top or relative bone <paramref name="skeleton"/> lacks, and for a top that is not above the bone below the body.
    /// </summary>
    public static PinChain Chain(SkeletonDescription skeleton, MotionPin pin) => Chain(skeleton, MotionEvaluator.Index(skeleton), pin, "A bone layer");

    /// <summary><see cref="Chain(SkeletonDescription, MotionPin)"/> with the skeleton's bone index already made (<see cref="MotionEvaluator.Index"/>).</summary>
    public static PinChain Chain(SkeletonDescription skeleton, Dictionary<string, int> index, MotionPin pin) => Chain(skeleton, index, pin, "A bone layer");

    /// <summary>
    /// Throws <see cref="InvalidDataException"/> when a pin of <paramref name="layer"/> names a bone the
    /// skeleton lacks, bends up to a bone that isn't above it below the body, or holds its bone relative
    /// to a bone that moves with its own solve: itself, a bone its chain turns, or one hanging from either
    /// (it would chase itself). A pin on a partner's bone needs that bone and the partner's clip, and rides no bone of this skeleton.
    /// </summary>
    public static void Check(SkeletonDescription skeleton, MotionLayer layer)
    {
        var index = MotionEvaluator.Index(skeleton);
        var name = string.IsNullOrWhiteSpace(layer.Name) ? "A bone layer" : $"The bone layer {layer.Name}";
        foreach (var pin in layer.Pins)
        {
            CheckPartner(pin, name);
            var chain = Chain(skeleton, index, pin, name);
            if (MotionPins.OwnRelativeTo(pin) is not { } riding)
                continue;
            // Everything from the chain's top down moves with the solve: the chain, the pinned bone and all that hangs from them.
            var relative = Find(index, riding);
            var top = chain.Bones.IsEmpty ? chain.End : chain.Bones[0];
            if (relative == top || PinChains.IsBelow(skeleton, relative, top))
                throw new InvalidDataException(
                    $"{name} holds {AnimationPresentation.BoneName(pin.Bone)} relative to {AnimationPresentation.BoneName(riding)}, which moves with it.");
        }
    }

    /// <summary>The pins of <paramref name="layer"/> that act: planted ones, and keyed ones with a key.</summary>
    public static IEnumerable<MotionPin> Acting(MotionLayer layer) =>
        layer.Pins.Where(pin => pin.Planted || layer.Keys.Any(key => key.Bones.ContainsKey(pin.Bone)));

    /// <summary>The bones <paramref name="pin"/> may change: its own, the ones it bends and the fingers it holds; none when nothing can bend.</summary>
    public static IEnumerable<int> Changed(SkeletonDescription skeleton, MotionPin pin)
    {
        var chain = Chain(skeleton, pin);
        return chain.Shape == PinChainShape.None ? [] : chain.Bones.Append(chain.End).Concat(PinFingers.Bones(skeleton, pin));
    }

    /// <summary>
    /// The names of bones <paramref name="layer"/>'s acting pins change that <paramref name="tracks"/> lacks, once
    /// each: saving gives them tracks, so physics stops moving them. Empty when the tracks are unknown.
    /// </summary>
    public static ImmutableArray<string> Untracked(SkeletonDescription skeleton, MotionLayer layer, IReadOnlyCollection<short> tracks)
    {
        if (tracks.Count == 0)
            return [];
        var tracked = tracks.Select(b => (int)b).ToHashSet();
        var names = new List<string>();
        foreach (var pin in Acting(layer))
            foreach (var bone in Changed(skeleton, pin))
                if (!tracked.Contains(bone) && !names.Contains(skeleton.Bones[bone].Name, StringComparer.Ordinal))
                    names.Add(skeleton.Bones[bone].Name);
        return [.. names];
    }

    /// <summary>Throws <see cref="InvalidDataException"/> for a pin on a partner without the partner's bone or clip.</summary>
    internal static void CheckPartner(MotionPin pin, string name)
    {
        if (pin.Partner is not { } partner)
            return;
        if (pin.RelativeTo == null)
            throw new InvalidDataException($"{name} pins to a partner, but no partner bone is set.");
        if (string.IsNullOrEmpty(partner.Clip))
            throw new InvalidDataException($"{name} pins to a partner clip that can't be read.");
    }

    /// <summary><see cref="Pin(PoseRig, MotionTransform[], MotionTransform[], PinChain, MotionPin, MotionTransform?, MotionTransform, float, LimbRest)"/> riding bone <paramref name="relativeTo"/> of the pose, -1 for the character.</summary>
    public static void Pin(PoseRig skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, MotionPin pin, int relativeTo,
        MotionTransform target, float weight, LimbRest rest) =>
        Pin(skeleton, local, model, chain, pin, relativeTo < 0 ? null : model[relativeTo], target, weight, rest);

    /// <summary>
    /// One pin on one pose: aims its bone from where the pose has it toward <paramref name="target"/> (in the
    /// pin's space: relative to <paramref name="riding"/>, a model transform, or the character's when null) by <paramref name="weight"/>,
    /// on the straight path, bends the chain to reach the aim and, when the pin holds its turn, turns the bone to the aim's turn.
    /// Nothing at no weight or with nothing to bend.
    /// </summary>
    public static void Pin(PoseRig skeleton, MotionTransform[] local, MotionTransform[] model, PinChain chain, MotionPin pin, MotionTransform? riding,
        MotionTransform target, float weight, LimbRest rest)
    {
        if (!(weight > 0) || chain.Shape == PinChainShape.None)
            return;
        weight = Math.Min(weight, 1);
        var spot = riding is { } on ? MotionMath.Compose(on, target) : target;
        var aim = MotionMath.Lerp(model[chain.End], spot, weight);
        PinSolver.Reach(skeleton, local, model, chain, aim.Position, rest, weight, pin.Bend);
        if (pin.HoldTurn)
            PinSolver.HoldTurn(skeleton, local, model, chain.End, aim.Rotation);
    }

    private static PinChain Chain(SkeletonDescription skeleton, Dictionary<string, int> index, MotionPin pin, string name)
    {
        // PinChains knows no bone a pin rides: looked up here, after the pinned bone and before the top, so what's missing is told in that order.
        Find(index, pin.Bone);
        if (MotionPins.OwnRelativeTo(pin) is { } riding)
            Find(index, riding);
        return PinChains.Chain(skeleton, index, new PinSpec(pin.Bone, pin.Top), name);
    }

    private static int Find(Dictionary<string, int> index, string bone) => index.TryGetValue(bone, out var b) ? b : throw MotionEvaluator.Missing(bone);
}
