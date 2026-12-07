using System.Collections.Immutable;
using System.Globalization;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>What a copy motion layer's panel shows and its body-part chips do, kept free of ImGui.</summary>
internal static class CopyMotionViews
{
    private static readonly string[] ChipOrder = ["Right arm", "Left arm", "Right fingers", "Left fingers", "Spine", "Neck and head", "Right leg", "Left leg", "Tail"];

    /// <summary>The body parts the panel offers as chips, arms first.</summary>
    public static readonly ImmutableArray<PoseGroup> Chips = [.. ChipOrder.Select(name => PoseMap.Groups.First(group => group.Name == name))];

    /// <summary>Whether the picker lists <paramref name="item"/>: a body animation, not a face, a movement or an expression.</summary>
    public static bool Offered(AnimationLibraryItem item) =>
        !item.Face && item.Group is not (AnimationLibraryGroup.Movement or AnimationLibraryGroup.Expressions);

    /// <summary>How the copied frames fit the layer: how many times they play and how fast, or which of them a part plays.</summary>
    public static string Plays(MotionCopy copy, MotionLayer layer, float loop)
    {
        var (first, end) = MotionCopies.Range(copy);
        var range = $"{Whole(first)}-{Whole(end)}";
        if (MotionCopies.Part(copy, layer, loop))
        {
            var (from, to) = MotionCopies.PlayedFrames(copy, layer, loop);
            return $"Plays frames {Whole(from)}-{Whole(to)} of {range}, looped back to the start.";
        }
        var frames = copy.From == 0 && copy.To == 0 ? "" : $" frames {range}";
        if (copy.Fit)
        {
            var speed = MotionCopies.Speed(copy, layer, loop);
            return Math.Abs(speed - 1) < .05f
                ? $"Plays{frames} once over the clip."
                : $"Plays{frames} once over the clip, at {speed.ToString("0.##", CultureInfo.InvariantCulture)}x speed.";
        }
        var times = MotionCopies.Times(copy, layer, loop);
        return times == 1 ? $"Plays{frames} once over the clip." : $"Plays{frames} {times.ToString(CultureInfo.InvariantCulture)} times over the clip.";
    }

    /// <summary>A newly read donor, keeping the old one's Fit and its frame range where it fits; To goes to the end when it doesn't.</summary>
    public static MotionCopy Reread(MotionCopy? old, MotionCopy read)
    {
        var most = Math.Max(1, (int)MathF.Floor(MotionCopies.Frames(read)));
        var from = Math.Min(old?.From ?? 0, most - 1);
        var to = old?.To is int end && end > from && end < most ? end : 0;
        return read with { From = from, To = to, Fit = old?.Fit ?? false };
    }

    private static string Whole(float frames) => ((int)MathF.Round(frames)).ToString(CultureInfo.InvariantCulture);

    // The chip's bones on this skeleton that the copy holds.
    private static IEnumerable<string> Bones(MotionCopy copy, PoseGroup chip, SkeletonDescription skeleton) =>
        skeleton.Bones.Select(bone => bone.Name).Where(name => chip.Contains(name) && Holds(copy, name));

    private static bool Holds(MotionCopy copy, string bone) =>
        copy.Rotations.ContainsKey(bone) || copy.Positions.ContainsKey(bone) || copy.Scales.ContainsKey(bone);

    /// <summary>Whether the chip is on: the layer picks bones, every one of the chip's that the donor holds among them.</summary>
    public static bool ChipOn(MotionLayer layer, MotionCopy copy, PoseGroup chip, SkeletonDescription skeleton)
    {
        var bones = Bones(copy, chip, skeleton).ToArray();
        return bones.Length > 0 && !layer.Bones.IsEmpty && bones.All(layer.Bones.Contains);
    }

    /// <summary>The layer's bones with the chip's picked, or picked off when it is on.</summary>
    public static ImmutableArray<string> Toggle(MotionLayer layer, MotionCopy copy, PoseGroup chip, SkeletonDescription skeleton)
    {
        var bones = Bones(copy, chip, skeleton).ToHashSet(StringComparer.Ordinal);
        var picked = new HashSet<string>(layer.Bones, StringComparer.Ordinal);
        if (ChipOn(layer, copy, chip, skeleton))
            picked.ExceptWith(bones);
        else
            picked.UnionWith(bones);
        return [.. picked.Order(StringComparer.Ordinal)];
    }

    /// <summary>A line for each part with picked bones the donor doesn't move at all.</summary>
    public static IEnumerable<string> Missing(MotionLayer layer, MotionCopy copy) =>
        Chips.Where(chip => layer.Bones.Any(chip.Contains) && !layer.Bones.Where(chip.Contains).Any(bone => Holds(copy, bone)))
            .Select(chip => $"{copy.Donor} doesn't move the {chip.Name.ToLowerInvariant()}. It keeps its own motion.");

    /// <summary>A note when the donor was made for another body and its bones' places or sizes are copied.</summary>
    public static string? BodyNote(MotionCopy copy, string? clipRace, PoseComponents components) =>
        copy.Race != null && clipRace != null && copy.Race != clipRace && (components & (PoseComponents.Position | PoseComponents.Scale)) != 0
            ? "Made for another body. Move changes limb lengths."
            : null;
}
