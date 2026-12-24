using System.Numerics;

namespace InstantEdit.Services.Physics;

/// <summary> What a person sees of a jiggling part, each a slider of Simple mode. </summary>
internal enum PhysicsLook
{
    /// <summary> Degrees the tip hangs below where the animation puts it, standing still; negative above it. </summary>
    Sag,
    /// <summary> Degrees it swings up and down while walking and running (<see cref="PhysicsTipMotion.Track.Bounce(PhysicsTipSettings)"/>). </summary>
    Bounce,
    /// <summary> Seconds until a swing has shrunk to a tenth. </summary>
    Wobble,
    /// <summary> The swing limit in degrees. </summary>
    Range,
}

/// <summary>
/// How one chain looks with some settings, and the settings that make it look otherwise. Sag moves Weight, then the main spring up or
/// down, and Range the swing limit. Bounce and Wobble change several settings together, since no single one gets far: how firmly the
/// springs and Follow pose pull, with Weight holding the sag, Settle, and for more bounce also the swing and speed limits.
/// </summary>
internal sealed class PhysicsOutcome(PhysicsTipShape shape, PhysicsTipSettings settings)
{
    /// <summary> The furthest a Sag drag moves the main spring's target, in metres. </summary>
    public const float MostLift = 0.15f;

    /// <summary> Wobble counts no further, in seconds: what hardly anything pulls back or slows down never comes to rest. </summary>
    public const float LongestWobble = 5;

    // The whole pull where less Bounce ends. From a full 1 on, the tip sticks to its springs and nothing holds the sag.
    private const float FirmestPull = 0.6f;
    // No single spring gets firmer than this.
    private const float FirmestSpring = 0.9f;
    // The pulls among which a bone swings in time with the steps of a walk or run, and how many of them are tried.
    private const float SlowestInTime = 0.012f;
    private const float FastestInTime = 0.1f;
    private const int TriedInTime = 9;
    // They are compared with some damping: without any, the swing jumps from one pull to the next.
    private const float TriedSettle = 0.05f;
    // What more bounce opens the limits to, at least: a bouncy part swings this far and this fast.
    private const float OpenSwing = MathF.PI / 2;
    private const float OpenSpeed = 4;
    // Where more Wobble ends: a pull at which an undamped swing goes on for three seconds.
    private const float WobblePull = 0.025f;
    // Where less Wobble ends. Past it chests and butts don't settle any faster.
    private const float MostSettle = 0.3f;
    // Added to Settle, so that a way in even factors can get to 0.
    private const float SettleFloor = 0.02f;
    // Places worked out on the way to either end.
    private const int WaySteps = 8;
    // Weight goes up to where gravity pulls this many times as hard as the way back does at the bone's full length.
    private const float MostGravity = 1.5f;
    // Goals this close to the end of the reach stop there: past it Weight grows without showing.
    private const float SagSlack = 0.01f;

    private PhysicsTipMotion.Track? track;
    private float? bounce;
    private readonly Dictionary<PhysicsLook, float[]> ways = [];
    private float? inTime, firmStart, firmest;
    private (float Low, float High)? path;

    public PhysicsTipShape Shape { get; } = shape;
    public PhysicsTipSettings Settings { get; } = settings;

    private float SelfPull { get; } = PhysicsTipMotion.Pull(settings, shape.Loops);

    /// <summary> Something pulls the tip back without gluing it there, so firmness and weight can change how it moves. </summary>
    public bool Steers => SelfPull is > 1e-4f and < 1 - 1e-4f;

    public float Sag => SagOf(Settings);

    public float Bounce => bounce ??= Walked.Bounce(Settings);

    public float Wobble => Lasts(Settings);

    private PhysicsTipMotion.Track Walked => track ??= new PhysicsTipMotion.Track(Shape, Settings);

    public float Read(PhysicsLook look) => look switch
    {
        PhysicsLook.Sag => Sag,
        PhysicsLook.Bounce => Bounce,
        PhysicsLook.Wobble => Wobble,
        _ => PhysicsTemplates.Degrees(Settings.Swing),
    };

    /// <summary> The least and most of a look this chain can get to with its other settings as they are. </summary>
    public (float Least, float Most) Reach(PhysicsLook look)
    {
        switch (look)
        {
            case PhysicsLook.Sag:
                return Steers ? (SagOf(Sagged(Path.Low)), SagOf(Sagged(Path.High))) : (Sag, Sag);
            case PhysicsLook.Bounce or PhysicsLook.Wobble:
                return Reach(look, [(1, this)]);
            default:
                // At 0 nothing moves at all.
                return (MathF.Min(Read(look), 1), 180);
        }
    }

    /// <summary> Whether the swing limit is what ends the sag's reach downwards, not Weight. </summary>
    public bool SagStopsAtRange
    {
        get
        {
            var end = Sagged(Path.High);
            return Steers && SagOf(end) < SagOf(end with { Swing = MathF.PI }) - 0.5f;
        }
    }

    /// <summary> The settings that make <paramref name="look"/> read <paramref name="goal"/>, or as near as it gets. The settings themselves at today's. </summary>
    public PhysicsTipSettings With(PhysicsLook look, float goal) => look switch
    {
        PhysicsLook.Sag => WithSag(goal),
        PhysicsLook.Bounce or PhysicsLook.Wobble => Along(look, Share(look, [(1, this)], goal)),
        // Files hold limits past 180, which are as good as none, and under the least, which stay.
        _ => MathF.Abs(goal - MathF.Min(Read(look), 180)) < 1e-3f || goal <= 1 && Read(look) <= 1
            ? Settings
            : Settings with { Swing = Math.Clamp(PhysicsTemplates.Radians(goal), PhysicsTemplates.Radians(1), MathF.PI) },
    };

    // ---- Sag ----

    private float SagOf(PhysicsTipSettings tried) => Latitude(Vector3.Normalize(Shape.Rest)) - Latitude(PhysicsTipMotion.Hang(Shape, tried));

    private static float Latitude(Vector3 direction) => PhysicsTemplates.Degrees(MathF.Asin(Math.Clamp(direction.Y, -1, 1)));

    /// <summary> Weight does something: the area has gravity, downwards. </summary>
    private bool Weighs => Shape.Gravity.Y < -0.01f && Settings.Weight >= 0;

    private float MainStrength => Shape.Main < 0 ? 0 : Settings.Springs[Shape.Main];

    /// <summary>
    /// How far a drag of Sag goes both ways, as <see cref="Sagged"/> counts it. Areas without gravity move their spring both ways. The
    /// spring's last stretch, taking strength from Follow pose, counts only where that goes on the same way.
    /// </summary>
    private (float Low, float High) Path
    {
        get
        {
            if (path is { } known)
                return known;
            var lift = MathF.Abs(MainStrength) > 1e-6f ? 1f : 0f;
            var low = -lift;
            var high = Weighs ? MathF.Max(Settings.Weight, MostWeight) : lift;
            if (MainStrength > 0 && Settings.Follow is > 0 and < 1)
            {
                if (SagOf(Sagged(-2)) < SagOf(Sagged(-1)))
                    low = -2;
                if (!Weighs && SagOf(Sagged(2)) > SagOf(Sagged(1)))
                    high = 2;
            }
            path = (low, high);
            return path.Value;
        }
    }

    /// <summary> The weight at which gravity outdoes the way back, or what the speed limit still lets through. </summary>
    private float MostWeight
    {
        get
        {
            var step = Shape.Gravity.Length() * PhysicsTipMotion.Step * PhysicsTipMotion.Step;
            return MathF.Min(MostGravity * SelfPull / (1 - SelfPull) * Shape.Length, Settings.MaxSpeed * PhysicsTipMotion.Step / 2) / step;
        }
    }

    /// <summary>
    /// The settings <paramref name="at"/> along the way from lifted to heavy. With gravity, from 0 up it's the Weight itself; without, 0 is
    /// today. From there to 1 either way the main spring moves <see cref="MostLift"/>, and on to 2 it takes over Follow pose's strength,
    /// the whole pull staying the same.
    /// </summary>
    private PhysicsTipSettings Sagged(float at)
    {
        if (Weighs && at >= 0)
            return Settings with { Weight = at };
        var moved = Settings with
        {
            Weight = Weighs ? 0 : Settings.Weight,
            // A negative spring pushes away from its target, so it lifts the tip by going down.
            Lift = Settings.Lift - Math.Clamp(at, -1, 1) * MostLift * MathF.Sign(MainStrength),
        };
        var given = MathF.Abs(at) - 1;
        if (given <= 0)
            return moved;
        var follow = Settings.Follow * (1 - given);
        var springs = (float[])Settings.Springs.Clone();
        springs[Shape.Main] = 1 - (1 - Settings.Follow) * (1 - MathF.Min(MainStrength, 1)) / (1 - follow);
        return moved with { Follow = follow, Springs = springs };
    }

    private PhysicsTipSettings WithSag(float goal)
    {
        var now = Sag;
        if (!Steers || MathF.Abs(goal - now) < 1e-3f)
            return Settings;
        var (least, most) = Reach(PhysicsLook.Sag);
        var today = Weighs ? Settings.Weight : 0;
        var heavier = goal > now;
        goal = heavier ? MathF.Min(goal, most - SagSlack) : MathF.Max(goal, least + SagSlack);
        if (heavier ? goal <= now : goal >= now)
            return Settings;
        var near = today;
        var far = heavier ? Path.High : Path.Low;
        for (var i = 0; i < 30; i++)
        {
            var middle = (near + far) / 2;
            var sag = SagOf(Sagged(middle));
            if (heavier ? sag < goal : sag > goal)
                near = middle;
            else
                far = middle;
        }
        return Sagged(far);
    }

    // ---- Bounce and Wobble ----

    /// <summary>
    /// The settings <paramref name="share"/> of the way to the look's least (-1) or most (1), 0 being today's. More bounce takes the pull to
    /// where the bone swings in time with the steps, Settle to 0 and opens tight limits; less only firms it up. More wobble takes Settle to 0
    /// and softens a firm pull, which stops any swing by itself; less raises Settle.
    /// </summary>
    public PhysicsTipSettings Along(PhysicsLook look, float share)
    {
        if (share == 0 || look == PhysicsLook.Bounce && !Steers)
            return Settings;
        if (look == PhysicsLook.Wobble)
            return share < 0
                ? Settings with { Settle = Settled(MathF.Max(Settings.Settle, MostSettle), -share) }
                : (Steers && SelfPull > WobblePull ? Pulling(Between(SelfPull, WobblePull, share)) : Settings) with { Settle = Settled(MathF.Min(Settings.Settle, 0), share) };
        if (share < 0)
            return Pulling(Between(FirmStart, Firmest, -share));
        return Pulling(Between(SelfPull, InTime, share)) with
        {
            Settle = Settled(MathF.Min(Settings.Settle, 0), share),
            Swing = Settings.Swing < OpenSwing ? Between(MathF.Max(Settings.Swing, 0.01f), OpenSwing, share) : Settings.Swing,
            MaxSpeed = Settings.MaxSpeed < OpenSpeed ? Between(MathF.Max(Settings.MaxSpeed, 0.05f), OpenSpeed, share) : Settings.MaxSpeed,
        };
    }

    /// <summary> The share of its way every chain goes for the mean of their looks to get to <paramref name="goal"/>, or as near as it gets. </summary>
    public static float Share(PhysicsLook look, IReadOnlyList<(int Count, PhysicsOutcome Chain)> chains, float goal)
    {
        var now = Mean(chains, chain => chain.Read(look));
        if (MathF.Abs(goal - now) < (look == PhysicsLook.Bounce ? 5e-3f : 5e-4f))
            return 0;
        var way = goal > now ? 1 : -1;
        var (best, nearest) = (0, now);
        for (var i = 1; i <= WaySteps; i++)
        {
            var step = WaySteps + way * i;
            var there = Mean(chains, chain => chain.Way(look)[step]);
            if ((there - goal) * way >= 0)
            {
                var (near, far) = ((i - 1f) / WaySteps, (float)i / WaySteps);
                for (var tries = 0; tries < 7; tries++)
                {
                    var middle = (near + far) / 2;
                    if ((Mean(chains, chain => chain.Read(look, chain.Along(look, way * middle))) - goal) * way < 0)
                        near = middle;
                    else
                        far = middle;
                }
                return way * far;
            }
            if ((there - nearest) * way > 0)
                (best, nearest) = (i, there);
        }
        return way * (float)best / WaySteps;
    }

    /// <summary> The least and most the mean of the chains' looks gets to, all of them going the same share of their ways. </summary>
    public static (float Least, float Most) Reach(PhysicsLook look, IReadOnlyList<(int Count, PhysicsOutcome Chain)> chains)
    {
        var places = Enumerable.Range(0, WaySteps * 2 + 1).Select(i => Mean(chains, chain => chain.Way(look)[i])).ToArray();
        return (places[..(WaySteps + 1)].Min(), places[WaySteps..].Max());
    }

    private static float Mean(IReadOnlyList<(int Count, PhysicsOutcome Chain)> chains, Func<PhysicsOutcome, float> value)
        => chains.Sum(item => value(item.Chain) * item.Count) / chains.Sum(item => item.Count);

    /// <summary> The look at every place worked out on its way, from the least to the most. </summary>
    private float[] Way(PhysicsLook look)
    {
        if (!ways.TryGetValue(look, out var known))
            ways[look] = known = Enumerable.Range(-WaySteps, WaySteps * 2 + 1).Select(i => i == 0 ? Read(look) : Read(look, Along(look, (float)i / WaySteps))).ToArray();
        return known;
    }

    private float Read(PhysicsLook look, PhysicsTipSettings tried) => look == PhysicsLook.Bounce ? Walked.Bounce(tried) : Lasts(tried);

    /// <summary> Both the pull and Settle take something from a swing at every step. </summary>
    private float Lasts(PhysicsTipSettings tried)
    {
        var kept = MathF.Max(1 - PhysicsTipMotion.Pull(tried, Shape.Loops), 0) * (1 - tried.Settle);
        return kept <= 0 ? 0 : kept >= 1 ? LongestWobble : MathF.Min(2 * MathF.Log(0.1f) / MathF.Log(kept) * PhysicsTipMotion.Step, LongestWobble);
    }

    private static float Between(float from, float to, float share) => share >= 1 ? to : from * MathF.Pow(to / from, share);

    private float Settled(float to, float share)
    {
        var from = MathF.Max(Settings.Settle, 0);
        return share >= 1 || Settings.Settle == to ? to : MathF.Max(Between(from + SettleFloor, to + SettleFloor, share) - SettleFloor, 0);
    }

    /// <summary> The pull at which the bone's own swing keeps time with the steps, so they push it further and further. </summary>
    private float InTime => inTime ??= Enumerable.Range(0, TriedInTime).Select(i => Between(SlowestInTime, FastestInTime, i / (TriedInTime - 1f)))
        .MaxBy(pull => Walked.Bounce(Pulling(pull) with { Settle = TriedSettle, Swing = MathF.Max(Settings.Swing, OpenSwing), MaxSpeed = MathF.Max(Settings.MaxSpeed, OpenSpeed) }));

    /// <summary>
    /// Where less bounce starts: today's pull, or for a part softer than one in time with the steps, the firmer one that bounces as much.
    /// Softer still would bounce less too, but by floating.
    /// </summary>
    private float FirmStart
    {
        get
        {
            if (firmStart is { } known)
                return known;
            var near = InTime;
            if (SelfPull >= near || Firmest <= near)
                return (firmStart = SelfPull).Value;
            var far = Firmest;
            for (var i = 0; i < 10; i++)
            {
                var middle = MathF.Sqrt(near * far);
                if (Walked.Bounce(Pulling(middle)) > Bounce)
                    near = middle;
                else
                    far = middle;
            }
            return (firmStart = far).Value;
        }
    }

    /// <summary> The firmest the chain can pull, at most <see cref="FirmestPull"/>. </summary>
    private float Firmest
    {
        get
        {
            if (firmest is { } known)
                return known;
            var (near, far) = (SelfPull, FirmestPull);
            if (near >= far || !Holds(Settings))
                return (firmest = near).Value;
            if (Holds(Pulling(far)))
                return (firmest = far).Value;
            for (var i = 0; i < 20; i++)
            {
                var middle = MathF.Sqrt(near * far);
                if (Holds(Pulling(middle)))
                    near = middle;
                else
                    far = middle;
            }
            return (firmest = near).Value;
        }
    }

    /// <summary> The settings with the whole pull of a step at <paramref name="pull"/>, spread over the springs and Follow pose as it is. </summary>
    private PhysicsTipSettings Pulling(float pull) => pull == SelfPull ? Settings : Firmer(PerPass(pull) / PerPass(SelfPull));

    private float PerPass(float pull) => 1 - MathF.Pow(1 - pull, 1f / Shape.Loops);

    /// <summary>
    /// Follow pose and every spring pulling <paramref name="factor"/> times as far each pass, and the Weight to go with it, so the tip hangs
    /// where it hangs. A pull counts by what the ones after it in the pass leave of it, so their strengths don't grow by quite the same.
    /// </summary>
    private PhysicsTipSettings Firmer(float factor)
    {
        if (factor == 1)
            return Settings;
        var follow = MathF.Min(Settings.Follow, 1);
        var springs = new float[Settings.Springs.Length];
        var (left, leftNow) = (1 - follow, 1 - follow * factor);
        for (var k = springs.Length - 1; k >= 0; k--)
        {
            var strength = MathF.Min(Settings.Springs[k], 1);
            springs[k] = leftNow > 0 ? strength * left * factor / leftNow : 1;
            left *= 1 - strength;
            leftNow *= 1 - springs[k];
        }
        var firmer = Settings with { Follow = follow * factor, Springs = springs };
        var pull = PhysicsTipMotion.Pull(firmer, Shape.Loops);
        return Weighs && pull < 1 ? firmer with { Weight = Settings.Weight * (pull / (1 - pull)) / (SelfPull / (1 - SelfPull)) } : firmer;
    }

    private bool Holds(PhysicsTipSettings tried)
        => tried.Follow <= FirmestSpring && tried.Springs.All(spring => spring <= FirmestSpring) &&
           Shape.Gravity.Length() * tried.Weight * PhysicsTipMotion.Step <= tried.MaxSpeed / 2;
}

/// <summary>
/// A chain of the open file that Simple mode can set: one bone and a tip without a bone of its own. Springs on the tip aimed at a bone the
/// skeleton lacks aren't counted, and stay as they are.
/// </summary>
internal sealed class PhysicsTipChain
{
    private readonly int[] springs;
    private readonly PhysicsFrame mainFrame;
    private readonly Vector3 mainOffset;

    private PhysicsTipChain(int simulator, int chain, string bone, PhysicsTipShape shape, PhysicsTipSettings settings, int[] springs, PhysicsFrame mainFrame,
        Vector3 mainOffset)
    {
        Simulator = simulator;
        Chain = chain;
        Bone = bone;
        Shape = shape;
        Settings = settings;
        this.springs = springs;
        this.mainFrame = mainFrame;
        this.mainOffset = mainOffset;
    }

    public int Simulator { get; }
    public int Chain { get; }
    public string Bone { get; }
    public PhysicsTipShape Shape { get; }
    public PhysicsTipSettings Settings { get; }

    /// <summary> Reads a chain with the skeleton's rest places; null for one Simple mode can't set. </summary>
    public static PhysicsTipChain? Read(PhybFile file, int simulator, int chain, PhysicsSkeleton skeleton, IReadOnlyDictionary<string, PhysicsFrame> rest)
    {
        var area = file.Simulators[simulator];
        var own = area.Chains[chain];
        if (own.Nodes.Count < 2 || !own.Nodes[1].Bone.IsEmpty || own.LastBoneOffset.Length() < 1e-4f || own.Nodes[0].Bone.Text is not { Length: > 0 } bone ||
            !rest.TryGetValue(bone, out var head))
            return null;
        var springs = Enumerable.Range(0, area.Attracts.Count)
            .Where(i => area.Attracts[i].Chain == chain && area.Attracts[i].Node == 1 && rest.ContainsKey(area.Attracts[i].Bone.Text)).ToArray();
        var main = springs.Length == 0 ? -1 : Enumerable.Range(0, springs.Length).MaxBy(i => MathF.Abs(area.Attracts[springs[i]].Stiffness));
        var axis = rest.TryGetValue(skeleton.ParentOf(bone), out var parent) ? parent.Turn(own.Nodes[0].ConeAxisOffset) : Vector3.Zero;
        var shape = new PhysicsTipShape(head.Turn(own.LastBoneOffset), axis.LengthSquared() < 1e-12f ? Vector3.Zero : Vector3.Normalize(axis),
            springs.Select(i => rest[area.Attracts[i].Bone.Text].Place(area.Attracts[i].Offset) - head.Position).ToArray(), main, area.Gravity,
            Math.Max((int)area.ConstraintLoop, 1));
        var tip = own.Nodes[1];
        var settings = new PhysicsTipSettings(tip.GravityScale, own.Dampening, tip.AttractByAnimation, springs.Select(i => area.Attracts[i].Stiffness).ToArray(), 0,
            own.Nodes[0].ConeMaxAngle, own.MaxSpeed);
        // A value that isn't a number would spread to the other side, so such a chain is for Advanced.
        if (!float.IsFinite(settings.Weight + settings.Settle + settings.Follow + settings.Swing + settings.Springs.Sum() + settings.MaxSpeed + shape.Gravity.LengthSquared() +
                            shape.Rest.LengthSquared() + shape.Axis.LengthSquared() + shape.Targets.Sum(target => target.LengthSquared())))
            return null;
        var spring = main < 0 ? null : area.Attracts[springs[main]];
        return new PhysicsTipChain(simulator, chain, bone, shape, settings, springs, spring is null ? default : rest[spring.Bone.Text], spring?.Offset ?? default);
    }

    /// <summary> Puts settings worked out from this chain into the file it was read from. Its own put back exactly what it read. </summary>
    public void Write(PhybFile file, PhysicsTipSettings settings)
    {
        WriteOwn(file, settings);
        var area = file.Simulators[Simulator];
        for (var i = 0; i < springs.Length; i++)
            area.Attracts[springs[i]].Stiffness = settings.Springs[i];
        if (Shape.Main >= 0)
            area.Attracts[springs[Shape.Main]].Offset = settings.Lift == 0
                ? mainOffset
                : mainOffset + mainFrame.ToLocal(mainFrame.Position + Vector3.UnitY * settings.Lift);
    }

    /// <summary> The settings without the springs. </summary>
    private void WriteOwn(PhybFile file, PhysicsTipSettings settings)
    {
        var own = file.Simulators[Simulator].Chains[Chain];
        own.Dampening = settings.Settle;
        own.MaxSpeed = settings.MaxSpeed;
        own.Nodes[0].ConeMaxAngle = settings.Swing;
        own.Nodes[1].GravityScale = settings.Weight;
        own.Nodes[1].AttractByAnimation = settings.Follow;
    }

    /// <summary> Whether <see cref="Write"/>'s settings, and every spring on the tip, are those of <paramref name="was"/> in another file. </summary>
    public bool SameAs(PhybFile file, PhybFile other, PhysicsTipChain was)
        => Settings.Same(was.Settings) && OnTip(file).Select(Spring).SequenceEqual(was.OnTip(other).Select(Spring));

    /// <summary>
    /// Takes those settings and springs over from <paramref name="was"/> in another file. This can move the area's other springs up or down
    /// the list, so chains read before it can't be written after it, only restored.
    /// </summary>
    public void Restore(PhybFile file, PhybFile other, PhysicsTipChain was)
    {
        WriteOwn(file, was.Settings);
        var now = OnTip(file).ToList();
        var before = was.OnTip(other).Select(spring => spring.Clone()).ToList();
        foreach (var spring in before)
            spring.Chain = (short)Chain;
        var attracts = file.Simulators[Simulator].Attracts;
        if (now.Count == before.Count)
            for (var i = 0; i < now.Count; i++)
                attracts[attracts.IndexOf(now[i])] = before[i];
        else
        {
            attracts.RemoveAll(now.Contains);
            attracts.AddRange(before);
        }
    }

    private IEnumerable<PhybAttract> OnTip(PhybFile file) => file.Simulators[Simulator].Attracts.Where(spring => spring.Chain == Chain && spring.Node == 1);

    private static (string, Vector3, float) Spring(PhybAttract spring) => (spring.Bone.Text, spring.Offset, spring.Stiffness);

    /// <summary> Whether this is the other side's chain with the same settings, so what is worked out for one goes for both. </summary>
    public bool Mirrors(PhysicsTipChain other)
    {
        return PhysicsAreas.Mirror(Bone) == other.Bone && Settings.Same(other.Settings) && Shape.Main == other.Shape.Main && Shape.Loops == other.Shape.Loops &&
               Near(Shape.Gravity, other.Shape.Gravity) && Near(Shape.Rest, other.Shape.Rest) &&
               Near(Shape.Axis, other.Shape.Axis) && Shape.Targets.Zip(other.Shape.Targets).All(pair => Near(pair.First, pair.Second));

        static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a with { X = -a.X }, b) < 1e-3f;
    }
}
