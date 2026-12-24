using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;

/// <summary>
/// Append in the animation list: an animation put after the timeline as it plays now, one sample a frame, going on from where the body
/// ends, on the open clip's skeleton whatever skeleton it was made on.
/// </summary>
internal static class MotionAppendFixture
{
    private const string Body = "n_hara", Spine = "j_sebo_a", Arm = "j_ude_a_r", Thigh = "j_asi_a_l", Tail = "n_sippo_a", Extra = "ex_ring";

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Whole(check);
        UpperBody(check);
        OtherSkeleton(check);
        OtherRace(check);
        Layers(check);
        Refused(check, reject);
        Rows(check);
    }

    /// <summary>A whole-body animation: every frame of both, the new one starting where the body ends at its own height and turn.</summary>
    private static void Whole(Action<bool, string> check)
    {
        var rig = Rig();
        // Sampled at 60 a second, so the join has to bring it to one sample a frame.
        var before = Clip(rig, 61, 30, (frame, bone, at) => bone == Body ? at with { Position = at.Position + new Vector3(frame * .01f, 0, frame * .02f) } : at,
            floats: 2);
        var donor = Clip(rig, 21, 20, (frame, bone, at) => bone == Body
            ? new(at.Position + new Vector3(1, -.3f, 2 + frame * .01f), Turn(Vector3.UnitY, 40), Vector3.One) : bone == Arm ? at with { Rotation = Turn(Vector3.UnitZ, frame) } : at,
            tracks: [Body, Arm, Thigh]);
        var joined = MotionAppend.Append(before, donor, false, CancellationToken.None);
        var (body, arm) = (Index(rig, Body), Index(rig, Arm));
        check(joined.Samples == 30 + 1 + 20 + 1 && MathF.Abs(joined.Duration * TimelineDocument.Fps - 51) < 1e-3f && ReferenceEquals(joined.Skeleton, before.Skeleton) &&
              joined.SourceTracks.SequenceEqual(before.SourceTracks) && Enumerable.Range(0, 31).All(k => Near(joined.Get(k, body), before.Pose(k)[body])),
            "an appended animation comes after every frame of the timeline, one sample a frame");
        var (end, start, last) = (joined.Get(30, body), joined.Get(31, body), joined.Get(51, body));
        check(MathF.Abs(end.Position.X - start.Position.X) < 1e-4f && MathF.Abs(end.Position.Z - start.Position.Z) < 1e-4f &&
              MathF.Abs(start.Position.Y - (Rest(rig, Body).Position.Y - .3f)) < 1e-4f && Degrees(start.Rotation, Turn(Vector3.UnitY, 40)) < .1f &&
              MathF.Abs(last.Position.Z - start.Position.Z - .2f) < 1e-4f,
            "it goes on from where the body ends, at its own height, facing and travel");
        check(Enumerable.Range(0, 21).All(k => Degrees(joined.Get(31 + k, arm).Rotation, Turn(Vector3.UnitZ, k)) < .1f), "its poses play as they are");
        check(joined.TrackFloats is { } floats && floats.Length == 52 * 2 && floats[30 * 2] == before.TrackFloats![60 * 2] &&
              Enumerable.Range(31, 21).All(k => floats[k * 2] == floats[30 * 2] && floats[k * 2 + 1] == floats[30 * 2 + 1]),
            "the timeline's float tracks hold their last value through it");

        // Again after that one: it adds up.
        var twice = MotionAppend.Append(joined, donor, false, CancellationToken.None);
        check(twice.Samples == joined.Samples + 21 && MathF.Abs(twice.Get(52, body).Position.Z - last.Position.Z) < 1e-4f, "appending again goes after the first one");
    }

    /// <summary>An upper-body emote moves no leg: under it the rest of the body holds the timeline's last pose, as the game plays it over a pose.</summary>
    private static void UpperBody(Action<bool, string> check)
    {
        var rig = Rig();
        var sitting = Clip(rig, 31, 30, (frame, bone, at) => bone == Thigh ? at with { Rotation = Turn(Vector3.UnitX, 3 * frame) }
            : bone == Tail ? at with { Rotation = Turn(Vector3.UnitY, frame) }
            : bone == Body ? at with { Position = at.Position + new Vector3(.5f, -.6f, 0) } : at);
        MotionTransform Wave(float frame, string bone, MotionTransform at) => bone == Arm ? at with { Rotation = Turn(Vector3.UnitZ, 2 * frame) } : at;
        var over = MotionAppend.Append(sitting, Clip(rig, 11, 10, Wave, tracks: [Spine, Arm]), false, CancellationToken.None);
        check(Enumerable.Range(31, 11).All(k => new[] { Body, Thigh, Tail }.All(bone => Near(over.Get(k, Index(rig, bone)), sitting.Get(30, Index(rig, bone))))) &&
              Degrees(over.Get(41, Index(rig, Arm)).Rotation, Turn(Vector3.UnitZ, 20)) < .1f,
            "an upper-body emote plays over the pose the timeline ends in");
        var whole = MotionAppend.Append(sitting, Clip(rig, 11, 10, Wave, tracks: [Body, Spine, Arm, Thigh]), false, CancellationToken.None);
        check(Near(whole.Get(41, Index(rig, Thigh)), Rest(rig, Thigh)) && Near(whole.Get(41, Index(rig, Tail)), Rest(rig, Tail)),
            "a whole-body animation leaves nothing of the pose before it: bones it doesn't move rest");
    }

    /// <summary>The same race on another skeleton: bones go by name, and those only one of the two has don't stop it.</summary>
    private static void OtherSkeleton(Action<bool, string> check)
    {
        var (rig, other) = (Rig(), Rig(extra: true));
        var donor = Clip(other, 11, 10, (frame, bone, at) => bone is Arm or Extra ? at with { Rotation = Turn(Vector3.UnitZ, 3 * frame) } : at);
        var onto = MotionAppend.Append(Clip(rig, 11, 10, (_, _, at) => at), donor, false, CancellationToken.None);
        var back = MotionAppend.Append(Clip(other, 11, 10, (_, _, at) => at), Clip(rig, 11, 10, (frame, bone, at) => bone == Arm ? at with { Rotation = Turn(Vector3.UnitZ, 3 * frame) } : at),
            false, CancellationToken.None);
        check(onto.Bones == rig.Bones.Length && Degrees(onto.Get(21, Index(rig, Arm)).Rotation, Turn(Vector3.UnitZ, 30)) < .1f && Near(onto.Get(21, Index(rig, Thigh)), Rest(rig, Thigh)),
            "an animation made on a skeleton with more bones appends by bone name");
        check(back.Bones == other.Bones.Length && Degrees(back.Get(21, Index(other, Arm)).Rotation, Turn(Vector3.UnitZ, 30)) < .1f && Near(back.Get(21, Index(other, Extra)), Rest(other, Extra)),
            "and one made on a skeleton with fewer");
    }

    /// <summary>Another race's animation is converted as the game converts it, its feet kept on the floor.</summary>
    private static void OtherRace(Action<bool, string> check)
    {
        var (source, target) = (RaceConversionFixture.Rig(true), RaceConversionFixture.Rig(false));
        var before = Clip(target, 11, 10, (_, _, at) => at);
        // Turned a quarter about: a body over standing feet, which the conversion plants.
        var pose = RaceConversionFixture.Pose(source, .04f, 90);
        var donor = MotionClip.FromPoses(source, 10f / TimelineDocument.Fps, [.. Enumerable.Repeat(pose, 11)]);
        var joined = MotionAppend.Append(before, donor, true, CancellationToken.None);
        var wanted = new AnimationRetarget(source, target, new AnimationChannels("rig", [], [], [], null, null), dropMissing: true, convertsRace: true).Map(pose);
        check(Enumerable.Range(0, target.Bones.Length).Where(b => target.Bones[b].Name != Body).All(b => Near(joined.Get(16, b), MotionTransform.From(wanted[b]))),
            "another race's animation is converted as the game plays it");
        var rest = MotionEvaluator.ModelSpace(target, target.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray());
        var model = MotionEvaluator.ModelSpace(target, [.. Enumerable.Range(0, target.Bones.Length).Select(b => joined.Get(16, b))]);
        var worst = new[] { "j_asi_e_l", "j_asi_e_r" }.Max(toe => MathF.Abs(model[Index(target, toe)].Position.Y - rest[Index(target, toe)].Position.Y));
        check(worst < .001f, $"and stands on the floor ({worst * 1000:0.00} mm off)");
    }

    /// <summary>The timeline goes in as it plays: its layers baked, those that follow a partner left live and out of it.</summary>
    private static void Layers(Action<bool, string> check)
    {
        var rig = Rig();
        var clip = Clip(rig, 31, 30, (_, _, at) => at);
        var played = MotionAppend.Played(clip, [Offset("m1"), Link("m2")], CancellationToken.None);
        check(Degrees(played.Get(15, Index(rig, Arm)).Rotation, clip.Get(15, Index(rig, Arm)).Rotation) > 20 && Near(clip.Get(15, Index(rig, Arm)), Rest(rig, Arm)),
            "the timeline's bone layers go into the part that was there, and its own motion stays as it is");
        check(MotionAppend.Refusal([Offset("m1"), Link("m2")]) == null && MotionAppend.Refusal([Link("m2"), Offset("m1") with { Enabled = false }]) == null &&
              MotionAppend.Refusal([Link("m2"), Offset("m1")]) is { Length: > 0 } && MotionAppend.Refusal([]) == null,
            "a baked layer after one that follows a partner holds the append back");
    }

    private static void Refused(Action<bool, string> check, Action<Action, string> reject)
    {
        var rig = Rig();
        var plain = Clip(rig, 11, 10, (_, _, at) => at);
        var additive = new MotionClip(rig, plain.Duration, plain.Samples) { BlendHint = 1 };
        additive.CopyFrom(plain);
        reject(() => MotionAppend.Append(plain, additive, false, CancellationToken.None), "an additive animation can't be appended");
        reject(() => MotionAppend.Append(additive, plain, false, CancellationToken.None), "nothing can be appended to an additive animation");
        var full = Clip(rig, 2, TimelineDocument.MaxLength - 5, (_, _, at) => at);
        reject(() => MotionAppend.Append(full, plain, false, CancellationToken.None), "an append past the longest timeline is refused");

        // A single pose, stored as a clip with next to no length, holds for the shortest one.
        var posed = Clip(rig, 2, .01f, (_, bone, at) => bone == Arm ? at with { Rotation = Turn(Vector3.UnitZ, 50) } : at);
        var joined = MotionAppend.Append(plain, posed, false, CancellationToken.None);
        check(joined.Samples == 11 + TimelineDocument.MinLength + 1 && Degrees(joined.Get(joined.Samples - 1, Index(rig, Arm)).Rotation, Turn(Vector3.UnitZ, 50)) < .1f,
            "a single pose appends as a short hold");
    }

    /// <summary>Which rows of the list can be appended.</summary>
    private static void Rows(Action<bool, string> check)
    {
        AnimationLibraryItem Item(AnimationLibraryGroup group, bool face = false) => new(group, 1, "Row", "", "emote/row", Face: face);
        check(new[] { AnimationLibraryGroup.Emotes, AnimationLibraryGroup.Dances, AnimationLibraryGroup.Idles, AnimationLibraryGroup.GroundSits, AnimationLibraryGroup.Other }
                  .All(group => TimelineWindowViews.AppendRefused(Item(group)) == null) &&
              TimelineWindowViews.AppendRefused(Item(AnimationLibraryGroup.Emotes, face: true)) != null &&
              TimelineWindowViews.AppendRefused(Item(AnimationLibraryGroup.Expressions)) != null && TimelineWindowViews.AppendRefused(Item(AnimationLibraryGroup.Movement)) != null,
            "every body animation in the list can be appended, a face or movement can't");
    }

    private static MotionLayer Offset(string key) => new(key, MotionLayerKind.Offset, "Offset", 0, 30, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear, [Arm],
        [new MotionKey(0, ImmutableDictionary<string, BoneTransform>.Empty.Add(Arm, new BoneTransform(Vector3.Zero, Turn(Vector3.UnitZ, 30), Vector3.One)))]);

    private static MotionLayer Link(string key) => new(key, MotionLayerKind.Link, "Link", 0, 30, 0, 0, 1, PoseComponents.Rotation, MotionInterpolation.Linear,
        Link: new MotionLink(Arm, Guid.Parse("5b0c3e77-91d4-4f2a-8e6b-c27f30a915d8"), Arm, "chara/test.pap", 0));

    private static SkeletonDescription Rig(bool extra = false)
    {
        List<(string Name, short Parent, Vector3 Position)> bones =
        [
            ("n_root", -1, Vector3.Zero), (Body, 0, new(0, 1, 0)), ("j_kosi", 1, Vector3.Zero), (Spine, 1, new(0, .1f, 0)), (Arm, 3, new(-.2f, .3f, 0)),
            (Thigh, 2, new(.1f, -.05f, 0)), (Tail, 2, new(0, 0, -.1f)),
        ];
        if (extra)
            // Before the arm, so every bone after it sits at another index.
            bones.Insert(4, (Extra, 3, new(0, .2f, .1f)));
        var name = extra ? "extra" : "rig";
        return new(name, name, [.. bones.Select(bone => new SkeletonBone(bone.Name, bone.Parent, 0, new(bone.Position, Quaternion.Identity, Vector3.One)))], [], [], []);
    }

    private static MotionClip Clip(SkeletonDescription rig, int samples, float frames, Func<float, string, MotionTransform, MotionTransform> pose, string[]? tracks = null, int floats = 0)
    {
        var values = floats == 0 ? null : Enumerable.Range(0, samples * floats).Select(i => (float)i).ToArray();
        var clip = new MotionClip(rig, frames / TimelineDocument.Fps, samples, values, floats)
            { SourceTracks = [.. (tracks ?? [.. rig.Bones.Select(bone => bone.Name)]).Select(name => (short)Index(rig, name))] };
        for (var s = 0; s < samples; s++)
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(s, b, pose(frames * s / (samples - 1), rig.Bones[b].Name, MotionTransform.From(rig.Bones[b].Reference)));
        return clip;
    }

    private static int Index(SkeletonDescription rig, string bone) => MotionEvaluator.Index(rig)[bone];

    private static MotionTransform Rest(SkeletonDescription rig, string bone) => MotionTransform.From(rig.Bones[Index(rig, bone)].Reference);

    private static Quaternion Turn(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    private static float Degrees(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(Math.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    private static bool Near(MotionTransform a, MotionTransform b) =>
        Vector3.Distance(a.Position, b.Position) < 1e-4f && Degrees(a.Rotation, b.Rotation) < .1f && Vector3.Distance(a.Scale, b.Scale) < 1e-4f;
}
