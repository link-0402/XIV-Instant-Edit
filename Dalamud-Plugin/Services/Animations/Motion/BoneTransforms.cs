using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Between the evaluator's value (<see cref="MotionTransform"/>) and the record edits and skeletons are saved with (<see cref="BoneTransform"/>).</summary>
internal static class BoneTransforms
{
    extension(MotionTransform)
    {
        public static MotionTransform From(BoneTransform value) => new(value.Position, value.Rotation, value.Scale);
    }

    extension(MotionTransform value)
    {
        public BoneTransform ToBone() => new(value.Position, value.Rotation, value.Scale);
    }
}
