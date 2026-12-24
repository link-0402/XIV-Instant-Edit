using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Every layer kind and fix kind is either one pose's (<see cref="MotionEvaluator.ApplyAt"/> gives what the bake has) or said to take the
/// whole clip (<see cref="BonePosing.TakesWholeClip"/>). A new kind fails here until it has an example and is in one of the two.
/// </summary>
internal static class WholeClipFixture
{
    private static readonly Guid Partner = new("4b0c7d2e-91fa-4c36-8a5d-06e3b7f1c928");

    public static void Run(Action<bool, string> check)
    {
        var examples = Examples().ToArray();
        MotionLayer[] alone = [.. examples.Where(example => example.Layers.Length == 1).Select(example => example.Layers[0])];
        foreach (var kind in Enum.GetValues<MotionLayerKind>())
            check(alone.Any(layer => layer.Kind == kind), $"whole clip: {kind} has an example layer");
        foreach (var kind in Enum.GetValues<MotionFixKind>())
            check(alone.Any(layer => layer.Fix?.Kind == kind), $"whole clip: the {kind} fix has an example layer");

        foreach (var (name, clip, layers, links) in examples)
        {
            var baked = clip.Clone();
            MotionEvaluator.Apply(baked, layers, links: links);
            var (moved, turned) = FlipFixture.Apart(clip, baked);
            check(moved > .002f || turned > 1, $"whole clip: {name}: the layer does something here ({moved * 1000:0.0} mm, {turned:0.0} degrees)");
            if (BonePosing.TakesWholeClip(layers, links))
                continue;
            var (off, askew) = FlipFixture.Apart(baked, Posed(clip, layers, links));
            check(off < 1e-5f && askew < .01f, $"whole clip: {name}: one pose is what the bake has at every sample ({off * 1000:0.0000} mm, {askew:0.0000} degrees off)");
        }
    }

    /// <summary><paramref name="clip"/> with the layers applied to each sample's pose alone, as the Bones window asks for one.</summary>
    private static MotionClip Posed(MotionClip clip, MotionLayer[] layers, MotionLinkSet? links)
    {
        var posed = clip.Clone();
        var end = clip.Frame(clip.Samples - 1);
        for (var i = 0; i < clip.Samples; i++)
        {
            MotionTransform[] local = [.. Enumerable.Range(0, clip.Bones).Select(b => clip.Get(i, b))];
            var pose = MotionEvaluator.ApplyAt(clip.Skeleton, local, layers, clip.Frame(i), clip.Loops ? end : 0, end, clip.SourceTracks, clip.HipsOnHara, links, clip);
            for (var b = 0; b < pose.Length; b++)
                posed.Set(i, b, pose[b]);
        }
        return posed;
    }

    /// <summary>One or more layers per kind and fix kind, each on a motion it changes.</summary>
    private static IEnumerable<(string Name, MotionClip Clip, MotionLayer[] Layers, MotionLinkSet? Links)> Examples()
    {
        var moving = FlipFixture.Moving();
        foreach (var (name, layers, _, _, clip) in FlipFixture.Cases())
            yield return (name, clip ?? moving, [.. layers.Select((layer, i) => layer with { Key = "m" + (i + 1) })], null);
        foreach (var (name, clip, layer, links) in PenetrationFollowFixture.Examples())
            yield return (name, clip, [layer], links);

        var end = (int)MathF.Round(moving.Frame(moving.Samples - 1));
        MotionLayer Layer(MotionLayerKind kind) => new("m1", kind, kind.ToString(), 0, end, 6, 6, 1, PoseComponents.All, MotionInterpolation.Smooth);
        yield return ("motion keys", moving, [Layer(MotionLayerKind.Offset) with
        {
            FadeIn = 0, FadeOut = 0, Timing = new(MarkerDetail.Normal, [new MotionKeyMove(null, 20, 24, MotionKeyChange.Moved)]),
        }], null);

        var index = MotionEvaluator.Index(moving.Skeleton);
        var theirs = FlipFixture.Moving(strength: .6f, seed: 7);
        MotionLinkSet Track(string bone)
        {
            ImmutableArray<MotionTransform> before = [.. Enumerable.Range(0, theirs.Samples).Select(i => FlipFixture.Model(theirs, i)[index[bone]])];
            return new(MotionLinkSet.Empty.Tracks.Add("m1", new LinkTrack(before, [.. before.Select(value => value with { Position = value.Position + new Vector3(.03f, .02f, .01f) })], theirs.Duration)));
        }
        yield return ("linked hand", moving, [Layer(MotionLayerKind.Link) with { Link = new("j_te_l", Partner, "j_te_r", "partner.pap", 0, Bend: 15) }], Track("j_te_r"));
        yield return ("linked hips", moving, [Layer(MotionLayerKind.Link) with { Link = new("j_kosi", Partner, "j_kosi", "partner.pap", 0, Holds: [PinChains.FootL]) }], Track("j_kosi"));

        // The faces' changes on the body's own bones: which bones they are makes no difference to how they play.
        ImmutableDictionary<string, ImmutableArray<float>> Change(float turn, params string[] bones) =>
            bones.ToImmutableDictionary(bone => bone, _ => ImmutableArray.Create(turn, .02f, 0, .99f, .004f, 0, .002f, 1.01f, 1, 1), StringComparer.Ordinal);
        yield return ("expression mix", moving, [Layer(MotionLayerKind.ExpressionMix) with
        {
            Mix = new([new("smile", "Smile", 1.4f, Change(.05f, "j_ude_a_l", "j_sebo_b")), new("brow", "Brow", .5f, Change(-.1f, "j_sebo_b", "j_kao"))], MotionExpressionMixes.AllParts),
        }], null);
        yield return ("mouth shapes", moving, [Layer(MotionLayerKind.MouthShapes) with
        {
            Mouth = new([new(8, MouthShape.A, 1), new(20, MouthShape.M, 1), new(34, MouthShape.O, 1.5f), new(50, MouthShape.Ee, 1)], 6, null,
                new(Change(.05f, "j_ude_a_l", "j_sebo_b"), Change(.1f, "j_sebo_b"), Change(-.05f, "j_kao"), Change(.03f, "j_kao", "j_ude_a_l"), Change(-.02f, "j_sebo_b"))),
        }], null);
    }
}
