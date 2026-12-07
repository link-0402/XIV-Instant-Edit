using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

/// <summary>
/// The clip lips made from a sound play: the face at rest where the sound is quiet, the open, round and wide mouth shapes
/// blended by how it sounds, nothing above the mouth moving, a name made from the sound and Mouth open, and a bake key from everything.
/// </summary>
internal static class LipSyncClipFixture
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Clip(check);
        Mapping(check);
        Weighted(check);
        Names(check);
        SameNameAcrossFaces(check);
        BakeKeyPerFace(check);
        NameAndKey(check);
        Stamp(check);
        Decode(check, reject);
        EntryTimeline(check, reject);
        Records(check);
    }

    private static void EntryTimeline(Action<bool, string> check, Action<Action, string> reject)
    {
        // A lip's own timeline: one C009 naming the lip, as long as it (nor1's: 40 frames).
        var template = new TmbFileFixture.Tmb().Head(40, null, 2).Actor(2, 3).Track(3, 9).Motion(9, 40).Build();
        var tmb = TmbFile.Parse(LipSyncClip.EntryTimeline(template, "cfxl_ring_sound_0123456789", 600));
        check(tmb.Entries.Single(e => e.Magic == "C009") is { Text: "cfxl_ring_sound_0123456789" } motion && motion.Int32(12) == 600 && tmb.Length == 600,
            "a generated lip's timeline names the lip and lasts as long as it (the game plays the clip its C009 names)");
        check(TmbFile.Parse(LipSyncClip.EntryTimeline(template, "cfxl_a", 40)).Length == 40, "a lip as long as the template keeps its length");
        reject(() => LipSyncClip.EntryTimeline(template, new string('x', 32), 40), "a lip name past 31 characters is refused");
        reject(() => LipSyncClip.EntryTimeline(template, "cfxl_a", 0), "a lip of no frames is refused");
        var two = TmbFile.Parse(template);
        two.CloneEntry(two.Entries.Single(e => e.Magic == "C009").Id);
        reject(() => LipSyncClip.EntryTimeline(two.ToArray(), "cfxl_a", 40), "a template with two C009 is refused");

        var rig = Rig();
        var clip = LipSyncClip.Build(rig, LipSyncShapes.From(new LipSyncCurve([0, .2f, 1, .4f, 0], [.. new[] { 0, .2f, 1, .4f, 0 }.SelectMany(a => Slots((MouthShape.A, a)))])), Bases(), 1, 1);
        check(LipSyncClip.PeakSample(clip) == 2, "the open shape is read where the mouth is widest");
        var lips = LipSyncClip.LipsOnly(Bases().Jaw.Add("j_f_miken_l", Turn(.2f)).Add("j_f_ulip_a", Turn(.1f)));
        check(lips.ContainsKey("j_f_ulip_a") && !lips.ContainsKey("j_f_ago") && !lips.ContainsKey("j_f_miken_l"),
            "round and wide take the lips only: the jaw is Jaw's");
    }

    private static void Records(Action<bool, string> check)
    {
        static GeneratedLip Lip(int n) => new($"cfxl_ring_{n:D10}", "sound/test/ring.scd", 0, null, new string('a', 64), 1);
        var marker = new FaceLibraryMarker(FaceLibraryMod.Version, "Test Library", "test_library");
        var once = FaceLibraryMod.WithLips(marker, [Lip(1), Lip(2)]);
        check(once.GeneratedLips is { Length: 2 } && FaceLibraryMod.WithLips(once, [Lip(1)]).GeneratedLips!.Value.Length == 2,
            "a library notes each lip record once");
        var other = Lip(1) with { SoundPath = "sound/test/other.scd" };
        check(FaceLibraryMod.WithLips(once, [other]).GeneratedLips!.Value.Count(r => r.Name == Lip(1).Name) == 2,
            "the same clip made from another file is noted too");
        var weighted = Lip(3) with { Weights = "10:0.5;20:1" };
        check(FaceLibraryMod.WithLips(once, [weighted, weighted with { }]).GeneratedLips!.Value.Count(r => r == weighted) == 1,
            "a record with points is noted once");
        var heavy = Lip(4) with { Weights = string.Join(';', Enumerable.Range(0, 256).Select(f => $"{f}:0.333")) };
        check(FaceLibraryMod.WithLips(marker, Enumerable.Range(0, 10).Select(n => heavy with { Name = $"cfxl_ring_{n:D10}" })).GeneratedLips!.Value.Length == 10,
            "ten lips with 256 points each still fit a library's marker");
        var many = FaceLibraryMod.WithLips(marker, Enumerable.Range(0, 2000).Select(Lip));
        var json = FaceLibraryMod.Serialize(many);
        check(System.Text.Encoding.UTF8.GetByteCount(json) <= 48 * 1024 && many.GeneratedLips!.Value[^1] == Lip(1999),
            "a library with many lips drops the oldest records, so its marker stays readable");
        var folder = Path.Combine(Path.GetTempPath(), "XIVInstantEditTest lip marker " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, FaceLibraryMod.MarkerFile), FaceLibraryMod.Serialize(once));
            check(FaceLibraryMod.TryRead(folder, out var first) && FaceLibraryMod.TryRead(folder, out var second) && first == second && first == once,
                "a marker with lip records read twice is the same library (a save checks it still is)");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static SkeletonDescription Rig() => new("lip-rig", "lip-rig-fingerprint",
    [
        new("j_f_face", -1, 0, new BoneTransform(new Vector3(0, .06f, .01f), Quaternion.Identity, Vector3.One)),
        new("j_f_ago", 0, 0, new BoneTransform(new Vector3(.004f, -.05f, .02f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, .5f), Vector3.One)),
        new("j_f_ulip_a", 0, 0, new BoneTransform(new Vector3(.01f, -.03f, .04f), Quaternion.Identity, Vector3.One)),
        new("j_f_miken_l", 0, 0, new BoneTransform(new Vector3(.02f, .04f, .05f), Quaternion.Identity, Vector3.One)),
    ], [], [], []);

    /// <summary>A change: rotation x y z w, position x y z, scale x y z.</summary>
    private static ImmutableArray<float> Turn(float radians, float drop = 0)
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, radians);
        return [q.X, q.Y, q.Z, q.W, 0, -drop, 0, 1, 1, 1];
    }

    /// <summary>Stand-in Mouth shapes bases: Open turns the upper lip, Jaw the jaw, Round and Wide turn the lip either way, Press a little.</summary>
    private static MouthBases Bases() => new(
        One("j_f_ulip_a", Turn(.05f)), One("j_f_ago", Turn(.3f, .002f)), One("j_f_ulip_a", Turn(.1f)), One("j_f_ulip_a", Turn(-.1f)), One("j_f_ulip_a", Turn(-.02f)));

    private static ImmutableDictionary<string, ImmutableArray<float>> One(string bone, ImmutableArray<float> change) =>
        ImmutableDictionary<string, ImmutableArray<float>>.Empty.WithComparers(StringComparer.Ordinal).Add(bone, change);

    /// <summary><paramref name="frames"/> frames of <paramref name="shape"/> at <paramref name="amount"/>, as shapes.</summary>
    private static LipSyncShapes Curve(float amount, int frames = 10, MouthShape shape = MouthShape.A) => LipSyncShapes.From(Steady(frames, (shape, amount)));

    /// <summary><paramref name="frames"/> frames each playing <paramref name="shapes"/> (Rest standing for Hiss) at their amounts.</summary>
    private static LipSyncCurve Steady(int frames, params (MouthShape Shape, float Amount)[] shapes) =>
        new([.. Enumerable.Repeat(shapes.Sum(s => s.Amount), frames)], [.. Enumerable.Range(0, frames).SelectMany(_ => Slots(shapes))]);

    /// <summary>One frame's values: each shape's amount at its slot, Rest standing for Hiss.</summary>
    private static float[] Slots(params (MouthShape Shape, float Amount)[] shapes)
    {
        var values = new float[LipSyncCurve.Shapes];
        foreach (var (shape, amount) in shapes)
            values[shape == MouthShape.Rest ? LipSyncCurve.Hiss : (int)shape - 1] += amount;
        return values;
    }

    private static float[] Recipe(MouthShape shape) => [.. Enumerable.Range(0, MouthRecipes.Parts).Select(part => MouthRecipes.Weight(shape, part))];

    private static bool Near(ReadOnlySpan<float> a, float[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < b.Length; i++)
            if (MathF.Abs(a[i] - b[i]) >= 1e-5f)
                return false;
        return true;
    }

    private static bool Near(MotionTransform a, MotionTransform b, float tolerance) =>
        Vector3.Distance(a.Position, b.Position) <= tolerance && Vector3.Distance(a.Scale, b.Scale) <= tolerance &&
        1 - MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a.Rotation), Quaternion.Normalize(b.Rotation))) <= tolerance;

    private static void Clip(Action<bool, string> check)
    {
        var rig = Rig();
        var rest = rig.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray();
        var shapes = Bases();

        var closed = LipSyncClip.Build(rig, Curve(0), shapes, 1, 1);
        check(closed.Samples == 10 && Enumerable.Range(0, closed.Samples).All(s => Enumerable.Range(0, rig.Bones.Length).All(b => Near(closed.Get(s, b), rest[b], 1e-5f))),
            "a quiet sound leaves the face at rest");

        var open = LipSyncClip.Build(rig, Curve(1), shapes, 1, 1);
        var expected = MotionExpressionMixes.ApplyDelta(rest[1], shapes.Jaw["j_f_ago"].AsSpan(), MouthRecipes.Weight(MouthShape.A, MouthRecipes.Jaw));
        check(Near(open.Get(3, 1), expected, 1e-4f) && !Near(open.Get(3, 1), rest[1], 1e-3f), "a loud sound opens the jaw as the Mouth shapes layer's A does");
        var index = rig.Bones.Select((bone, b) => (bone.Name, b)).ToDictionary(pair => pair.Name, pair => pair.b, StringComparer.Ordinal);
        var played = rest.ToArray();
        MotionMouths.Play(played, Recipe(MouthShape.A), shapes, null, rig, index, 1);
        check(Enumerable.Range(0, rig.Bones.Length).All(b => Near(open.Get(3, b), played[b], 1e-5f)), "a loud, plain sound bakes the layer's A on every bone");

        var doubled = LipSyncClip.Build(rig, Curve(.5f), shapes, 2, 1);
        check(Near(doubled.Get(3, 1), open.Get(3, 1), 1e-4f), "Mouth open at 200 % opens a half-loud sound as far as a loud one at 100 %");

        check(Enumerable.Range(0, open.Samples).All(s => Near(open.Get(s, 3), rest[3], 1e-5f)), "a bone no base moves stays at rest");

        var round = LipSyncClip.Build(rig, Curve(1, shape: MouthShape.Oo), shapes, 1, 1);
        var wide = LipSyncClip.Build(rig, Curve(1, shape: MouthShape.Ee), shapes, 1, 1);
        check(!Near(round.Get(0, 2), wide.Get(0, 2), 1e-3f), "round and wide lips differ");
        check(LipSyncClip.Build(rig, Curve(1), shapes, 1, 1).BlendHint == 1 && LipSyncClip.Build(rig, Curve(1), shapes, 1, 0).BlendHint == 0,
            "the clip keeps the blend hint it is built with");
        check(LipSyncClip.Build(rig, Curve(1, frames: 1), shapes, 1, 1).Samples == 2, "a one-frame sound still makes a clip the bake takes");

        var face = LipRig();
        var faceRest = face.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray();
        var factor = MouthEvening.Factor(shapes, face);
        var evened = MotionExpressionMixes.ApplyDelta(faceRest[1], shapes.Jaw["j_f_ago"].AsSpan(), MouthRecipes.Weight(MouthShape.A, MouthRecipes.Jaw) * factor);
        check(factor != 1 && Near(LipSyncClip.Build(face, Curve(1), shapes, 1, 1).Get(3, 1), evened, 1e-5f),
            "on a face with both centre lip pairs the jaw bakes evened, as the layer plays it");
    }

    /// <summary>The analysis' amounts as shapes: each shape's recipe at its amount, Hiss its own shape.</summary>
    private static void Mapping(Action<bool, string> check)
    {
        static float[] At(params (MouthShape Shape, float Amount)[] shapes) => LipSyncShapes.From(Steady(1, shapes)).At(0).ToArray();
        float[] Scaled(MouthShape shape, float k) => [.. Recipe(shape).Select(value => value * k)];
        float[] Between(MouthShape a, MouthShape b) => [.. Recipe(a).Zip(Recipe(b), (x, y) => (x + y) / 2)];
        check(Near(At(), new float[MouthRecipes.Parts]) && Near(At((MouthShape.A, 1)), Recipe(MouthShape.A)) && Near(At((MouthShape.A, .5f)), Scaled(MouthShape.A, .5f)),
            "a quiet frame rests, a loud one is A, a half-loud one half an A");
        check(Near(At((MouthShape.A, .5f), (MouthShape.O, .5f)), Between(MouthShape.A, MouthShape.O)) && Near(At((MouthShape.Ee, 1)), Recipe(MouthShape.Ee)) &&
              Near(At((MouthShape.M, 1)), Recipe(MouthShape.M)), "each shape plays its recipe, and shapes blend by their amounts");
        check(Near(At((MouthShape.Rest, 1)), [.. LipSyncShapes.Hiss]) && LipSyncShapes.Hiss[MouthRecipes.Close] == 0 && LipSyncShapes.Hiss[MouthRecipes.Press] == 0,
            "a hiss plays the lip-only hiss shape");
        check(Curve(1, frames: 7).Frames == 7 && Curve(1, frames: 7).Values.Length == 7 * MouthRecipes.Parts, "one shape per frame");
        check(Near(LipSyncShapes.From(Steady(1, (MouthShape.Oo, 1)), round: false).At(0), Recipe(MouthShape.A)) &&
              Near(LipSyncShapes.From(Steady(1, (MouthShape.E, 1)), wide: false).At(0), Recipe(MouthShape.A)) &&
              Near(LipSyncShapes.From(Steady(1, (MouthShape.E, 1)), round: false).At(0), Recipe(MouthShape.E)) &&
              Near(LipSyncShapes.From(Steady(1, (MouthShape.M, 1)), round: false, wide: false).At(0), Recipe(MouthShape.M)),
            "a face without Round or Wide plays those shapes as A, so they still open");
    }

    /// <summary>A face with both centre lip pairs, so the evening can measure it: lower lips on the jaw, which turns about X to open.</summary>
    private static SkeletonDescription LipRig() => new("lip-pair-rig", "lip-pair-rig-fingerprint",
    [
        new("j_f_face", -1, 0, new BoneTransform(new Vector3(0, .06f, .01f), Quaternion.Identity, Vector3.One)),
        new("j_f_ago", 0, 0, new BoneTransform(new Vector3(0, -.05f, .02f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_l", 0, 0, new BoneTransform(new Vector3(.005f, -.055f, .07f), Quaternion.Identity, Vector3.One)),
        new("j_f_ulip_01_r", 0, 0, new BoneTransform(new Vector3(-.005f, -.055f, .07f), Quaternion.Identity, Vector3.One)),
        new("j_f_dlip_01_l", 1, 0, new BoneTransform(new Vector3(.005f, -.01f, .05f), Quaternion.Identity, Vector3.One)),
        new("j_f_dlip_01_r", 1, 0, new BoneTransform(new Vector3(-.005f, -.01f, .05f), Quaternion.Identity, Vector3.One)),
    ], [], [], []);

    /// <summary>The lips' weight scales Mouth open frame by frame, and the points go into the clip's name and bake key.</summary>
    private static void Weighted(Action<bool, string> check)
    {
        var rig = Rig();
        var rest = rig.Bones.Select(b => MotionTransform.From(b.Reference)).ToArray();
        var shapes = Bases();
        var half = LipSyncClip.Build(rig, Curve(1), shapes, .5f, 1);
        var weighted = LipSyncClip.Build(rig, Curve(1), shapes, 1, 1, weights: [new(0, .5f), new(9, .5f)], weightEnd: 9);
        check(Enumerable.Range(0, half.Samples).All(s => Enumerable.Range(0, rig.Bones.Length).All(b => Near(weighted.Get(s, b), half.Get(s, b), 1e-4f))),
            "the weight scales each frame: at 50 % the mouth opens as with Mouth open at 50 %");
        var dipped = LipSyncClip.Build(rig, Curve(1), shapes, 1, 1, weights: [new(2, 0)], weightEnd: 9);
        var full = LipSyncClip.Build(rig, Curve(1), shapes, 1, 1);
        check(Enumerable.Range(0, rig.Bones.Length).All(b => Near(dipped.Get(2, b), rest[b], 1e-5f)) && Near(dipped.Get(9, 1), full.Get(9, 1), 1e-5f),
            "a point at 0 keeps the mouth still there, and the lips open fully again at their end");
        check(Enumerable.Range(0, full.Samples).All(s => Near(LipSyncClip.Build(rig, Curve(1), shapes, 1, 1, weights: null, weightEnd: 9).Get(s, 1), full.Get(s, 1), 1e-6f)),
            "lips without points bake as before");

        var samples = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .1f)).ToArray();
        check(LipSyncNames.AudioHash(samples, 8000, 1).AsSpan().SequenceEqual(LipSyncNames.AudioHash(samples, 8000, 1, "")) &&
              !LipSyncNames.AudioHash(samples, 8000, 1, "10:0.5@63").AsSpan().SequenceEqual(LipSyncNames.AudioHash(samples, 8000, 1)) &&
              LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", Bases(), "print").AsSpan()
                  .SequenceEqual(LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", Bases(), "print", "")) &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", Bases(), "print", "10:0.5@63").AsSpan()
                  .SequenceEqual(LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", Bases(), "print")),
            "points change the name and bake key; lips without points keep theirs");
    }

    private static void Names(Action<bool, string> check)
    {
        var samples = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .1f)).ToArray();
        var shapes = Bases();
        var audio = LipSyncNames.AudioHash(samples, 8000, 1);
        var name = LipSyncNames.For("sound/test/a_very_long_ring_sound_name.scd", audio);
        check(name.StartsWith("cfxl_", StringComparison.Ordinal) && name.Length <= 31 && FaceLibraryCopy.NameProblem("cfxl_lip_nor1", name) == null,
            $"a generated lip's name is a lip name a library can hold ({name})");
        var hash = LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes, "print");
        check(LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", Bases(), "print").AsSpan().SequenceEqual(hash),
            "the same sound, shapes and Mouth open give the same bake key");
        var other = shapes with { Open = shapes.Open.SetItem("j_f_ago", Turn(.31f)) };
        check(LipSyncNames.BakeKey(samples, 8000, 1.5f, "c1801", "f0001", shapes, "print").AsSpan().SequenceEqual(hash) == false &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", other, "print").AsSpan().SequenceEqual(hash) &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes, "other").AsSpan().SequenceEqual(hash) &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c0801", "f0001", shapes, "print").AsSpan().SequenceEqual(hash),
            "another Mouth open, shape, template or face gives another bake key");
        check(LipSyncNames.For("sound/Test/Ring-Sound!.scd", audio).StartsWith("cfxl_ring_sound_", StringComparison.Ordinal),
            "the sound's name is cleaned to letters, numbers and underscores");
    }

    private static void SameNameAcrossFaces(Action<bool, string> check)
    {
        const string path = "sound/test/ring.scd";
        var samples = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .1f)).ToArray();
        var other = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .2f)).ToArray();
        var hash = LipSyncNames.AudioHash(samples, 8000, 1);
        check(LipSyncNames.For(path, hash) == LipSyncNames.For(path, LipSyncNames.AudioHash(samples, 8000, 1)),
            "the same sound and Mouth open give the same name, whatever the face");
        check(!LipSyncNames.AudioHash(samples, 8000, 1.5f).AsSpan().SequenceEqual(hash) &&
              !LipSyncNames.AudioHash(other, 8000, 1).AsSpan().SequenceEqual(hash),
            "another Mouth open or audio gives another name");
    }

    private static void BakeKeyPerFace(Action<bool, string> check)
    {
        var samples = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .1f)).ToArray();
        var shapes = Bases();
        var key = LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes, "print");
        check(LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes, "print").AsSpan().SequenceEqual(key),
            "the same face and sound give the same bake key");
        check(!LipSyncNames.BakeKey(samples, 8000, 1, "c0801", "f0001", shapes, "print").AsSpan().SequenceEqual(key) &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0002", shapes, "print").AsSpan().SequenceEqual(key),
            "another race or face folder gives another bake key");
        check(!LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes with { Jaw = shapes.Jaw.SetItem("j_f_ago", Turn(.31f)) }, "print").AsSpan().SequenceEqual(key) &&
              !LipSyncNames.BakeKey(samples, 8000, 1, "c1801", "f0001", shapes with { Press = shapes.Round }, "print").AsSpan().SequenceEqual(key) &&
              MouthRecipes.Signature.Contains(MouthEvening.TargetGap.ToString("R", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
            "every base gives another bake key, and the key holds the recipes and the evening's target");
    }

    private static void NameAndKey(Action<bool, string> check)
    {
        const string path = "sound/test/ring.scd";
        var samples = Enumerable.Range(0, 800).Select(i => MathF.Sin(i * .1f)).ToArray();
        var shapes = Bases();
        var audio = LipSyncNames.AudioHash(samples, 8000, 1);
        var (name, key) = LipSyncNames.NameAndKey(path, audio, samples, 8000, 1, "c0101", "f0001", shapes, "print-a");
        var (otherName, otherKey) = LipSyncNames.NameAndKey(path, audio, samples, 8000, 1, "c1801", "f0101", shapes with { Wide = shapes.Round }, "print-b");
        check(name == otherName && key != otherKey, "two faces give one lip name and two bake keys");
        check(name == LipSyncNames.For(path, LipSyncNames.AudioHash(samples, 8000, 1)) &&
              key == Convert.ToHexString(LipSyncNames.BakeKey(samples, 8000, 1, "c0101", "f0001", shapes, "print-a")),
            "the name comes from the audio and the key from the face");
    }

    private static void Stamp(Action<bool, string> check)
    {
        // A cached bake is stamped for each use: the name and length asked for, the cached bytes left as they were.
        var template = new TmbFileFixture.Tmb().Head(40, null, 2).Actor(2, 3).Track(3, 9).Motion(9, 40).Build();
        var cached = TmbFileFixture.BuildPap([("cfxl_lip_nor1", 0)], [template], false, []);
        var before = cached.ToArray();
        static (string? Name, int Frames) Read(byte[] pap)
        {
            var tmb = TmbFile.Parse(new AnimationPap(pap).TimelineBytes(0));
            return (tmb.Entries.Single(e => e.Magic == "C009").Text, tmb.Length);
        }
        var first = Read(LipSyncClip.Stamp(cached, 0, "cfxl_ring_aaaaaaaaaa", 120));
        var second = Read(LipSyncClip.Stamp(cached, 0, "cfxl_bell_bbbbbbbbbb", 60));
        check(first == ("cfxl_ring_aaaaaaaaaa", 120) && second == ("cfxl_bell_bbbbbbbbbb", 60),
            "a cache hit is stamped with the name and length of its use");
        check(cached.AsSpan().SequenceEqual(before), "stamping leaves the cached bake as it was");

        // A bake remembers its own entry: a face whose lip moved to another entry since never has that entry stamped from this bake.
        var face = new TmbFileFixture.Tmb().Head(30, null, 2).Actor(2, 3).Track(3, 9).Motion(9, 30).Build();
        var two = FacePapLayout.Build(1801, 0, [new("cfxf_ring_smile", 17, 1, face), new("cfxl_lip_nor1", 19, 1, template)], new byte[8]);
        var used = new LipBake(two, 1, 90, "p1").As("cfxl_ring_cccccccccc");
        var stamped = new AnimationPap(used.Pap);
        check(used.EntryIndex == 1 && used.Name == "cfxl_ring_cccccccccc" && used.Print == "p1" &&
              TmbFile.Parse(stamped.TimelineBytes(1)).Entries.Single(e => e.Magic == "C009").Text == "cfxl_ring_cccccccccc" &&
              stamped.TimelineBytes(0).SequenceEqual(new AnimationPap(two).TimelineBytes(0)),
            "a reused bake is stamped at the entry it was baked at, the others left as they were");
    }

    private static void Decode(Action<bool, string> check, Action<Action, string> reject)
    {
        var model = new ScdModel();
        var sound = new ScdModelSound();
        var header = new byte[ScdAudio.HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), (int)ScdCodec.Hca);
        model.Audio.Add(new ScdModelAudio { Header = header, Data = [1, 2] });
        sound.Entries.Add(new ScdModelEntry(0, 0));
        model.Sounds.Add(sound);
        try
        {
            LipSyncNames.Decode(model, 0, 0, "ring.scd");
            check(false, "an HCA sound is refused for lip sync");
        }
        catch (IOException e)
        {
            check(e.Message == "ring.scd can't be read for lip sync.", "an HCA sound is refused for lip sync, by its file name");
        }
        reject(() => LipSyncNames.Decode(model, 3, 0, "ring.scd"), "a sound entry the file doesn't have is refused");
    }
}
