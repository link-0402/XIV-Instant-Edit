using System.Numerics;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary>
/// One of Simple mode's sliders as it stands: every place on it counts from 0 to 1. <paramref name="Start"/> is where the file was opened,
/// <paramref name="Least"/> and <paramref name="Most"/> how far it gets with the other sliders as they are, each with why it stops there.
/// With <paramref name="Off"/> nothing can move it, and that says why.
/// </summary>
internal sealed record PhysicsSlide(PhysicsLook Look, float At, float? Start, float Least, float Most, string LeastWhy, string MostWhy, string? Off);

/// <summary>
/// A part's ball on a stick, seen from the side: the bone's head, the tip and the tip as the file was opened, in bone lengths, up being
/// positive. <paramref name="Rest"/> is the way the animation points the bone, and <paramref name="Name"/> tells two skeletons' bones apart,
/// empty for a lone one.
/// </summary>
internal sealed record PhysicsBall(string Name, Vector2 Rest, Vector2 Head, Vector2 Tip, Vector2? Was);

/// <summary>
/// Simple mode of the physics editor: four sliders per body part that set how it looks, not the settings behind it. Everything shown is
/// measured from the open file, nothing extra is kept, and only a drag or a reset writes to it. Left and right, and the bones two
/// skeletons give a part, move together and keep what sets them apart.
/// </summary>
internal sealed class PhysicsSimpleModel
{
    /// <summary> The parts with one bone and a tip each side, which the looks were checked on. The rest stays in Advanced. </summary>
    private static readonly PhysicsPart[] Known = [PhysicsPart.Chest, PhysicsPart.Pecs, PhysicsPart.Butt, PhysicsPart.Belly, PhysicsPart.Thighs];

    // Bounce's scale gives the swings too small to see little room: half of the slider is at two thirds of the degrees.
    private const float BounceCurve = 1.5f;
    // How fast the balls' body starts and stops walking: the share of the way per step.
    private const float Easing = 0.08f;
    // A nudge's speed, in bone lengths per step.
    private const float NudgeSpeed = 0.1f;

    /// <summary> Chains worked out as one: a lone one, or both sides while they have the same settings. </summary>
    private sealed record Member(List<PhysicsTipChain> Tips, PhysicsOutcome Look);

    private sealed record DragStart(PhysicsLook Look, List<Member> Members)
    {
        /// <summary> Where the slider was last asked to go, which past the end of its reach isn't where it is. </summary>
        public float? Asked { get; set; }
    }

    private sealed class BallState
    {
        public Vector3 Tip, Previous, Was, WasPrevious;
    }

    private PhysicsDocument? document;
    private PhysicsSkeleton? skeleton;
    private IReadOnlyDictionary<string, PhysicsFrame>? rest;
    private int revision;
    private List<Member> members = [];
    private List<Member> opened = [];
    private readonly Dictionary<PhysicsLook, (float Low, float High)> ends = [];
    private Dictionary<int, PhysicsPart> parts = [];
    private DragStart? drag;

    private readonly Dictionary<string, BallState> balls = new(StringComparer.Ordinal);
    private float clock, owed, walk, run;

    /// <summary> The document shown, which the sliders write to. </summary>
    public PhysicsDocument? Document => document;

    /// <summary> The open file's parts that Simple mode can set. </summary>
    public IReadOnlyList<PhysicsPart> Parts { get; private set; } = [];

    public PhysicsPart? Part { get; private set; }

    /// <summary> The looks the part has a slider for. Thighs hang straight down, so nothing makes them sag. </summary>
    public IReadOnlyList<PhysicsLook> Looks => Part == PhysicsPart.Thighs
        ? [PhysicsLook.Bounce, PhysicsLook.Wobble, PhysicsLook.Range]
        : [PhysicsLook.Sag, PhysicsLook.Bounce, PhysicsLook.Wobble, PhysicsLook.Range];

    /// <summary> The part an area of the open file belongs to; null for one Simple mode can't set. </summary>
    public PhysicsPart? PartIn(int area) => parts.TryGetValue(area, out var part) ? part : null;

    /// <summary> The areas the part's chains are in. </summary>
    public IReadOnlyList<int> Areas => members.SelectMany(member => member.Tips).Select(tip => tip.Simulator).Distinct().ToList();

    public PhysicsStandIn Motion { get; set; }

    // ---- The open file ----

    /// <summary> Shows a document; reads it again when it changed since, such as in Advanced or by an undo. </summary>
    public void Show(PhysicsDocument shown, PhysicsSkeleton bones, IReadOnlyDictionary<string, PhysicsFrame> places)
    {
        var same = ReferenceEquals(document, shown) && (ReferenceEquals(skeleton, bones) || SameBones(bones, places));
        skeleton = bones;
        rest = places;
        if (same && revision == shown.Revision)
            return;
        if (!same)
            balls.Clear();
        document = shown;
        Read();
    }

    /// <summary> The character is read anew after every preview, also in the middle of a drag; the same bones again are no change. </summary>
    private bool SameBones(PhysicsSkeleton bones, IReadOnlyDictionary<string, PhysicsFrame> places)
        => skeleton != null && skeleton.Body.SequenceEqual(bones.Body) && rest!.Count == places.Count &&
           rest.All(bone => places.TryGetValue(bone.Key, out var place) && place.Equals(bone.Value));

    public void Pick(PhysicsPart part)
    {
        if (part == Part || !Parts.Contains(part))
            return;
        Part = part;
        balls.Clear();
        Read();
    }

    private void Read()
    {
        drag = null;
        revision = document!.Revision;
        var tips = Tips(document.File);
        parts = tips.GroupBy(tip => tip.Simulator).ToDictionary(area => area.Key, area => PartOf(area.First())!.Value);
        Parts = Known.Where(part => tips.Any(tip => PartOf(tip) == part)).ToList();
        if (Part is not { } part || !Parts.Contains(part))
            Part = Parts.Count > 0 ? Parts[0] : null;
        members = Together(tips.Where(tip => PartOf(tip) == Part));
        opened = Part is null ? [] : Together(Tips(document.Start).Where(tip => PartOf(tip) == Part));
        ends.Clear();
    }

    private List<PhysicsTipChain> Tips(PhybFile file)
    {
        var tips = new List<PhysicsTipChain>();
        for (var s = 0; s < file.Simulators.Count; s++)
            for (var c = 0; c < file.Simulators[s].Chains.Count && !file.Simulators[s].Excluded; c++)
                if (PhysicsTipChain.Read(file, s, c, skeleton!, rest!) is { } tip && PartOf(tip) is { } part && Known.Contains(part))
                    tips.Add(tip);
        return tips;
    }

    private static PhysicsPart? PartOf(PhysicsTipChain tip) => PhysicsAreas.KindOf(tip.Bone)?.Part;

    private static List<Member> Together(IEnumerable<PhysicsTipChain> tips)
    {
        var found = new List<Member>();
        foreach (var tip in tips)
            if (found.FirstOrDefault(member => member.Tips.Count == 1 && member.Tips[0].Mirrors(tip)) is { } twin)
                twin.Tips.Add(tip);
            else
                found.Add(new Member([tip], new PhysicsOutcome(tip.Shape, tip.Settings)));
        return found;
    }

    // ---- Sliders ----

    public PhysicsSlide Slide(PhysicsLook look)
    {
        // What a drag can reach is worked out from its start: too much to do on every frame of it, and it doesn't change that.
        var from = drag?.Members ?? members;
        var movers = Movers(look, from);
        var start = opened.Count > 0 ? At(look, Average(look, opened)) : (float?)null;
        var at = At(look, Average(look, members));
        if (movers.Count == 0)
            return new PhysicsSlide(look, at, start, at, at, "", "", from.Any(Loose) ? "Nothing pulls it back." : "It sticks to the animation.");
        var (least, most) = Reach(look, movers);
        var (leastWhy, mostWhy) = look switch
        {
            PhysicsLook.Sag => (movers.Any(member => member.Look.Shape.Main < 0) ? "It has no spring to lift it." : "It can't lift further.",
                movers.Any(member => member.Look.SagStopsAtRange) ? "Range stops it here." : "It can't hang lower."),
            PhysicsLook.Bounce => ("It can't get firmer.", "It can't bounce more."),
            PhysicsLook.Wobble => ("It can't settle faster.", "It can't keep going longer."),
            _ => ("", ""),
        };
        return new PhysicsSlide(look, at, start, At(look, least), At(look, most), leastWhy, mostWhy, null);
    }

    /// <summary> Bounce and Wobble change several settings, so a part's chains go the same share of their ways instead of the same step. </summary>
    private static bool Shared(PhysicsLook look) => look is PhysicsLook.Bounce or PhysicsLook.Wobble;

    private static List<(int Count, PhysicsOutcome Chain)> Counted(List<Member> from) => from.Select(member => (member.Tips.Count, member.Look)).ToList();

    /// <summary> How far the chains' mean gets on the look's scale. </summary>
    private static (float Least, float Most) Reach(PhysicsLook look, List<Member> movers)
    {
        if (Shared(look))
            return PhysicsOutcome.Reach(look, Counted(movers));
        var reach = movers.Select(member => (member.Tips.Count, Reach: member.Look.Reach(look))).ToList();
        return (Mean(reach.Select(item => (item.Count, Units(look, item.Reach.Least)))), Mean(reach.Select(item => (item.Count, Units(look, item.Reach.Most)))));
    }

    /// <summary>
    /// Moves a slider to a place on it. Every move of a drag is worked out from where the drag began, so going back there puts back the same
    /// settings, and the whole drag is one undo step.
    /// </summary>
    public void Drag(PhysicsLook look, float at)
    {
        if (document is null || members.Count == 0)
            return;
        if (drag?.Look != look)
        {
            if (Movers(look, members).Count == 0)
                return;
            // The slider's ends stay for the whole drag.
            Ends(look);
            document.Checkpoint($"{Part}: {look}");
            drag = new DragStart(look, members);
        }
        if (drag.Asked == at)
            return;
        drag.Asked = at;
        var (low, high) = Ends(look);
        var movers = Movers(look, drag.Members);
        var place = Math.Clamp(at, 0, 1);
        var wanted = low + (high - low) * (look == PhysicsLook.Bounce ? MathF.Pow(place, 1 / BounceCurve) : place);
        var shift = Shared(look) ? PhysicsOutcome.Share(look, Counted(movers), wanted) : Shift(look, movers, wanted);
        var moved = new List<Member>();
        foreach (var member in drag.Members)
        {
            // At the drag's start the settings are its own.
            var settings = shift == 0 || !movers.Contains(member) ? member.Look.Settings
                : Shared(look) ? member.Look.Along(look, shift)
                : member.Look.With(look, Value(look, Units(look, member.Look.Read(look)) + shift));
            foreach (var tip in member.Tips)
                tip.Write(document.File, settings);
            moved.Add(member with { Look = new PhysicsOutcome(member.Look.Shape, settings) });
        }
        members = moved;
        document.Changed();
        revision = document.Revision;
    }

    /// <summary>
    /// How far every chain goes on the look's scale for their mean to get to <paramref name="wanted"/>. Those at the end of their reach stay
    /// there and the others go on, so the slider keeps up with the mouse.
    /// </summary>
    private static float Shift(PhysicsLook look, List<Member> movers, float wanted)
    {
        if (MathF.Abs(wanted - Average(look, movers)) < 1e-4f)
            return 0;
        var chains = movers.Select(member =>
        {
            var reach = member.Look.Reach(look);
            return (member.Tips.Count, Now: Units(look, member.Look.Read(look)), Low: Units(look, reach.Least), High: Units(look, reach.Most));
        }).ToList();
        var (less, more) = (chains.Min(chain => chain.Low - chain.Now), chains.Max(chain => chain.High - chain.Now));
        for (var i = 0; i < 30; i++)
        {
            var middle = (less + more) / 2;
            if (Mean(chains.Select(chain => (chain.Count, MathF.Min(MathF.Max(chain.Now + middle, chain.Low), chain.High)))) < wanted)
                less = middle;
            else
                more = middle;
        }
        return more;
    }

    /// <summary> Ends a drag: what the sliders can reach is worked out from here on. </summary>
    public void Release()
    {
        if (drag != null)
            Read();
    }

    /// <summary> The chains a look can change; for Sag and Bounce, those something pulls back. </summary>
    private static List<Member> Movers(PhysicsLook look, List<Member> from)
        => look is PhysicsLook.Sag or PhysicsLook.Bounce ? from.Where(member => member.Look.Steers).ToList() : from;

    /// <summary> Where a part stands on a look's scale: the mean of the chains the slider moves, or of all where it moves none. </summary>
    private static float Average(PhysicsLook look, List<Member> from)
    {
        var counted = Movers(look, from) is { Count: > 0 } movers ? movers : from;
        return Mean(counted.Select(member => (member.Tips.Count, Units(look, member.Look.Read(look)))));
    }

    private static float Mean(IEnumerable<(int Count, float Value)> values)
    {
        var (sum, count) = values.Aggregate((Sum: 0f, Count: 0), (total, item) => (total.Sum + item.Value * item.Count, total.Count + item.Count));
        return sum / Math.Max(count, 1);
    }

    private float At(PhysicsLook look, float units)
    {
        var (low, high) = Ends(look);
        var place = Math.Clamp((units - low) / (high - low), 0, 1);
        return look == PhysicsLook.Bounce ? MathF.Pow(place, BounceCurve) : place;
    }

    /// <summary> A look on its slider's scale: as it is, or the logarithm for Range, which goes by factors. </summary>
    private static float Units(PhysicsLook look, float value) => look == PhysicsLook.Range ? MathF.Log(Math.Clamp(value, 1, 180)) : value;

    private static float Value(PhysicsLook look, float units) => look == PhysicsLook.Range ? MathF.Exp(units) : units;

    /// <summary> A slider's ends on its scale, stretched when the file is outside them. </summary>
    private (float Low, float High) Ends(PhysicsLook look)
    {
        if (ends.TryGetValue(look, out var known))
            return known;
        var (low, high) = Usual(look);
        // Every part's Bounce ends where the opened file's gets to at most, so all of the slider does something.
        if (look == PhysicsLook.Bounce && Movers(look, opened) is { Count: > 0 } movers)
            high = MathF.Max(Reach(look, movers).Most, low + 1);
        var now = Average(look, members);
        var start = opened.Count > 0 ? Average(look, opened) : now;
        return ends[look] = (MathF.Min(low, MathF.Min(now, start)), MathF.Max(high, MathF.Max(now, start)));
    }

    /// <summary> About what the physics mods of a large library get to (measured 2026-12-22), in degrees and for Wobble seconds. </summary>
    private (float Low, float High) Usual(PhysicsLook look) => (look, Part) switch
    {
        (PhysicsLook.Sag, PhysicsPart.Chest) => (-20, 40),
        (PhysicsLook.Sag, PhysicsPart.Pecs) => (-20, 25),
        (PhysicsLook.Sag, PhysicsPart.Butt) => (-25, 60),
        (PhysicsLook.Sag, _) => (-50, 50),
        (PhysicsLook.Bounce, _) => (4, 60),
        (PhysicsLook.Wobble, _) => (0.25f, 3),
        _ => (Units(look, 3), Units(look, 90)),
    };

    // ---- Springs ----

    private static bool Loose(Member member) => PhysicsTipMotion.Pull(member.Look.Settings, member.Look.Shape.Loops) <= 1e-4f;

    /// <summary> A bone of the part hangs loose: nothing pulls it back, so Sag and Bounce can't move it. </summary>
    public bool NeedsSpring => members.Any(Loose);

    /// <summary> Gives the loose bones a spring to where they rest, as Advanced's Add spring does. </summary>
    public void AddSprings()
    {
        if (document is null || !NeedsSpring)
            return;
        document.Checkpoint("Add spring");
        foreach (var tip in members.Where(Loose).SelectMany(member => member.Tips))
        {
            var area = document.File.Simulators[tip.Simulator];
            if (PhysicsTemplates.RestSpring(area.Chains[tip.Chain], (short)tip.Chain, skeleton!, 0.04f) is { } spring)
                area.Attracts.Add(spring);
        }
        document.Changed();
        Read();
    }

    // ---- Reset ----

    public bool CanReset => Changed().Any();

    /// <summary> Puts what the sliders set on this part back to how the file was opened, as one undo step. </summary>
    public void Reset()
    {
        if (document is null || Changed().ToList() is not { Count: > 0 } changed)
            return;
        document.Checkpoint($"Reset {Part}");
        foreach (var (tip, was) in changed)
            tip.Restore(document.File, document.Start, was);
        document.Changed();
        Read();
    }

    /// <summary> The part's chains that differ from the opened file's with the same bone. Chains added since have none. </summary>
    private IEnumerable<(PhysicsTipChain Tip, PhysicsTipChain Was)> Changed()
    {
        var before = opened.SelectMany(member => member.Tips).ToLookup(tip => tip.Bone, StringComparer.Ordinal);
        foreach (var same in members.SelectMany(member => member.Tips).GroupBy(tip => tip.Bone, StringComparer.Ordinal))
            foreach (var (tip, was) in same.OrderBy(tip => (tip.Simulator, tip.Chain)).Zip(before[same.Key].OrderBy(tip => (tip.Simulator, tip.Chain))))
                if (!tip.SameAs(document!.File, document.Start, was))
                    yield return (tip, was);
    }

    // ---- The ball on a stick ----

    /// <summary> Gives the balls a push upwards. </summary>
    public void Nudge()
    {
        foreach (var member in Seen(members))
            if (balls.TryGetValue(member.Tips[0].Bone, out var ball))
            {
                var push = Vector3.UnitY * (NudgeSpeed * member.Look.Shape.Length);
                ball.Previous -= push;
                ball.WasPrevious -= push;
            }
    }

    /// <summary> Moves the balls on by the time that passed and gives them as they are now: one for each skeleton that has bones for the part. </summary>
    public IReadOnlyList<PhysicsBall> Balls(float seconds)
    {
        // A long pause isn't caught up on.
        owed = MathF.Min(owed + seconds, 0.1f);
        for (; owed >= PhysicsTipMotion.Step; owed -= PhysicsTipMotion.Step)
        {
            clock += PhysicsTipMotion.Step;
            walk += ((Motion == PhysicsStandIn.Walk ? 1 : 0) - walk) * Easing;
            run += ((Motion == PhysicsStandIn.Run ? 1 : 0) - run) * Easing;
            foreach (var member in Seen(members))
            {
                var was = Was(member);
                var ball = Ball(member, was);
                Move(member.Look, ref ball.Tip, ref ball.Previous);
                if (was != null)
                    Move(was, ref ball.Was, ref ball.WasPrevious);
            }
        }
        var seen = Seen(members);
        var (shift, _) = Body();
        return seen.Select(member =>
        {
            var was = Was(member);
            var ball = Ball(member, was);
            var sideways = MathF.Abs(member.Look.Shape.Rest.X) > 2 * MathF.Abs(member.Look.Shape.Rest.Z);
            Vector2 View(Vector3 place) => new Vector2(sideways ? place.X : place.Z, place.Y) / member.Look.Shape.Length;
            return new PhysicsBall(seen.Count > 1 ? PhysicsAreas.KindOf(member.Tips[0].Bone)?.Skeleton ?? "" : "", View(member.Look.Shape.Rest), View(shift), View(ball.Tip), was != null ? View(ball.Was) : null);
        }).ToList();
    }

    /// <summary> The members drawn: the first of the file for each skeleton. </summary>
    private static List<Member> Seen(List<Member> from) => from.DistinctBy(member => PhysicsAreas.KindOf(member.Tips[0].Bone)?.Skeleton).ToList();

    private PhysicsOutcome? Was(Member member) => opened.FirstOrDefault(before => before.Tips.Any(tip => tip.Bone == member.Tips[0].Bone))?.Look;

    private BallState Ball(Member member, PhysicsOutcome? was)
    {
        if (balls.TryGetValue(member.Tips[0].Bone, out var ball))
            return ball;
        ball = new BallState();
        ball.Tip = ball.Previous = Hanging(member.Look);
        ball.Was = ball.WasPrevious = was != null ? Hanging(was) : default;
        return balls[member.Tips[0].Bone] = ball;
    }

    private (Vector3 Shift, Quaternion Turn) Body()
    {
        var walking = PhysicsTipMotion.Body(PhysicsStandIn.Walk, clock);
        var running = PhysicsTipMotion.Body(PhysicsStandIn.Run, clock);
        return (walking.Shift * walk + running.Shift * run, PhysicsTipMotion.Turned(walking.Turn * walk + running.Turn * run));
    }

    private Vector3 Hanging(PhysicsOutcome look)
    {
        var (shift, turn) = Body();
        return shift + Vector3.Transform(PhysicsTipMotion.Hang(look.Shape, look.Settings) * look.Shape.Length, turn);
    }

    private void Move(PhysicsOutcome look, ref Vector3 tip, ref Vector3 previous)
    {
        var (shift, turn) = Body();
        var targets = new Vector3[look.Shape.Targets.Length];
        for (var i = 0; i < targets.Length; i++)
            targets[i] = shift + Vector3.Transform(PhysicsTipMotion.Target(look.Shape, look.Settings, i), turn);
        PhysicsTipMotion.Advance(look.Shape, look.Settings, shift, shift + Vector3.Transform(look.Shape.Rest, turn), Vector3.Transform(look.Shape.Axis, turn), targets,
            ref tip, ref previous);
    }
}
