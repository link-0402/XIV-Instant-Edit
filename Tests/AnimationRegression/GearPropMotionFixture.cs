using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Timeline;

/// <summary>A bending prop's own motion on the prop's own skeleton: every layer kind a prop takes runs there.</summary>
internal static class GearPropMotionFixture
{
    public static void Run(Action<bool, string> check)
    {
        try { Kinds(check); }
        catch (Exception ex) { check(false, $"gear prop motion kinds: {ex.GetType().Name}: {ex.Message}"); }
        try { Bases(check); }
        catch (Exception ex) { check(false, $"gear prop motion bases: {ex.GetType().Name}: {ex.Message}"); }
        try { Shift(check); }
        catch (Exception ex) { check(false, $"gear prop motion shift: {ex.GetType().Name}: {ex.Message}"); }
        try { Links(check); }
        catch (Exception ex) { check(false, $"gear prop motion links: {ex.GetType().Name}: {ex.Message}"); }
        try { Tracks(check); }
        catch (Exception ex) { check(false, $"gear prop motion tracks: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// A game prop slot's skeleton with a three-link item chain appended, as <see cref="GearPropBones.Layout"/> lays it out:
    /// <c>n_root</c>, <c>n_hara</c> under it, then <c>ring_a</c> on the root (the top-level item bone), <c>ring_b</c> and <c>ring_c</c>, 2 cm apart.
    /// </summary>
    internal static SkeletonDescription PropSkeleton() => new("n_root", "prop-fingerprint",
    [
        new("n_root", -1, 0, Rest(Vector3.Zero)),
        new("n_hara", 0, 0, Rest(Vector3.Zero)),
        new("ring_a", 0, 0, Rest(new Vector3(.02f, 0, 0))),
        new("ring_b", 2, 0, Rest(new Vector3(.02f, 0, 0))),
        new("ring_c", 3, 0, Rest(new Vector3(.02f, 0, 0))),
    ], [], [], []);

    /// <summary>A clip of <paramref name="skeleton"/> holding its rest pose, a frame a sample.</summary>
    internal static MotionClip AtRest(SkeletonDescription skeleton, int samples = 31, bool loop = false)
    {
        var clip = new MotionClip(skeleton, (samples - 1) / (float)TimelineDocument.Fps, samples) { Loops = loop };
        for (var i = 0; i < samples; i++)
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(i, b, MotionTransform.From(skeleton.Bones[b].Reference));
        return clip;
    }

    private static BoneTransform Rest(Vector3 position) => new(position, Quaternion.Identity, Vector3.One);

    private static Quaternion Q(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    /// <summary>
    /// Each of the seven kinds a prop's layer menu offers (Pose, Offset, Edit motion keys, Swing, Noise, Smooth motion, Link) passes the
    /// layer checks on the prop's skeleton and changes the bone it names: none of them needs a character's bones.
    /// </summary>
    private static void Kinds(Action<bool, string> check)
    {
        var prop = PropSkeleton();
        var index = MotionEvaluator.Index(prop);
        int a = index["ring_a"], b = index["ring_b"];
        var rest = AtRest(prop);
        MotionClip Turning(Func<int, float> degrees)
        {
            var clip = AtRest(prop);
            for (var i = 0; i < clip.Samples; i++)
                clip.Set(i, b, clip.Get(i, b) with { Rotation = Q(Vector3.UnitZ, degrees(i)) });
            return clip;
        }
        static MotionLayer Layer(MotionLayerKind kind) => new("m1", kind, "Layer", 0, 30, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear);
        bool Moves(MotionClip input, MotionLayer layer, int bone, MotionLinkSet? links = null)
        {
            MotionEvaluator.Validate(layer);
            MotionEvaluator.CheckBones([layer], prop);
            var applied = input.Clone();
            MotionEvaluator.Apply(applied, [layer], links: links);
            return Enumerable.Range(0, applied.Samples).Any(i => applied.Get(i, bone) != input.Get(i, bone));
        }
        void Kind(string name, Func<bool> moves)
        {
            try { check(moves(), $"a prop's {name} layer passes the checks and changes its bone on the prop's skeleton"); }
            catch (Exception ex) { check(false, $"a prop's {name} layer: {ex.GetType().Name}: {ex.Message}"); }
        }

        var keyed = ImmutableDictionary<string, BoneTransform>.Empty.Add("ring_b", prop.Bones[b].Reference with { Rotation = Q(Vector3.UnitZ, 30) });
        Kind("Pose", () => Moves(rest, Layer(MotionLayerKind.Pose) with { Keys = [new MotionKey(15, keyed)] }, b));
        Kind("Offset", () => Moves(rest, Layer(MotionLayerKind.Offset) with { Keys = [new MotionKey(15, keyed)] }, b));
        Kind("Swing", () => Moves(rest, Layer(MotionLayerKind.Swing) with { Bones = ["ring_b"], Swing = new MotionSwing() }, b));
        Kind("Noise", () => Moves(rest, Layer(MotionLayerKind.Noise) with { Bones = ["ring_b"], Noise = new MotionNoise() }, b));
        Kind("Smooth motion", () => Moves(Turning(i => i < 15 ? 0 : 40),
            Layer(MotionLayerKind.Smooth) with { Window = Math.Clamp(5, MotionSmoothing.MinWindow, MotionSmoothing.MaxWindow) }, b));

        // Edit motion keys: the motion's own keys are found on the prop's bones, and moving one retimes the motion.
        var turning = Turning(i => Math.Clamp(i - 10, 0, 10) * 4f);
        var found = MotionKeyMarkers.Find(turning, 30, MarkerDetail.Normal).Of("ring_b");
        check(found.Contains(10) && found.Contains(20) && found[0] == 0 && found[^1] == 30, "the motion's keys are found on a prop's bone, where its turn starts and ends");
        Kind("Edit motion keys", () =>
        {
            var doc = MotionEdits.AddMotionKeys(new TimelineDocument(30, 30, null, [], 1), out var key, out var error);
            if (error != null || MotionEdits.Find(doc, key) is not { Timing: { } timing } layer)
                throw new InvalidDataException(error ?? "No Motion keys layer was added.");
            return Moves(turning, layer with { Timing = timing with { Moves = [new MotionKeyMove("ring_b", 10, 14, MotionKeyChange.Moved)] } }, b);
        });

        // Link to the owner's bone: the followed bone held where it starts, then moved 10 cm up over the clip.
        var held = new MotionTransform(new Vector3(.5f, 1, 0), Quaternion.Identity, Vector3.One);
        var track = new LinkTrack([.. Enumerable.Repeat(held, 31)],
            [.. Enumerable.Range(0, 31).Select(i => held with { Position = held.Position + new Vector3(0, .1f * i / 30, 0) })], 1);
        var links = new MotionLinkSet(ImmutableDictionary<string, LinkTrack>.Empty.WithComparers(StringComparer.Ordinal).Add("m1", track));
        Kind("Link", () => Moves(rest, Layer(MotionLayerKind.Link) with { Components = PoseComponents.None, Link = new MotionLink("ring_a", null, "j_te_l", string.Empty, 0, Owner: true) },
            a, links));
    }

    // The bake's maths: a character that holds the prop, the prop's base on it, its links to the character's bones, the delay shift and the tracks.

    /// <summary>The prop's bones in every layout here: the slot's two, then the chain.</summary>
    private const int Root = 0, Hara = 1, A = 2, B = 3, C = 4;

    /// <summary>Where the prop hangs: on the weapon bone, with a made-up offset and turn at nine tenths the size.</summary>
    internal static readonly PropAttach Attach = new("n_buki_l", new Vector3(.01f, .02f, -.03f), Q(Vector3.UnitY, 30), new Vector3(.9f));

    private static MotionTransform Offset => new(Attach.Offset, Attach.Rotation, Attach.Scale);

    /// <summary>
    /// A character: <c>n_root</c>, <c>n_hara</c> (a tenth larger, so a parent's scale counts), a head, a hand with the weapon bone and,
    /// with <paramref name="rings"/>, the item's chain on the hand.
    /// </summary>
    internal static SkeletonDescription BodySkeleton(bool rings = true)
    {
        var bones = ImmutableArray.CreateBuilder<SkeletonBone>();
        bones.Add(new("n_root", -1, 0, Rest(Vector3.Zero)));
        bones.Add(new("n_hara", 0, 0, new BoneTransform(new Vector3(0, 1, 0), Quaternion.Identity, new Vector3(1.1f))));
        bones.Add(new("j_kao", 1, 0, Rest(new Vector3(0, .5f, 0))));
        bones.Add(new("j_te_l", 1, 0, Rest(new Vector3(.4f, .2f, 0))));
        bones.Add(new("n_buki_l", 3, 0, new BoneTransform(new Vector3(.1f, 0, 0), Q(Vector3.UnitX, 20), Vector3.One)));
        if (rings)
        {
            bones.Add(new("ring_a", 3, 0, Rest(new Vector3(.12f, .01f, 0))));
            bones.Add(new("ring_b", 5, 0, Rest(new Vector3(.02f, 0, 0))));
            bones.Add(new("ring_c", 6, 0, Rest(new Vector3(.02f, 0, 0))));
        }
        return new("skeleton", rings ? "body-fingerprint" : "bare-body-fingerprint", bones.ToImmutable(), [], [], []);
    }

    /// <summary>
    /// <paramref name="frames"/> frames of the character: the hand swings 40 degrees every 10 frames, the chain's second bone bends and the
    /// head bobs and turns. The cycle is read by frame modulo 10, so a loop's last sample is its first to the bit; a clip that plays once
    /// also turns the hand a degree more each frame, so its end isn't its start.
    /// </summary>
    internal static MotionClip BodyClip(SkeletonDescription body, int frames, bool loop)
    {
        var index = MotionEvaluator.Index(body);
        var clip = AtRest(body, frames + 1, loop);
        for (var i = 0; i < clip.Samples; i++)
        {
            var phase = MathF.Tau * (i % 10) / 10;
            void Turn(string name, Vector3 axis, float degrees)
            {
                if (index.TryGetValue(name, out var bone))
                    clip.Set(i, bone, clip.Get(i, bone) with { Rotation = Q(axis, degrees) });
            }
            Turn("j_te_l", Vector3.UnitZ, 40 * MathF.Sin(phase) + (loop ? 0 : i));
            Turn("ring_b", Vector3.UnitZ, 25 * MathF.Sin(phase + 1));
            Turn("j_kao", Vector3.UnitY, 15 * MathF.Cos(phase));
            var head = index["j_kao"];
            clip.Set(i, head, clip.Get(i, head) with { Position = new Vector3(0, .5f + .03f * MathF.Sin(phase), .02f * MathF.Cos(phase)) });
        }
        return clip;
    }

    /// <summary>The slot's bones (<c>n_root</c> and <c>n_hara</c> unless given), then the item's chain as the character parents it.</summary>
    internal static ImmutableArray<GearPropBone> Layout(SkeletonDescription body, params (string Name, short Parent)[] slot)
    {
        var index = MotionEvaluator.Index(body);
        return GearPropBones.Layout(slot.Length > 0 ? slot : new (string, short)[] { ("n_root", -1), ("n_hara", 0) }, ["ring_a", "ring_b", "ring_c"],
            bone => index.TryGetValue(bone, out var i) && body.Bones[i].Parent >= 0 ? body.Bones[body.Bones[i].Parent].Name : null);
    }

    /// <summary>
    /// The prop's skeleton as the save builds it: the slot's bones at their own rest, a top-level item bone at the character's model-space
    /// rest of it, the others at the character's local rest.
    /// </summary>
    internal static SkeletonDescription Prop(SkeletonDescription body, ImmutableArray<GearPropBone> layout)
    {
        var index = MotionEvaluator.Index(body);
        var model = BodyModel(body, bone => MotionTransform.From(body.Bones[bone].Reference));
        var slot = layout.IndexOf(layout.First(bone => bone.TopLevel));
        return GearPropMotion.Skeleton(layout, [.. layout.Select((bone, i) => i < slot ? Rest(Vector3.Zero)
            : bone.TopLevel ? model[index[bone.Name]].ToBone() : body.Bones[index[bone.Name]].Reference)]);
    }

    // The bake's own composition (GearPropHavok's Xf), written out again here: a parent's scale stretches its child's offset.
    private static MotionTransform Then(MotionTransform parent, MotionTransform child) =>
        new(parent.Position + Vector3.Transform(child.Position * parent.Scale, parent.Rotation), Quaternion.Normalize(parent.Rotation * child.Rotation),
            parent.Scale * child.Scale);

    private static MotionTransform Relative(MotionTransform parent, MotionTransform other)
    {
        var inverse = Quaternion.Inverse(parent.Rotation);
        return new(Vector3.Transform(other.Position - parent.Position, inverse) / parent.Scale, Quaternion.Normalize(inverse * other.Rotation),
            other.Scale / parent.Scale);
    }

    /// <summary>The character's bones in model space, as the bake composes them.</summary>
    private static MotionTransform[] BodyModel(SkeletonDescription body, Func<int, MotionTransform> local)
    {
        var model = new MotionTransform[body.Bones.Length];
        for (var b = 0; b < model.Length; b++)
            model[b] = body.Bones[b].Parent < 0 ? local(b) : Then(model[body.Bones[b].Parent], local(b));
        return model;
    }

    /// <summary>The prop's bones in model space at one sample, as the layer engine reads them.</summary>
    private static MotionTransform[] PropModel(MotionClip clip, int sample) =>
        MotionEvaluator.ModelSpace(clip.Skeleton, Enumerable.Range(0, clip.Bones).Select(bone => clip.Get(sample, bone)).ToArray());

    private static bool Near(MotionTransform a, MotionTransform b, float tolerance = 1e-5f) =>
        Vector3.Distance(a.Position, b.Position) <= tolerance && Vector3.Distance(a.Scale, b.Scale) <= tolerance &&
        (Quaternion.Normalize(a.Rotation) - MotionEvaluator.Align(Quaternion.Normalize(b.Rotation), a.Rotation)).Length() <= tolerance;

    private static bool Near(MotionClip a, MotionClip b, float tolerance = 1e-5f) =>
        a.Samples == b.Samples && a.Bones == b.Bones && All(a, i => Enumerable.Range(0, a.Bones).All(bone => Near(a.Get(i, bone), b.Get(i, bone), tolerance)));

    private static bool All(MotionClip clip, Func<int, bool> sample) => Enumerable.Range(0, clip.Samples).All(sample);

    private static bool Throws(Action action, string? naming = null)
    {
        try { action(); return false; }
        catch (InvalidDataException ex) { return naming == null || ex.Message.Contains(naming, StringComparison.Ordinal); }
    }

    private static MotionLayer PropLayer(MotionLayerKind kind, int start = 0, int end = 30) =>
        new("m1", kind, "Layer", start, end, 0, 0, 1, PoseComponents.All, MotionInterpolation.Linear);

    /// <summary>A Pose layer over the whole clip that keys each of <paramref name="bones"/> 5 cm up from the root's spot, turned 60 degrees.</summary>
    private static MotionLayer Posed(params string[] bones) => PropLayer(MotionLayerKind.Pose) with
    {
        Keys = [new MotionKey(15, bones.ToImmutableDictionary(name => name, _ => new BoneTransform(new Vector3(0, .05f, 0), Q(Vector3.UnitZ, 60), Vector3.One)))],
    };

    /// <summary>
    /// The prop's motion before its layers. Follows gives what a prop without motion of its own is baked as today; Starts still holds the
    /// rest pose from the attach point and needs none of the item's bones on the character; As saved without a saved clip follows.
    /// </summary>
    private static void Bases(Action<bool, string> check)
    {
        var body = BodySkeleton();
        var index = MotionEvaluator.Index(body);
        var layout = Layout(body);
        var prop = Prop(body, layout);
        var clip = BodyClip(body, 30, loop: true);
        MotionTransform PropRest(int bone) => MotionTransform.From(prop.Bones[bone].Reference);

        check(prop.Name == "n_root" && prop.Bones.Select(bone => bone.Name).SequenceEqual(["n_root", "n_hara", "ring_a", "ring_b", "ring_c"]) &&
              prop.Bones.Select(bone => (int)bone.Parent).SequenceEqual([-1, 0, 0, 2, 3]),
            "the prop's skeleton is its layout: the slot's bones, then the chain, the first bone the root");
        check(GearPropMotion.Skeleton(layout, [.. prop.Bones.Select(bone => bone.Reference)]).Fingerprint == prop.Fingerprint &&
              GearPropMotion.Skeleton(layout, [.. prop.Bones.Select((bone, i) => i == C ? Rest(new Vector3(.03f, 0, 0)) : bone.Reference)]).Fingerprint != prop.Fingerprint &&
              Throws(() => GearPropMotion.Skeleton(layout, [])),
            "the prop's skeleton prints the same for the same rests, differently for another, and needs a rest per bone");

        var follows = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Follows, null);
        check(follows.Samples == clip.Samples && follows.Duration == clip.Duration && follows.Loops && ReferenceEquals(follows.Skeleton, prop),
            "a base has its owner's length, samples and loop, on the prop's skeleton");
        bool top = true, copied = true, unscaled = false;
        for (var i = 0; i < clip.Samples; i++)
        {
            var sample = i;
            var model = BodyModel(body, bone => clip.Get(sample, bone));
            top &= Near(follows.Get(i, A), Relative(Then(model[index["n_buki_l"]], Offset), model[index["ring_a"]]), 1e-6f);
            copied &= follows.Get(i, B) == clip.Get(i, index["ring_b"]) && follows.Get(i, C) == clip.Get(i, index["ring_c"]) &&
                      follows.Get(i, Root) == PropRest(Root) && follows.Get(i, Hara) == PropRest(Hara);
            // The fixture tells the two compositions apart: without the parent's scale on the offset the bone would sit elsewhere.
            var plain = MotionEvaluator.ModelSpace(body, Enumerable.Range(0, body.Bones.Length).Select(bone => clip.Get(sample, bone)).ToArray());
            unscaled |= Near(follows.Get(i, A), Relative(Then(plain[index["n_buki_l"]], Offset), plain[index["ring_a"]]), 1e-4f);
        }
        check(top && !unscaled, "Follows: a top-level bone sits where the owner's bone is from the attach point, composed as the bake does today");
        check(copied, "Follows: the other item bones copy the owner's values and the slot's bones rest");

        var rest = BodyModel(body, bone => MotionTransform.From(body.Bones[bone].Reference));
        var spot = Relative(Then(rest[index["n_buki_l"]], Offset), rest[index["ring_a"]]);
        var still = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Still, null);
        check(All(still, i => Near(still.Get(i, A), spot, 1e-6f) && still.Get(i, A) == still.Get(0, A)),
            "Starts still: a top-level bone holds the rest pose's spot from the attach point");
        check(All(still, i => still.Get(i, B) == PropRest(B) && still.Get(i, C) == PropRest(C) && still.Get(i, Root) == PropRest(Root) && still.Get(i, Hara) == PropRest(Hara)),
            "Starts still: every other bone rests");

        var bare = BodySkeleton(rings: false);
        var bareClip = BodyClip(bare, 30, loop: true);
        var bareStill = GearPropMotion.Base(bareClip, prop, layout, Attach, PropBase.Still, null);
        var bareRest = BodyModel(bare, bone => MotionTransform.From(bare.Bones[bone].Reference));
        check(All(bareStill, i => Near(bareStill.Get(i, A), Relative(Then(bareRest[MotionEvaluator.Index(bare)["n_buki_l"]], Offset), PropRest(A)), 1e-6f)),
            "Starts still builds on a character without the item's bones, from the prop's own rest");
        check(Throws(() => GearPropMotion.Base(bareClip, prop, layout, Attach, PropBase.Follows, null), "ring_a"), "Follows there names the bone the character lacks");
        check(Throws(() => GearPropMotion.Base(clip, prop, layout, Attach with { Bone = "n_none" }, PropBase.Still, null), "n_none") &&
              Throws(() => GearPropMotion.Base(clip, prop, layout, Attach with { Bone = "n_none" }, PropBase.Follows, null), "n_none"),
            "a base needs the attach bone on the character");
        check(GearPropMotion.Base(clip, prop, layout, Attach, PropBase.AsSaved, null).Values.SequenceEqual(follows.Values), "As saved without a saved clip follows");
    }

    /// <summary>
    /// The delay: the built clip reads the prop's motion 5 frames ahead, wrapping past the end, as the prop's clip starts that late; As saved
    /// is read 5 frames earlier first, so a save that changes nothing gives the saved clip back. And layers land on the base in between.
    /// </summary>
    private static void Shift(Action<bool, string> check)
    {
        var body = BodySkeleton();
        var layout = Layout(body);
        var prop = Prop(body, layout);
        var clip = BodyClip(body, 30, loop: true);
        var once = BodyClip(body, 30, loop: false);

        // ShiftMatchesBodyFiveFramesLate
        var follows = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Follows, null);
        var built = GearPropMotion.Build(clip, prop, layout, Attach, new PropMotion(PropBase.Follows, [Posed("ring_b") with { Enabled = false }]), null, default);
        check(All(built.Clip, f => Enumerable.Range(0, prop.Bones.Length).All(bone => Near(built.Clip.Get(f, bone), follows.Get((f + 5) % 30, bone)))) &&
              built.Clip.Loops && built.Tracks.SequenceEqual([A, B, C]),
            "a loop's built clip holds its base 5 frames ahead at every sample, wrapping into the next pass");
        var followsOnce = GearPropMotion.Base(once, prop, layout, Attach, PropBase.Follows, null);
        var builtOnce = GearPropMotion.Build(once, prop, layout, Attach, new PropMotion(PropBase.Follows), null, default).Clip;
        check(Enumerable.Range(0, 25).All(f => Enumerable.Range(0, prop.Bones.Length).All(bone => Near(builtOnce.Get(f, bone), followsOnce.Get(f + 5, bone)))) &&
              Enumerable.Range(0, prop.Bones.Length).All(bone => Near(builtOnce.Get(30, bone), followsOnce.Get(5, bone))) && !builtOnce.Loops,
            "a clip that plays once is read 5 frames ahead too; its last sample wraps to frame 5, which never shows");

        // AsSavedRoundTrip
        MotionClip Saved(int frames, bool loop)
        {
            var saved = AtRest(prop, frames + 1, loop);
            for (var i = 0; i < saved.Samples; i++)
            {
                var phase = MathF.Tau * (i % 10) / 10;
                saved.Set(i, Hara, saved.Get(i, Hara) with { Position = new Vector3(0, .01f * MathF.Sin(phase), 0) });
                saved.Set(i, A, saved.Get(i, A) with { Position = saved.Get(i, A).Position + new Vector3(0, .02f * MathF.Cos(phase), 0), Rotation = Q(Vector3.UnitZ, 10 * MathF.Sin(phase) + (loop ? 0 : i)) });
                saved.Set(i, B, saved.Get(i, B) with { Rotation = Q(Vector3.UnitZ, 30 * MathF.Cos(phase)) });
                saved.Set(i, C, saved.Get(i, C) with { Rotation = Q(Vector3.UnitX, 20 * MathF.Sin(phase + 2)) });
            }
            return saved;
        }
        var asSaved = new PropMotion(PropBase.AsSaved);
        var loopSaved = Saved(30, loop: true);
        var back = GearPropMotion.Build(clip, prop, layout, Attach, asSaved, loopSaved, default);
        check(Near(back.Clip, loopSaved) && back.Tracks.SequenceEqual([Hara, A, B, C]),
            "As saved with no layers gives a loop's saved clip back at every sample, its n_hara track included");
        var onceSaved = Saved(30, loop: false);
        var backOnce = GearPropMotion.Build(once, prop, layout, Attach, asSaved, onceSaved, default).Clip;
        check(Enumerable.Range(0, 30).All(f => Enumerable.Range(0, prop.Bones.Length).All(bone => Near(backOnce.Get(f, bone), onceSaved.Get(f, bone)))),
            "As saved with no layers gives a saved clip that plays once back at every sample but the last");
        var longSaved = Saved(60, loop: true);
        var fitted = GearPropMotion.Build(clip, prop, layout, Attach, asSaved, longSaved, default).Clip;
        check(All(fitted, f => Enumerable.Range(0, prop.Bones.Length).All(bone => Near(fitted.Get(f, bone), longSaved.Get(2 * f, bone)))),
            "a saved clip of another length is read by fraction of its length");
        check(Throws(() => GearPropMotion.Base(clip, prop, layout, Attach, PropBase.AsSaved, AtRest(PropSkeleton() with { Bones = PropSkeleton().Bones.RemoveAt(C) }))),
            "a saved clip on another skeleton is refused");

        // A Pose layer on one link moves that link and what hangs from it, and nothing above it.
        var posed = GearPropMotion.Build(clip, prop, layout, Attach, new PropMotion(PropBase.Follows, [Posed("ring_b")]), null, default).Clip;
        check(All(posed, f => Near(posed.Get(f, A), built.Clip.Get(f, A)) && Near(posed.Get(f, C), built.Clip.Get(f, C)) && Near(posed.Get(f, Root), built.Clip.Get(f, Root))) &&
              !All(posed, f => Near(posed.Get(f, B), built.Clip.Get(f, B), 1e-3f)) &&
              !All(posed, f => Near(PropModel(posed, f)[C], PropModel(built.Clip, f)[C], 1e-3f)),
            "a Pose layer on a link changes that link, carries the bone under it and leaves the bone above it as its base has it");
    }

    /// <summary>
    /// A prop bone's link to a bone of its owner: the followed bone is read in the prop's space, from the attach point. With Keep offset
    /// the prop bone keeps the place it has from that bone on the layer's first frame; without, it lands on the bone.
    /// </summary>
    private static void Links(Action<bool, string> check)
    {
        var body = BodySkeleton();
        var index = MotionEvaluator.Index(body);
        var layout = Layout(body);
        var prop = Prop(body, layout);
        var clip = BodyClip(body, 30, loop: true);
        var still = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Still, null);
        var follows = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Follows, null);
        // The head in the prop's space at a sample: it moves there as the hand swings and as it bobs itself.
        MotionTransform Head(int i)
        {
            var model = BodyModel(body, bone => clip.Get(i, bone));
            return Relative(Then(model[index["n_buki_l"]], Offset), model[index["j_kao"]]);
        }
        MotionClip Applied(MotionClip onto, MotionLayer layer)
        {
            var applied = onto.Clone();
            MotionEvaluator.Apply(applied, [layer], links: GearPropMotion.Links(clip, onto, Attach, [layer]));
            return applied;
        }
        var inside = Enumerable.Range(5, 21).ToArray();
        var keep = PropLayer(MotionLayerKind.Link, 5, 25) with
        {
            Components = PoseComponents.None, Link = new MotionLink("ring_a", null, "j_kao", string.Empty, 0, Owner: true),
        };
        var land = keep with { Link = keep.Link! with { KeepOffset = false } };

        var links = GearPropMotion.Links(clip, still, Attach, [keep]);
        check(links.For("m1") is { Carries: true, Samples: 31 } track && Near(track.After[12], Head(12), 1e-6f) && Near(track.Before[12], track.After[5]) &&
              GearPropMotion.Links(clip, still, Attach, [keep with { Enabled = false }]).Tracks.IsEmpty &&
              GearPropMotion.Links(clip, still, Attach, [Posed("ring_b"), keep with { Link = keep.Link! with { Owner = false } }]).Tracks.IsEmpty,
            "each layer that is on and follows the owner's bone gets a track of that bone in the prop's space, and no other layer does");

        // The bone's place as seen from the head: its spot in the head's frame and its turn against the head's.
        MotionTransform FromHead(MotionClip from, int i, int bone)
        {
            var (head, own) = (Head(i), PropModel(from, i)[bone]);
            var inverse = Quaternion.Inverse(head.Rotation);
            return new(Vector3.Transform(own.Position - head.Position, inverse), Quaternion.Normalize(inverse * own.Rotation), Vector3.One);
        }
        var kept = Applied(still, keep);
        check(inside.All(i => Near(FromHead(kept, i, A), FromHead(kept, 5, A))) && inside.Any(i => !Near(kept.Get(i, A), still.Get(i, A), 1e-3f)),
            "Keep offset: the bone keeps the place it has from the followed bone on the layer's first frame");
        check(Enumerable.Range(0, 31).Except(inside).All(i => kept.Get(i, A) == still.Get(i, A)) && All(kept, i => kept.Get(i, B) == still.Get(i, B) && kept.Get(i, C) == still.Get(i, C)),
            "Keep offset: outside the layer the bone stays, and the bones under it keep their values");

        var landed = Applied(still, land);
        check(inside.All(i => Near(PropModel(landed, i)[A] with { Scale = Vector3.One }, Head(i) with { Scale = Vector3.One })),
            "Keep offset off: the bone lands on the followed bone, turn and all");
        var deep = Applied(follows, land with { Link = land.Link! with { Bone = "ring_c" } });
        check(inside.All(i => Near(PropModel(deep, i)[C] with { Scale = Vector3.One }, Head(i) with { Scale = Vector3.One })) &&
              All(deep, i => deep.Get(i, A) == follows.Get(i, A) && deep.Get(i, B) == follows.Get(i, B)),
            "Keep offset off: a bone down a moving chain lands on the followed bone too, the bones above it untouched");

        var hand = Applied(follows, keep with { Link = keep.Link! with { PartnerBone = "j_te_l" } });
        check(Near(hand, follows), "a prop that already follows the hand gains nothing from a link to it");

        check(Throws(() => GearPropMotion.OwnerTrack(clip, still, Attach, keep with { Link = keep.Link! with { PartnerBone = "j_none" } })) &&
              Throws(() => GearPropMotion.OwnerTrack(clip, still, Attach, keep with { Link = keep.Link! with { Bone = "ring_x" } })) &&
              Throws(() => GearPropMotion.OwnerTrack(clip, still, Attach, Posed("ring_b"))),
            "a link's track needs the followed bone on the character, its own bone on the prop and a link to the owner");
    }

    /// <summary>
    /// The bones the prop's clip gets tracks for: every item bone, and the slot's <c>n_root</c> or <c>n_hara</c> only once a layer takes it off
    /// its rest. The slot's other bones never get one.
    /// </summary>
    private static void Tracks(Action<bool, string> check)
    {
        var body = BodySkeleton();
        var layout = Layout(body);
        var prop = Prop(body, layout);
        var clip = BodyClip(body, 30, loop: true);
        ImmutableArray<int> Keyed(params string[] bones) =>
            GearPropMotion.Build(clip, prop, layout, Attach, new PropMotion(PropBase.Still, [Posed(bones)]), null, default).Tracks;

        check(GearPropMotion.Tracks(layout, AtRest(prop)).SequenceEqual([A, B, C]) && Keyed("ring_b").SequenceEqual([A, B, C]),
            "a clip that leaves the slot's bones at rest gets tracks for the item bones only");
        check(Keyed("n_root").SequenceEqual([Root, A, B, C]), "a key on n_root adds its track, first");
        check(Keyed("n_hara").SequenceEqual([Hara, A, B, C]) && Keyed("n_root", "n_hara").SequenceEqual([Root, Hara, A, B, C]), "a key on n_hara adds its track, after the root's");

        // A layer over every bone, and a saved clip read between its samples, leave a slot bone nobody moved without a track.
        var follows = GearPropMotion.Base(clip, prop, layout, Attach, PropBase.Follows, null);
        var smooth = PropLayer(MotionLayerKind.Smooth) with { Window = Math.Clamp(5, MotionSmoothing.MinWindow, MotionSmoothing.MaxWindow) };
        var smoothed = GearPropMotion.Build(clip, prop, layout, Attach, new PropMotion(PropBase.Follows, [smooth]), null, default);
        check(smoothed.Tracks.SequenceEqual([A, B, C]) && !Near(smoothed.Clip, GearPropMotion.Shifted(follows, 5), 1e-4f),
            "a Smooth motion layer over every bone smooths the chain and adds no track for the slot's bones");
        // The second link turns from frame 10 to 20 only, so its motion has keys there to move.
        var ramp = BodyClip(body, 30, loop: true);
        var bent = MotionEvaluator.Index(body)["ring_b"];
        for (var i = 0; i < ramp.Samples; i++)
            ramp.Set(i, bent, ramp.Get(i, bent) with { Rotation = Q(Vector3.UnitZ, Math.Clamp(i - 10, 0, 10) * 4f) });
        var ramped = GearPropMotion.Base(ramp, prop, layout, Attach, PropBase.Follows, null);
        var timed = MotionEdits.AddMotionKeys(new TimelineDocument(30, 30, null, [], 1), out var key, out var error);
        if (error != null || MotionEdits.Find(timed, key) is not { Timing: { } timing } retime)
            throw new InvalidDataException(error ?? "No Motion keys layer was added.");
        var moves = retime with { Timing = timing with { Moves = [new MotionKeyMove("ring_b", 10, 14, MotionKeyChange.Moved)] } };
        var retimed = GearPropMotion.Build(ramp, prop, layout, Attach, new PropMotion(PropBase.Follows, [moves]), null, default);
        check(retimed.Tracks.SequenceEqual([A, B, C]) && !Near(retimed.Clip, GearPropMotion.Shifted(ramped, 5), 1e-4f),
            "an Edit motion keys layer retimes the chain and adds no track for the slot's bones");
        var turned = GearPropMotion.Skeleton(layout, [.. prop.Bones.Select((bone, i) => i == Hara
            ? new BoneTransform(new Vector3(.01f, .02f, .03f), Q(Vector3.Normalize(new Vector3(1, 2, 3)), 37), Vector3.One) : bone.Reference)]);
        var saved = AtRest(turned, 46, loop: true);
        for (var i = 0; i < saved.Samples; i++)
            saved.Set(i, B, saved.Get(i, B) with { Rotation = Q(Vector3.UnitZ, 30 * MathF.Sin(MathF.Tau * (i % 15) / 15)) });
        check(GearPropMotion.Build(clip, turned, layout, Attach, new PropMotion(PropBase.AsSaved), saved, default).Tracks.SequenceEqual([A, B, C]),
            "a saved clip of another length, read between its samples, adds no track for a slot bone it leaves at rest");

        var wide = Layout(body, ("n_root", -1), ("n_hara", 0), ("n_body", 1));
        var moved = AtRest(Prop(body, wide));
        moved.Set(3, 2, moved.Get(3, 2) with { Position = new Vector3(0, .1f, 0) });
        check(GearPropMotion.Tracks(wide, moved).SequenceEqual([3, 4, 5]), "another bone of the slot never gets a track, whatever moves it");
        check(Throws(() => GearPropMotion.Tracks(wide, AtRest(prop))) && Throws(() => GearPropMotion.Tracks([.. layout.Take(2)], AtRest(prop))),
            "tracks need the layout the clip is on, with item bones");
    }
}
