using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations;

/// <summary>
/// Puts the feet of a pose rebuilt for another race back on the floor where the source's stand (user ruling 2026-11-25). Copied
/// as the game copies them (<see cref="AnimationRetarget"/>), the leg rotations land the feet elsewhere: the races' rests differ
/// 6-9 degrees at the hips, thigh, ankle and toe, which left a standing clip's toes 1-2 cm up and the feet tilted 4-6 degrees.
/// The foot and toe take the source's turn off their rests in model space, so a flat foot stays flat, and each ankle goes to the
/// source's spot scaled about the root by the hips' rest height ratio (as the hips' own move is); in height, the end nearer the floor
/// (ankle or toe) lands at its rest height plus the source's lift scaled the same way. Only a standing foot: the correction fades
/// out as the source foot's lower end (ankle or toe) rises from <see cref="FullLift"/> to <see cref="NoLift"/> over its rest, as
/// the foot tips off flat from <see cref="FullTip"/> to <see cref="NoTip"/> degrees, and as the shin leans off upright from
/// <see cref="FullLean"/> to <see cref="NoLean"/>. A raised, kicking, kneeling, sitting or lying leg keeps the copied rotations:
/// planting the game's ground sit and lying poses moved knees up to 44 cm and put the toes further off than the game's own
/// conversion (measured offline 2026-11-25). Pure.
/// </summary>
internal sealed class RaceFeet
{
    /// <summary>Up to this lift of the source foot over its rest height, in metres, it is planted in full.</summary>
    public const float FullLift = .03f;
    /// <summary>From this lift on, in metres, the foot keeps the copied rotations.</summary>
    public const float NoLift = .12f;
    /// <summary>Up to this tip of the source foot off flat (its turn off rest less any turn about the up axis), in degrees, it is planted in full; from <see cref="NoTip"/> on, not.</summary>
    public const float FullTip = 20, NoTip = 40;
    /// <summary>Up to this lean of the source shin off straight down, in degrees, the foot is planted in full; from <see cref="NoLean"/> on, not.</summary>
    public const float FullLean = 30, NoLean = 50;

    private const string Hips = "n_hara";
    private static readonly (string Ankle, string Toe)[] Feet = [(PinChains.FootL, "j_asi_e_l"), (PinChains.FootR, "j_asi_e_r")];

    private sealed record Side(int SourceAnkle, int SourceToe, int SourceKnee, int TargetAnkle, int TargetToe, PinChain Chain, LimbRest Rest);

    private readonly SkeletonDescription source, target;
    private readonly Side[] sides;
    private readonly MotionTransform[] sourceRest, targetRest;
    private readonly float ratio;

    private RaceFeet(SkeletonDescription source, SkeletonDescription target, Side[] sides, MotionTransform[] sourceRest, MotionTransform[] targetRest, float ratio)
    {
        this.source = source; this.target = target; this.sides = sides;
        this.sourceRest = sourceRest; this.targetRest = targetRest; this.ratio = ratio;
    }

    /// <summary>
    /// The feet <paramref name="target"/> gets from <paramref name="source"/>; null when neither foot's leg is on both or either lacks the hips.
    /// A leg whose thigh, shin and foot the clip doesn't track (<paramref name="tracked"/>, per source bone) is left alone: an upper-body
    /// emote plays over what the legs do, and a planted leg would get tracks of its own.
    /// </summary>
    public static RaceFeet? For(SkeletonDescription source, SkeletonDescription target, IReadOnlyList<bool> tracked)
    {
        var (from, to) = (MotionEvaluator.Index(source), MotionEvaluator.Index(target));
        if (!from.TryGetValue(Hips, out var sourceHips) || !to.TryGetValue(Hips, out var targetHips))
            return null;
        var sourceRest = MotionEvaluator.ModelSpace(source, source.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray());
        var targetRest = MotionEvaluator.ModelSpace(target, target.Bones.Select(bone => MotionTransform.From(bone.Reference)).ToArray());
        var (sourceHeight, targetHeight) = (sourceRest[sourceHips].Position.Y, targetRest[targetHips].Position.Y);
        if (!(sourceHeight > .01f) || !(targetHeight > .01f))
            return null;
        var sides = new List<Side>();
        foreach (var (ankle, toe) in Feet)
        {
            if (!from.TryGetValue(ankle, out var sourceAnkle) || !to.TryGetValue(ankle, out var targetAnkle))
                continue;
            PinChain chain, sourceChain;
            try { (chain, sourceChain) = (PinChains.Chain(target, to, new PinSpec(ankle)), PinChains.Chain(source, from, new PinSpec(ankle))); }
            catch (InvalidDataException) { continue; }
            if (chain.Shape != PinChainShape.Limb || sourceChain.Shape != PinChainShape.Limb)
                continue;
            if (!tracked[sourceChain.Root] && !tracked[sourceChain.Mid] && !tracked[sourceAnkle])
                continue;
            sides.Add(new(sourceAnkle, from.GetValueOrDefault(toe, -1), sourceChain.Mid, targetAnkle, to.GetValueOrDefault(toe, -1), chain, PinSolver.Rest(target, to, chain)));
        }
        return sides.Count == 0 ? null : new(source, target, [.. sides], sourceRest, targetRest, targetHeight / sourceHeight);
    }

    /// <summary>
    /// Plants the feet of <paramref name="result"/>, a pose on the target rebuilt from <paramref name="pose"/> (local, on the source),
    /// in place. Bones other than the legs' keep their values.
    /// </summary>
    public void Plant(IReadOnlyList<BoneTransform> pose, BoneTransform[] result)
    {
        if (pose.Count != source.Bones.Length || result.Length != target.Bones.Length)
            throw new InvalidDataException("The pose does not match the skeleton.");
        var sourceModel = MotionEvaluator.ModelSpace(source, pose.Select(MotionTransform.From).ToArray());
        var local = result.Select(MotionTransform.From).ToArray();
        var model = MotionEvaluator.ModelSpace(target, local);
        var planted = false;
        foreach (var side in sides)
        {
            var ankle = sourceModel[side.SourceAnkle].Position;
            var ankleLift = ankle.Y - sourceRest[side.SourceAnkle].Position.Y;
            var toeLift = side.SourceToe >= 0 ? sourceModel[side.SourceToe].Position.Y - sourceRest[side.SourceToe].Position.Y : float.PositiveInfinity;
            var lift = Math.Min(ankleLift, toeLift);
            // A standing foot only: near its rest height, about flat, under an upright shin.
            var turn = Quaternion.Normalize(Quaternion.Normalize(sourceModel[side.SourceAnkle].Rotation) * Quaternion.Inverse(Quaternion.Normalize(sourceRest[side.SourceAnkle].Rotation)));
            var tip = MathF.Acos(Math.Clamp(Vector3.Transform(Vector3.UnitY, turn).Y, -1, 1)) * 180 / MathF.PI;
            var shin = ankle - sourceModel[side.SourceKnee].Position;
            var lean = shin.Length() > 1e-5f ? MathF.Acos(Math.Clamp(-shin.Y / shin.Length(), -1, 1)) * 180 / MathF.PI : 180;
            var weight = Fade(lift, FullLift, NoLift) * Fade(tip, FullTip, NoTip) * Fade(lean, FullLean, NoLean);
            if (!(weight > 0))
                continue;
            var foot = Wanted(side.SourceAnkle, side.TargetAnkle, sourceModel);
            // The end nearer the floor lands on it: the ankle at its scaled lift, or the toe at its own, the ankle above it as the turned foot holds it.
            var height = targetRest[side.TargetAnkle].Position.Y + ankleLift * ratio;
            if (toeLift < ankleLift && side.TargetToe >= 0 && target.Bones[side.TargetToe].Parent == side.TargetAnkle)
                height = targetRest[side.TargetToe].Position.Y + toeLift * ratio - Vector3.Transform(local[side.TargetToe].Position, foot).Y;
            var spot = new Vector3(ankle.X * ratio, height, ankle.Z * ratio);
            PinSolver.Reach(target, local, model, side.Chain, Vector3.Lerp(model[side.TargetAnkle].Position, spot, weight), side.Rest);
            PinSolver.HoldTurn(target, local, model, side.TargetAnkle, Quaternion.Slerp(Quaternion.Normalize(model[side.TargetAnkle].Rotation), foot, weight));
            if (side.SourceToe >= 0 && side.TargetToe >= 0)
                PinSolver.HoldTurn(target, local, model, side.TargetToe,
                    Quaternion.Slerp(Quaternion.Normalize(model[side.TargetToe].Rotation), Wanted(side.SourceToe, side.TargetToe, sourceModel), weight));
            planted = true;
        }
        if (!planted)
            return;
        for (var b = 0; b < result.Length; b++)
            result[b] = local[b].ToBone();
    }

    /// <summary>1 up to <paramref name="full"/>, easing to 0 at <paramref name="none"/>.</summary>
    private static float Fade(float value, float full, float none) => 1 - AnimationPoseRules.SmoothStep(Math.Clamp((value - full) / (none - full), 0, 1));

    /// <summary>The model rotation of target bone <paramref name="bone"/>: source bone <paramref name="from"/>'s turn off its rest in model space, laid on the target's rest.</summary>
    private Quaternion Wanted(int from, int bone, MotionTransform[] sourceModel) =>
        Quaternion.Normalize(Quaternion.Normalize(sourceModel[from].Rotation) * Quaternion.Inverse(Quaternion.Normalize(sourceRest[from].Rotation)) *
            Quaternion.Normalize(targetRest[bone].Rotation));
}
