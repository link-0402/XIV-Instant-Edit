using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui;
using InstantEdit.Ui.Timeline;

/// <summary>
/// Natural blends: steps between standing poses, a guide between postures, the floor and the body kept clear, both ends as they are; the
/// edits, saved cuts, append and texts that go with them.
/// </summary>
internal static class NaturalTransitionFixture
{
    private const int Start = 30, Again = 60, Source = 100;
    private const float Cm = .01f;

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        Steps(check);
        Short(check);
        Postures(check);
        Ground(check);
        Others(check);
        Saves(check);
        Edits(check, reject);
        Appended(check);
        TooShort(check);
    }

    private static readonly SkeletonDescription Rig = Person();
    private static readonly TransitionBody Body = TransitionBody.Of(Rig)!;

    /// <summary>Two standing poses with the feet apart: one foot bears while the other swings, and what is around the blend doesn't change.</summary>
    private static void Steps(Action<bool, string> check)
    {
        var clip = Two(Standing(0, 0), Standing(.35f, .2f));
        var (glide, _) = Cut(clip, 24, natural: false);
        var (steps, made) = Cut(clip, 24);
        check(made is { Part: 1, Route: TransitionRoute.Steps, Steps: { Count: 2, Choice: true } }, "natural blend: feet apart between standing poses step");
        check(Slides(glide, 24) > 5 * Cm && Slides(steps, 24) < 1 * Cm, "natural blend: one foot stays while the other moves, where a direct one slides both");
        check(Lowest(steps) > -.2f * Cm, "natural blend: no sole goes under the floor");
        check(Highest(steps, 24) > 1.5f * Cm, "natural blend: a stepping foot leaves the floor");
        check(Same(glide, steps, 0, Start) && Same(glide, steps, Start + 24, glide.Samples - 1), "natural blend: both ends and everything around them stay exactly as they are");

        var (left, leftMade) = Cut(clip, 24, first: FirstStep.Left);
        var (right, rightMade) = Cut(clip, 24, first: FirstStep.Right);
        check(leftMade is { Route: TransitionRoute.Steps, Steps.LeftFirst: true } && rightMade is { Route: TransitionRoute.Steps, Steps.LeftFirst: false } &&
              MovesFirst(left) == 0 && MovesFirst(right) == 1, "natural blend: the chosen foot steps first");

        check(Cut(Two(Standing(0, 0), Standing(0, 0, .03f)), 24).Result?.Route == TransitionRoute.InPlace, "natural blend: feet that needn't move stay in place");
        check(Same(steps, Cut(clip, 24).Clip, 0, steps.Samples - 1), "natural blend: the same cut comes out the same");

        TransitionWork Pose(MotionTransform[] pose) => new(Body, [pose], 1);
        int Suggested(MotionTransform[] to) => NaturalFill.Suggested(Body, Pose(Standing(0, 0)).Model[0], Pose(to).Model[0], null) ?? 0;
        check(Suggested(Standing(0, 0)) == 18 && Suggested(Standing(.35f, .2f)) is > 18 and <= 60, "natural blend: a longer way is suggested more frames");
        check(NaturalFill.Suggested(Body, Pose(Standing(0, 0)).Model[0], Pose(Sitting()).Model[0], null) == null, "natural blend: without the game's transitions nothing is suggested between postures");
    }

    /// <summary>Too few frames for the steps: the blend stays direct and says how many it takes; with those it steps.</summary>
    private static void Short(Action<bool, string> check)
    {
        var clip = Two(Standing(0, 0), Standing(.35f, .2f));
        var (_, made) = Cut(clip, 6);
        check(made is { Route: TransitionRoute.TooShort, Shortest: > 6 and <= 26 }, "natural blend: too few frames blend directly and name the fewest");
        check(Cut(clip, made!.Shortest).Result?.Route == TransitionRoute.Steps, "natural blend: with that many frames it steps");
        check(Cut(clip, 1).Result is { Route: TransitionRoute.TooShort, Shortest: > 1 } one && Cut(clip, one.Shortest).Result?.Route == TransitionRoute.Steps,
            "natural blend: a single frame says the same");
    }

    /// <summary>Standing to sitting follows a guide, forwards or, for one that goes both ways, backwards.</summary>
    private static void Postures(Action<bool, string> check)
    {
        var clip = Two(Standing(0, 0), Sitting());
        check(Cut(clip, 40, load: false).Result?.Route == TransitionRoute.NeedsGuides, "posture blend: it waits for the game's transitions");
        check(Cut(clip, 40, guides: TransitionGuides.Of(Rig, [])).Result?.Route == TransitionRoute.NoFit, "posture blend: with none of them it blends directly");

        // The guide sits down somewhere else, turned another way.
        var down = Moving(40, k => Placed(Between(Standing(0, 0), Sitting(), TransitionGround.Ease(k / 40f)), new Vector3(1, 0, -2), 70));
        var guides = TransitionGuides.Of(Rig, [("sit-down", true, down)]);
        var (sat, made) = Cut(clip, 40, guides: guides);
        check(made is { Route: TransitionRoute.Guide, Guide: "sit-down" }, "posture blend: it follows the game's sit-down");
        check(Same(Cut(clip, 40, natural: false).Clip, sat, 0, Start) && Same(Cut(clip, 40, natural: false).Clip, sat, Start + 40, sat.Samples - 1) && Lowest(sat) > -1 * Cm,
            "posture blend: both ends stay exactly as they are and the feet out of the floor");
        check(Cut(Two(Sitting(), Standing(0, 0)), 40, guides: guides).Result?.Route == TransitionRoute.Guide, "posture blend: a guide that goes both ways gets up again");
        check(Cut(Two(Sitting(), Standing(0, 0)), 40, guides: TransitionGuides.Of(Rig, [("sit-down", false, down)])).Result?.Route == TransitionRoute.NoFit,
            "posture blend: one that goes one way doesn't");
        check(Cut(clip, 6, guides: guides).Result is { Route: TransitionRoute.TooShort, Shortest: > 6 }, "posture blend: too few frames name the fewest");
    }

    /// <summary>A blend whose foot dips under the floor is raised, and only there.</summary>
    private static void Ground(Action<bool, string> check)
    {
        var sinking = Enumerable.Range(0, 25).Select(k => Standing(0, 0, .04f * TransitionGround.Bump(k / 24f), sink: true)).ToArray();
        var work = new TransitionWork(Body, sinking, 1);
        float Low(TransitionWork of) => of.Model.Min(model => Enumerable.Range(0, 2).Min(leg => Body.Low(model[Body.Legs[leg].Bone], leg)));
        var settled = TransitionGround.Settled(work);
        check(Low(work) < -3 * Cm && Low(settled) > -.3f * Cm, "a blend's sole is raised out of the floor");
        check(settled.Local[0].SequenceEqual(work.Local[0]) && settled.Local[^1].SequenceEqual(work.Local[^1]), "its ends stay as they are");
        var clear = new TransitionWork(Body, [.. Enumerable.Range(0, 25).Select(_ => Standing(0, 0))], 1);
        check(TransitionGround.Settled(clear).Local.Zip(clear.Local).All(pair => pair.First.SequenceEqual(pair.Second)), "a blend that is clear already isn't changed");
        check(TransitionGround.Settled(work, work).Local.Zip(work.Local).All(pair => pair.First.SequenceEqual(pair.Second)), "what the motion does itself isn't changed");
    }

    /// <summary>Skeletons without a person's body, and blends saved before there was a choice, glide as before.</summary>
    private static void Others(Action<bool, string> check)
    {
        SkeletonDescription prop = new("prop", "prop-natural", [new("n_root", -1, 0, T(Vector3.Zero)), new("n_hara", 0, 0, T(Vector3.UnitY))], [], [], []);
        var clip = new MotionClip(prop, Source / 30f, Source + 1);
        for (var k = 0; k <= Source; k++)
        {
            clip.Set(k, 0, MotionTransform.From(prop.Bones[0].Reference));
            clip.Set(k, 1, new(new Vector3(k * .01f, 1, 0), Quaternion.Identity, Vector3.One));
        }
        var (natural, made) = Cut(clip, 24);
        check(made?.Route == TransitionRoute.NoFit && Same(Cut(clip, 24, natural: false).Clip, natural, 0, natural.Samples - 1), "natural blend: without a person's body it is the direct one");

        var old = JsonSerializer.Deserialize<MotionCuts>("""{"Source":100,"Parts":[{"From":0,"To":30},{"From":30,"To":54,"Blend":true},{"From":60,"To":100}],"Joins":[{"Frames":12,"Placement":1},{"Frames":12,"Placement":1}]}""")!;
        old.Validate();
        check(!old.BlendsNaturally && old.Joins.All(join => !join.Clear) && MotionJoin.ForCut.Clear, "saved cuts play as they did: direct blends and joins without corrections");
        var now = Cuts(24, true, FirstStep.Right);
        var kept = JsonSerializer.Deserialize<MotionCuts>(JsonSerializer.Serialize(now))!;
        check(kept.Parts.SequenceEqual(now.Parts) && kept.BlendsNaturally && kept.Joins.All(join => join.Clear), "a natural blend and its first step are saved with the cuts");
    }

    /// <summary>A save's clip still holds the root's own track and its blend hint, which the decode Live shows doesn't: both come out the same.</summary>
    private static void Saves(Action<bool, string> check)
    {
        var clip = Two(Standing(0, 0), Standing(.35f, .2f));
        var root = MotionEvaluator.Index(Rig)["n_root"];
        var sunk = clip.Clone();
        for (var k = 0; k < sunk.Samples; k++)
            sunk.Set(k, root, sunk.Get(k, root) with { Position = new Vector3(k * .01f, -.1f, 0) });
        var (shown, saved) = (Cut(clip, 24).Clip, Cut(sunk, 24));
        check(saved.Result?.Route == TransitionRoute.Steps && Enumerable.Range(0, shown.Samples).All(k => Enumerable.Range(0, shown.Bones).Where(b => b != root)
                  .All(b => Vector3.Distance(shown.Get(k, b).Position, saved.Clip.Get(k, b).Position) < 1e-4f && Math.Abs(Quaternion.Dot(shown.Get(k, b).Rotation, saved.Clip.Get(k, b).Rotation)) > .99999f)) &&
              saved.Clip.Get(0, root).Position.Y < -.05f, "natural blend: a root track of its own changes nothing and stays in the file");

        var additive = new MotionClip(Rig, clip.Duration, clip.Samples) { SourceTracks = clip.SourceTracks, BlendHint = 1 };
        additive.CopyFrom(clip);
        var (natural, made) = Cut(additive, 24);
        check(made?.Route == TransitionRoute.NoFit && Same(natural, Cut(additive, 24, natural: false).Clip, 0, natural.Samples - 1), "natural blend: an additive clip blends directly");

        // Played twice, the blend comes out the same both times.
        var once = Cuts(24, true);
        var twice = once with { Parts = [.. once.Parts, .. once.Parts], Joins = [.. once.Joins, MotionJoin.ForCut with { Frames = 0 }, .. once.Joins] };
        var results = new List<TransitionResult>();
        var played = MotionCutter.Apply(clip, twice, (int)twice.Span, guides: TransitionGuides.Of(Rig, []), results: results);
        check(results.Count == 2 && results[0] with { Part = 4 } == results[1] && Enumerable.Range(Start, 24).All(k => Enumerable.Range(0, played.Bones).All(b =>
                Vector3.Distance(played.Get(k, b).Position, played.Get(k + (int)once.Span, b).Position) < 1e-4f)), "natural blend: played again it is the same");
    }

    private static void Edits(Action<bool, string> check, Action<Action, string> reject)
    {
        var slow = TimelineEdits.SetLength(CutEdits.SetBlend(CutEdits.CutAt(CutEdits.CutAt(new TimelineDocument(Source, Source, null, [], 1), 30), 40), 1, true), 300, false);
        double Plays(TimelineDocument of) => of.Cuts!.PartEnd(1, of.Length) - of.Cuts.PartStart(1, of.Length);
        check(Plays(CutEdits.SetBlendLength(slow, 1, 16, out _)) < 15.5 && Plays(CutEdits.SetBlendLength(slow, 1, 16, out _, atLeast: true)) > 16 - 1e-6,
            "Use N frames never comes out shorter on a slowed clip");
        var doc = new TimelineDocument(Source, Source, null, [], 1);
        var parts = CutEdits.CutAt(CutEdits.CutAt(doc, 30), 60);
        var blend = CutEdits.SetBlend(parts, 1, true);
        check(blend.Cuts!.Parts[1] is { Blend: true, Natural: true, First: FirstStep.Auto }, "Replace with blend makes a natural one");
        var left = CutEdits.SetTransition(blend, 1, true, FirstStep.Left);
        var direct = CutEdits.SetTransition(left, 1, false, FirstStep.Left);
        check(left.Cuts!.Parts[1].First == FirstStep.Left && direct.Cuts!.Parts[1] is { Natural: false, First: FirstStep.Auto, Blend: true } && direct.Length == doc.Length,
            "a blend's transition and first step change in place; a direct one has no first step");
        check(ReferenceEquals(CutEdits.SetTransition(left, 1, true, FirstStep.Left), left) && ReferenceEquals(CutEdits.SetTransition(left, 0, true, FirstStep.Left), left),
            "setting it as it is, or on a part that isn't a blend, changes nothing");
        check(CutEdits.SetBlend(left, 1, false).Cuts!.Parts[1] is { Blend: false, Natural: false, First: FirstStep.Auto }, "a part back on its own motion keeps nothing of it");
        check(CutEdits.MovePart(CutEdits.CutAt(doc, 50), 1, 20, out _).Cuts!.Parts[1] is { Blend: true, Natural: true }, "moving a part away opens a natural blend");
        check(CutEdits.SetBlendLength(left, 1, 40, out _).Cuts!.Parts[1] is { Natural: true, First: FirstStep.Left, Frames: 40 }, "a new length keeps the choice");
        reject(() => Cuts(24, true, (FirstStep)9).Validate(), "a first step that doesn't exist is refused");

        var editor = new TimelineEditor(blend);
        check(editor.SetTransition(1, false, FirstStep.Auto) && !editor.Document.Cuts!.BlendsNaturally, "the panel's choice goes in");
        editor.Undo();
        check(ReferenceEquals(editor.Document, blend), "as one undo step");

        // Holding + on a length, or typing it: the blend is solved once, when the field is left.
        var clip = Two(Standing(0, 0), Standing(.35f, .2f));
        var decode = new MotionDecode(new TimelineSession(null, null!, null!, null!, null, null!, null!, null!));
        var cut = decode.OutputMotion(editor, clip);
        editor.BeginFieldEdit();
        editor.SetBlendLength(1, 20);
        var stands = ReferenceEquals(decode.OutputMotion(editor, clip), cut);
        editor.SetBlendLength(1, 24);
        stands &= ReferenceEquals(decode.OutputMotion(editor, clip), cut);
        editor.EndFieldEdit();
        var solved = decode.OutputMotion(editor, clip);
        check(stands && !ReferenceEquals(cut, clip) && !ReferenceEquals(solved, cut) && ReferenceEquals(decode.OutputMotion(editor, clip), solved),
            "the last cut stands while a length is held or typed, and the new one is cut once the field is left");
        var plain = new TimelineEditor(doc);
        var whole = ReferenceEquals(decode.OutputMotion(plain, clip), clip);
        plain.BeginFieldEdit();
        whole &= plain.SetPartLength(0, 60) && ReferenceEquals(decode.OutputMotion(plain, clip), clip);
        plain.EndFieldEdit();
        check(whole && !ReferenceEquals(decode.OutputMotion(plain, clip), clip), "on an uncut clip its own motion stands meanwhile, not an older cut");
    }

    /// <summary>Add transition: a natural blend part between the timeline and the added animation, and a plain append once it is removed.</summary>
    private static void Appended(Action<bool, string> check)
    {
        MotionReplacement added = new([1], "p", "added", 151, "Wave", "", null, ReplacementKind.Appended);
        var doc = new TimelineDocument(Source, Source, null, [], 1);
        var editor = new TimelineEditor(doc);
        check(editor.AppendMotion(added, new AppendedBlend(Source, 30)) && editor.Document is { Length: 180, Cuts: { Source: 151, Parts: [{ From: 0, To: Source }, { Blend: true, Natural: true, Frames: 30 }, { From: Source + 1, To: 151 }] } } &&
              editor.SelectedCut is { Target: TimelineCutTarget.Part, Index: 1 }, "Add transition puts a natural blend before the added animation and selects it");
        editor.Document.Cuts!.Validate();
        check(editor.RemoveSelectedPart() && editor.Document is { Length: 150, Cuts: { Parts: [{ To: Source }, { From: Source + 1 }], Joins: [{ Frames: 0 }] } },
            "without that part the two play right after each other");
        check(TimelineEdits.AppendMotion(doc, added) is { Length: 151, Cuts: null }, "an append without it cuts nothing");
        var full = TimelineEdits.AppendMotion(doc, added with { Frames = TimelineDocument.MaxLength }, blend: new AppendedBlend(Source, 30));
        check(full is { Length: TimelineDocument.MaxLength, Cuts.Parts: [_, { Frames: 1 }, _] }, "the blend fits in what the longest timeline leaves");
    }

    private static void TooShort(Action<bool, string> check)
    {
        bool Offers(TransitionRoute route) => TimelineWindowViews.TransitionLine(new TransitionResult(1, route, new StepPlanner.Steps(false, 0, true, 12), "", 16)).Item2;
        check(Enum.GetValues<TransitionRoute>().All(route => Offers(route) == (route == TransitionRoute.TooShort)), "only a blend too short offers the frames it needs");
    }

    // The clip holds one pose up to Start and another from Again on; the blend part leads from one into the other.
    private static MotionClip Two(MotionTransform[] a, MotionTransform[] b) => Moving(Source, k => k <= Start ? a : b);

    private static MotionClip Moving(int frames, Func<int, MotionTransform[]> pose)
    {
        var clip = new MotionClip(Rig, frames / 30f, frames + 1) { SourceTracks = [.. Enumerable.Range(0, Rig.Bones.Length).Select(b => (short)b)] };
        for (var k = 0; k <= frames; k++)
        {
            var local = pose(k);
            for (var b = 0; b < clip.Bones; b++)
                clip.Set(k, b, MotionTransform.From(Rig.Bones[b].Reference));
            for (var b = 0; b < local.Length; b++)
                clip.Set(k, Body.Full[b], local[b]);
        }
        return clip;
    }

    private static MotionCuts Cuts(int frames, bool natural, FirstStep first = FirstStep.Auto) => new(Source,
        [new(0, Start), new(Start, Start + frames, Blend: true, Natural: natural, First: first), new(Again, Source)], [MotionJoin.ForCut, MotionJoin.ForCut]);

    private static (MotionClip Clip, TransitionResult? Result) Cut(MotionClip clip, int frames, bool natural = true, FirstStep first = FirstStep.Auto, TransitionGuides? guides = null,
        bool load = true)
    {
        var results = new List<TransitionResult>();
        var cuts = Cuts(frames, natural, first);
        var output = MotionCutter.Apply(clip, cuts, (int)cuts.Span, guides: load ? guides ?? TransitionGuides.Of(clip.Skeleton, []) : null, results: results);
        return (output, results.SingleOrDefault());
    }

    private static MotionTransform[] Model(MotionClip clip, int sample) => MotionEvaluator.ModelSpace(Body.Skeleton, NaturalFill.Read(clip, Body, sample));

    private static Vector3 Foot(MotionClip clip, int sample, int leg) => Body.Middle(Model(clip, sample)[Body.Legs[leg].Bone], leg);

    /// <summary>How far the stiller foot moves over the floor from frame to frame of the blend, added up: nothing while one bears.</summary>
    private static float Slides(MotionClip clip, int frames) => Enumerable.Range(Start, frames).Sum(k => Enumerable.Range(0, 2).Min(leg =>
    {
        var move = Foot(clip, k + 1, leg) - Foot(clip, k, leg);
        return new Vector2(move.X, move.Z).Length();
    }));

    private static int MovesFirst(MotionClip clip) => Enumerable.Range(Start, 24).Select(k => Enumerable.Range(0, 2)
        .Select(leg => (Leg: leg, Way: Vector3.Distance(Foot(clip, k, leg), Foot(clip, Start, leg)))).MaxBy(foot => foot.Way)).First(foot => foot.Way > 2 * Cm).Leg;

    private static float Lowest(MotionClip clip) => Enumerable.Range(0, clip.Samples).Min(k => Enumerable.Range(0, 2).Min(leg => Body.Low(Model(clip, k)[Body.Legs[leg].Bone], leg)));

    private static float Highest(MotionClip clip, int frames) =>
        Enumerable.Range(Start, frames).Max(k => Enumerable.Range(0, 2).Max(leg => Body.Low(Model(clip, k)[Body.Legs[leg].Bone], leg)));

    private static bool Same(MotionClip a, MotionClip b, int from, int to) =>
        a.Samples == b.Samples && Enumerable.Range(from, to - from + 1).All(k => Enumerable.Range(0, a.Bones).All(bone => a.Get(k, bone) == b.Get(k, bone)));

    /// <summary>
    /// Standing with the soles on the floor, the left foot <paramref name="ahead"/> and the right one <paramref name="aside"/> from under the
    /// hips; the hips <paramref name="lower"/>, the feet with them when they <paramref name="sink"/>.
    /// </summary>
    private static MotionTransform[] Standing(float ahead, float aside, float lower = 0, bool sink = false)
    {
        var work = new TransitionWork(Body, [[.. Body.Skeleton.Bones.Select(bone => MotionTransform.From(bone.Reference))]], 1);
        MotionTransform At(int leg) => work.Model[0][Body.Legs[leg].Bone];
        work.MoveBody(0, new Vector3(0, -Enumerable.Range(0, 2).Min(leg => Body.Low(At(leg), leg)), 0));
        MotionTransform[] feet = [At(0), At(1)];
        // Lower with the feet apart, so both legs reach; sunk feet come down with the hips.
        work.MoveBody(0, new Vector3(-aside / 2, -.05f - lower, ahead / 2));
        for (var leg = 0; leg < 2; leg++)
            work.SetFoot(0, leg, feet[leg] with { Position = feet[leg].Position + new Vector3(leg == 1 ? -aside : 0, sink ? -lower : 0, leg == 0 ? ahead : 0) });
        return work.Local[0];
    }

    /// <summary>As on a chair: the hips low and back, the feet where they stood.</summary>
    private static MotionTransform[] Sitting()
    {
        var work = new TransitionWork(Body, [Standing(0, 0)], 1);
        MotionTransform[] feet = [.. Body.Legs.Select(leg => work.Model[0][leg.Bone])];
        work.MoveBody(0, new Vector3(0, -.38f, -.3f));
        for (var leg = 0; leg < 2; leg++)
            work.SetFoot(0, leg, feet[leg]);
        return work.Local[0];
    }

    /// <summary>Between two poses with the same feet: the hips on the way, the legs reaching.</summary>
    private static MotionTransform[] Between(MotionTransform[] a, MotionTransform[] b, float along)
    {
        var work = new TransitionWork(Body, [(MotionTransform[])a.Clone(), b], 1);
        MotionTransform[] feet = [.. Body.Legs.Select(leg => work.Model[0][leg.Bone])];
        work.MoveBody(0, (work.Model[1][Body.Hips].Position - work.Model[0][Body.Hips].Position) * along);
        for (var leg = 0; leg < 2; leg++)
            work.SetFoot(0, leg, feet[leg]);
        return work.Local[0];
    }

    private static MotionTransform[] Placed(MotionTransform[] pose, Vector3 by, float degrees)
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180);
        pose[Body.Hara] = pose[Body.Hara] with { Position = Vector3.Transform(pose[Body.Hara].Position, turn) + by, Rotation = turn * pose[Body.Hara].Rotation };
        return pose;
    }

    /// <summary>The hip drag's body with a neck and a head.</summary>
    private static SkeletonDescription Person()
    {
        var body = HipDragFixture.Body();
        var chest = (short)MotionEvaluator.Index(body)["j_sebo_c"];
        return new("person", "person-fingerprint",
            [.. body.Bones, new("j_kubi", chest, 0, T(new Vector3(0, .15f, 0))), new("j_kao", (short)body.Bones.Length, 0, T(new Vector3(0, .1f, 0)))], [], [], []);
    }

    private static BoneTransform T(Vector3 position) => new(position, Quaternion.Identity, Vector3.One);
}
