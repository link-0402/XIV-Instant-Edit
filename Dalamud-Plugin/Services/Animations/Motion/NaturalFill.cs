using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>How a natural blend part plays.</summary>
internal enum TransitionRoute : byte
{
    /// <summary>The feet stay where they are.</summary>
    InPlace,

    /// <summary>The feet step.</summary>
    Steps,

    /// <summary>It follows one of the game's own transitions.</summary>
    Guide,

    /// <summary>It has too few frames for a natural one and blends directly.</summary>
    TooShort,

    /// <summary>Nothing natural fits and it blends directly.</summary>
    NoFit,

    /// <summary>It needs the game's transitions, which aren't loaded.</summary>
    NeedsGuides,
}

/// <summary>What a natural blend part came out as. Shortest: the fewest frames a natural one needs (0: none).</summary>
internal sealed record TransitionResult(int Part, TransitionRoute Route, StepPlanner.Steps Steps = default, string Guide = "", int Shortest = 0);

/// <summary>
/// Replaces a blend part's plain glide by a transition as a person makes it: steps between standing poses, the game's own sit-down or get-up
/// between postures. One that comes out worse than the glide isn't used; the glide then only keeps out of the floor and the body. Both ends
/// stay exactly as they are, and bones off the trunk and limbs keep the glide. Pure: preview, Live and the bake all come through here.
/// </summary>
internal static class NaturalFill
{
    /// <summary>A result this deep in the floor or the body, in metres on a leg 0.86 m long, passes even where the glide does better.</summary>
    private const float FineUnder = .01f, FineThrough = .025f, BrushThrough = .05f, WorthSlide = .15f;

    /// <summary>A result bending its joints this far past their range, in degrees, passes; the game's own sit-downs do about 30.</summary>
    private const float FineBent = 45;

    /// <summary>A result whose joints change speed by this much, in metres a frame a frame on a leg 0.86 m long, passes; the game's own sit-downs do about 0.1.</summary>
    private const float FineJolt = .14f;

    /// <summary>How many guides are tried before the glide stays.</summary>
    private const int MostGuides = 4;

    /// <summary>How far a speed of 1 a sample coasts in <paramref name="sample"/> samples when it dies away over <paramref name="carry"/>.</summary>
    public static float Coast(float sample, float carry)
    {
        var s = Math.Clamp(sample / carry, 0, 1);
        return carry * (s - s * s * s + s * s * s * s / 2);
    }

    /// <summary>
    /// Fills samples <paramref name="from"/> to <paramref name="to"/> of <paramref name="clip"/>, whose ends are right and which hold the plain
    /// glide. <paramref name="guides"/> null: the game's transitions aren't loaded yet.
    /// </summary>
    public static TransitionResult Apply(MotionClip clip, int part, int from, int to, int rate, FirstStep first, TransitionGuides? guides, CancellationToken token)
    {
        if (TransitionBody.Of(clip.Skeleton) is not { } body || clip.BlendHint != 0 || to <= from)
            return new TransitionResult(part, TransitionRoute.NoFit);
        // Nothing lies between the ends to move.
        if (to - from < 2)
            return Suggested(body, Model(clip, body, from), Model(clip, body, to), guides) is { } frames ? new TransitionResult(part, TransitionRoute.TooShort, Shortest: frames)
                : new TransitionResult(part, guides == null ? TransitionRoute.NeedsGuides : TransitionRoute.NoFit);
        var glide = new TransitionWork(body, [.. Enumerable.Range(from, to - from + 1).Select(sample => Read(clip, body, sample))], rate);
        MotionTransform[] before = Read(clip, body, Math.Max(0, from - 1)), after = Read(clip, body, Math.Min(clip.Samples - 1, to + 1));
        if (Known(glide, before, after, first, guides) is not { } solved)
        {
            var eased = new TransitionWork(body, Eased(glide, before, after), rate);
            var plain = TransitionGround.Settled(glide);
            token.ThrowIfCancellationRequested();
            var (work, result) = Solve(eased, plain, before, after, first, guides, token);
            solved = new Solved(glide, before, after, first, guides, work ?? plain, result);
            lock (Recent)
            {
                Recent.Insert(0, solved);
                if (Recent.Count > MostRecent)
                    Recent.RemoveAt(MostRecent);
            }
        }
        Write(clip, from, solved.Work, solved.Glide);
        return solved.Result with { Part = part };
    }

    /// <summary>A blend worked out, with all it was made from.</summary>
    private sealed record Solved(TransitionWork Glide, MotionTransform[] Before, MotionTransform[] After, FirstStep First, TransitionGuides? Guides, TransitionWork Work,
        TransitionResult Result);

    // The last blends worked out, the latest first: Live and the view cut the same motion, and an edit elsewhere or a clip played again
    // leaves a blend as it was.
    private const int MostRecent = 32;
    private static readonly List<Solved> Recent = [];

    /// <summary>A blend worked out before from the same poses, to a hundredth of a millimetre.</summary>
    private static Solved? Known(TransitionWork glide, MotionTransform[] before, MotionTransform[] after, FirstStep first, TransitionGuides? guides)
    {
        static bool Same(MotionTransform[] a, MotionTransform[] b)
        {
            for (var i = 0; i < a.Length; i++)
                if (Vector3.DistanceSquared(a[i].Position, b[i].Position) > 1e-10f || (a[i].Rotation - b[i].Rotation).LengthSquared() > 1e-10f ||
                    Vector3.DistanceSquared(a[i].Scale, b[i].Scale) > 1e-10f)
                    return false;
            return true;
        }
        lock (Recent)
        {
            var at = Recent.FindIndex(old => ReferenceEquals(old.Glide.Body, glide.Body) && old.Glide.Rate == glide.Rate && old.Glide.Last == glide.Last &&
                old.First == first && ReferenceEquals(old.Guides, guides) && Same(old.Before, before) && Same(old.After, after) &&
                old.Glide.Local.Zip(glide.Local).All(pair => Same(pair.First, pair.Second)));
            if (at < 0)
                return null;
            var found = Recent[at];
            Recent.RemoveAt(at);
            Recent.Insert(0, found);
            return found;
        }
    }

    private static (TransitionWork? Work, TransitionResult Result) Solve(TransitionWork eased, TransitionWork plain, MotionTransform[] before, MotionTransform[] after,
        FirstStep first, TransitionGuides? guides, CancellationToken token)
    {
        var (start, end) = (eased.Model[0], eased.Model[^1]);
        var skeleton = eased.Body.Skeleton;
        MotionTransform[] outBefore = MotionEvaluator.ModelSpace(skeleton, before), outAfter = MotionEvaluator.ModelSpace(skeleton, after);
        if (!eased.Body.Stands(start) || !eased.Body.Stands(end))
        {
            if (guides == null)
                return (null, new TransitionResult(0, TransitionRoute.NeedsGuides));
            var (picks, shortest, natural) = guides.Find(start, end, eased.Frames);
            foreach (var pick in picks.Take(MostGuides))
            {
                token.ThrowIfCancellationRequested();
                var followed = guides.Follow(pick, eased, before, after);
                if (Passes(followed, plain, outBefore, outAfter))
                    return (followed, new TransitionResult(0, TransitionRoute.Guide, Guide: pick.Guide.Name, Shortest: shortest));
            }
            // One that fits but comes out too rough hurried may do at the game's own speed.
            if (!picks.IsEmpty)
                shortest = natural;
            return (null, new TransitionResult(0, shortest > eased.Frames ? TransitionRoute.TooShort : TransitionRoute.NoFit, Shortest: shortest));
        }
        var (work, steps) = StepPlanner.Solve(eased, outBefore, outAfter, first, token);
        if (work == null)
            return (null, new TransitionResult(0, TransitionRoute.TooShort, steps, Shortest: steps.Shortest));
        TransitionGround.Settle(work);
        return Passes(work, plain, outBefore, outAfter)
            ? (work, new TransitionResult(0, steps.Count == 0 ? TransitionRoute.InPlace : TransitionRoute.Steps, steps, Shortest: steps.Shortest))
            : (null, new TransitionResult(0, TransitionRoute.NoFit));
    }

    /// <summary>
    /// Whether <paramref name="work"/> keeps out of the floor and the body as well as the <paramref name="plain"/> glide, or well enough. Legs or
    /// arms that brush the body for a moment are worth it when the feet slide much less.
    /// </summary>
    private static bool Passes(TransitionWork work, TransitionWork plain, MotionTransform[] before, MotionTransform[] after)
    {
        var (mine, its) = (TransitionGround.Flaws(work, before, after), TransitionGround.Flaws(plain, before, after));
        return mine.Under <= Math.Max(FineUnder, its.Under) && mine.Bent <= Math.Max(FineBent, its.Bent + 15) &&
               mine.Jolt <= Math.Max(FineJolt, its.Jolt + .05f) &&
               mine.Through <= Math.Max(mine.Slide < its.Slide - WorthSlide ? BrushThrough : FineThrough, its.Through);
    }

    /// <summary>
    /// The frames a natural transition between two poses (model space, on <paramref name="body"/>'s bones) looks best with: longer for a longer
    /// way or turn, and as long as the game takes between postures. Null when nothing natural fits.
    /// </summary>
    public static int? Suggested(TransitionBody body, MotionTransform[] a, MotionTransform[] b, TransitionGuides? guides)
    {
        if (!body.Stands(a) || !body.Stands(b))
            return guides?.Find(a, b, 60).Natural is > 0 and var natural ? Math.Min(natural, 150) : null;
        var way = Enumerable.Range(0, 2).Max(leg =>
        {
            var move = body.Middle(b[body.Legs[leg].Bone], leg) - body.Middle(a[body.Legs[leg].Bone], leg);
            return new Vector2(move.X, move.Z).Length();
        }) / body.Scale;
        var turn = Math.Abs(MathF.IEEERemainder(body.Facing(b) - body.Facing(a), 2 * MathF.PI)) * 180 / MathF.PI;
        return (int)MathF.Round(Math.Clamp(18 + 24 * way + .12f * turn, 18, 60));
    }

    /// <summary>The frames of a blend nothing natural fits.</summary>
    private const int Plain = 24;

    /// <summary>The frames a blend from sample <paramref name="from"/> to <paramref name="to"/> of <paramref name="clip"/> looks best with.</summary>
    public static int Suggested(MotionClip clip, int from, int to, TransitionGuides? guides)
    {
        if (TransitionBody.Of(clip.Skeleton) is not { } body)
            return Plain;
        return Suggested(body, Model(clip, body, from), Model(clip, body, to), guides) ?? Plain;
    }

    private static MotionTransform[] Model(MotionClip clip, TransitionBody body, int sample) => MotionEvaluator.ModelSpace(body.Skeleton, Read(clip, body, sample));

    /// <summary><paramref name="pose"/> moved on by <paramref name="samples"/> samples' worth of its speed, <paramref name="beyond"/> being the pose a sample the other way.</summary>
    public static MotionTransform[] Coasted(MotionTransform[] pose, MotionTransform[] beyond, float samples) =>
        [.. pose.Select((bone, b) => bone with
        {
            Position = bone.Position + (bone.Position - beyond[b].Position) * samples,
            Rotation = Quaternion.Normalize(MotionCutter.Exp(MotionCutter.Log(bone.Rotation * Quaternion.Conjugate(beyond[b].Rotation)) * samples) * bone.Rotation),
        })];

    /// <summary>
    /// The body's bones at a sample of <paramref name="clip"/>, on the root at rest as the game plays it: a save's clip still holds its own
    /// (<see cref="AnimationBakeRules.RestRoot"/>).
    /// </summary>
    public static MotionTransform[] Read(MotionClip clip, TransitionBody body, int sample)
    {
        var pose = new MotionTransform[body.Full.Length];
        for (var b = 0; b < pose.Length; b++)
        {
            var value = b == body.Root ? MotionTransform.From(body.Skeleton.Bones[b].Reference) : clip.Get(sample, body.Full[b]);
            pose[b] = value with { Rotation = Quaternion.Normalize(value.Rotation) };
        }
        return pose;
    }

    /// <summary>Puts what <paramref name="work"/> changed of <paramref name="was"/> into <paramref name="clip"/> from sample <paramref name="from"/> on; the ends never change.</summary>
    public static void Write(MotionClip clip, int from, TransitionWork work, TransitionWork was)
    {
        for (var k = 1; k < work.Last; k++)
            for (var b = 0; b < work.Local[k].Length; b++)
                if (work.Local[k][b] != was.Local[k][b])
                    clip.Set(from + k, work.Body.Full[b], work.Local[k][b]);
    }

    /// <summary>The way between both ends every natural transition starts from: their speeds die away over a few frames, and the body eases from one to the other.</summary>
    private static MotionTransform[][] Eased(TransitionWork glide, MotionTransform[] before, MotionTransform[] after)
    {
        var n = glide.Last;
        var carry = Math.Min(5f * glide.Rate, n / 3f);
        MotionTransform[] a = glide.Local[0], z = glide.Local[n];
        var poses = new MotionTransform[n + 1][];
        for (var k = 1; k < n; k++)
        {
            MotionTransform[] first = Coasted(a, before, Coast(k, carry)), last = Coasted(z, after, Coast(n - k, carry));
            var r = TransitionGround.Ease((float)k / n);
            poses[k] = [.. first.Select((bone, b) => new MotionTransform(Vector3.Lerp(bone.Position, last[b].Position, r),
                Quaternion.Normalize(Quaternion.Slerp(bone.Rotation, MotionEvaluator.Align(last[b].Rotation, bone.Rotation), r)), Vector3.Lerp(bone.Scale, last[b].Scale, r)))];
        }
        (poses[0], poses[n]) = ((MotionTransform[])a.Clone(), (MotionTransform[])z.Clone());
        return poses;
    }
}
