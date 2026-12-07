using System.Numerics;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using InstantEdit.Models;
using InstantEdit.Services.Animations;

/// <summary>
/// A mod's clip can store a bone with no usable motion: an all-zero transform that samples as a NaN rotation and a
/// zero scale on every frame, which the game plays past. The read takes such a bone at the skeleton's rest pose;
/// a bone broken on only some frames is damage and still fails the read.
/// </summary>
internal static class BrokenTracksFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        static hkQsTransformf T(float x, float turn = 0) =>
            AnimationSkeleton.Transform(new BoneTransform(new(x, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn), Vector3.One));
        var zero = new hkQsTransformf();
        var nan = T(0);
        nan.Rotation.X = nan.Rotation.Y = nan.Rotation.Z = nan.Rotation.W = float.NaN;
        nan.Scale.X = nan.Scale.Y = nan.Scale.Z = 0;
        hkQsTransformf[] reference = [T(0), T(1), T(2)];

        // Bone 1 is broken on every frame; bones 0 and 2 move.
        var tracks = new AnimationBrokenTracks(3);
        var samples = new List<hkQsTransformf[]>();
        for (var f = 0; f < 4; f++)
        {
            hkQsTransformf[] sampled = [T(0, f * .1f), f % 2 == 0 ? nan : zero, T(2, f * .2f)];
            tracks.Fill(sampled, reference);
            samples.Add(sampled);
        }
        tracks.Check();
        check(samples.All(s => AnimationNative.Valid(s[1]) && AnimationNative.Near(s[1], reference[1])),
            "a bone broken on every frame reads at the skeleton's rest pose");
        check(samples.Select((s, f) => AnimationNative.Near(s[0], T(0, f * .1f)) && AnimationNative.Near(s[2], T(2, f * .2f))).All(ok => ok),
            "the bones that move keep their motion");
        check(tracks.Bones.SequenceEqual([1]), "the broken bone is named");

        // Bone 0 is broken on one frame only.
        var partial = new AnimationBrokenTracks(3);
        for (var f = 0; f < 4; f++)
            partial.Fill(new[] { f == 2 ? nan : T(0), T(1), T(2) }, reference);
        reject(partial.Check, "a bone broken on some frames only still fails the read");

        // A rotation a little off unit length is the clip's own, not a broken bone.
        var off = T(0, .3f);
        off.Rotation.W *= 1.002f;
        var near = new AnimationBrokenTracks(1);
        hkQsTransformf[] kept = [off];
        near.Fill(kept, [T(0)]);
        near.Check();
        check(near.Bones.Count() == 0 && AnimationNative.Near(kept[0], off), "a rotation just off unit length is kept as it is");

        var none = new AnimationBrokenTracks(1);
        none.Check();
        check(none.Bones.Count() == 0, "a clip with no frames names no broken bone");
    }
}
