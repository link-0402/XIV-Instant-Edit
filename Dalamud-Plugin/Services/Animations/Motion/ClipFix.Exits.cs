using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

// Which way out a palm takes at each sample of a contact, chosen over the whole contact.
internal static partial class ClipFix
{
    /// <summary>The palms against each other, after each side's palm (0 and 1) against the body, the other arm and the partner.</summary>
    private const int Pair = 2;

    // A step of a corrected hand is its own up to this many times the clip's, and a jump past this many metres more: the smoothing takes that
    // much. A palm left in less than Taken is out after testing again.
    private const float Stride = 1.5f, Free = .015f, Taken = .005f;

    // What a choice costs, against a metre the hand is moved: a metre the palm is left in, up to Most, a metre of its way that runs inside a
    // body, a metre of step past the clip's own, and a square metre of jump (1 / Soft), so a way across is taken over several samples rather
    // than in one. Most keeps a hand with no room where it is, partly in: a way through a trunk costs more than that saves.
    private const float Deep = 12f, Most = .04f, Inside = 6f, Turning = 5f, Soft = .005f;

    // How much more a metre costs that takes the hand on along its forearm rather than back: an arm goes in the way it points, and drawn back it
    // comes out where it went in, while on through the body the forearm follows. Straight across costs half of it.
    private const float Onward = .5f;

    // A push this long turns a followed way halfway to its own; a longer one, from deeper in, less by its square: the surface nearest a deep
    // point says little about where it came in.
    private const float Sure = .01f;

    // The most ways followed at one sample (two nearer each other than a jump are one), and the places weighed on the way across from a
    // sample's own exit to one of them.
    private const int Followed = 4, Across = 4;

    /// <summary>
    /// A way out at one sample: the push in model space, the way it is held to (zero for a sample's own, or for none), the bone and
    /// surface it leaves, how deep it leaves the palm, the metres of it inside a body, what it costs alone, and whether it is on the way across
    /// from one side to another, left in.
    /// </summary>
    private readonly record struct Exit(Vector3 Push, Vector3 Way, int Bone, int Into, float Left, float Within, float Cost, bool Crossing)
    {
        public bool Own => Way == Vector3.Zero && !Crossing;
    }

    /// <summary>
    /// What each sample's own solve gave: per side its push and swing; per contact the part that came from it, the bone it was in, which
    /// surface that is of (<see cref="Work.Into"/>), how deep it is left and the metres of its way inside a body.
    /// </summary>
    private sealed record Alone(Vector3[][] Push, float[][] Swing, Vector3[][] Given, int[][] Bone, int[][] Into, float[][] Left, float[][] Within);

    // A way followed from sample to sample: in its bone's frame, the surface it leaves, how far the last exit was, how deep that left the palm
    // (below 0 before the first look), the metres of it inside, and what it cost so far more than the samples' own, their jumps included.
    private readonly record struct Trail(Vector3 Way, int Bone, int Into, float Far, float Left, float Within, float Debt);

    // Two samples next to each other in a contact: how the hand moves between them with no push, in the frame of the bone touched at the
    // first, each one's turn into that frame, the length that costs nothing, and how many samples apart.
    private readonly record struct Link(Vector3 Between, Quaternion First, Quaternion Second, float Free, int Apart)
    {
        private float Over(Vector3 first, Vector3 second) =>
            MathF.Max(0, (Between + Vector3.Transform(second, Second) - Vector3.Transform(first, First)).Length() - Free);

        public float Jump(Vector3 first, Vector3 second) => MathF.Max(0, Over(first, second) / Apart - ClipFix.Free) is var jump ? Apart * jump * jump / Soft : 0;

        public float Cost(Vector3 first, Vector3 second) => Jump(first, second) + Turning * Over(first, second);
    }

    /// <summary>
    /// Per contact kind, the way out taken at each sample of the contacts that had to be weighed, which <paramref name="alone"/> then has in
    /// its pushes; null for a kind with none. A contact no step of which jumps keeps its own exits, untouched. Over any other the cheapest
    /// sequence is taken of each sample's own exit, the exits followed from both sides of every jump (and the way the palm came in by, when it is
    /// in at once), and, where that still jumps, places on the way across. An exit costs how far it moves the hand, how much of that way runs
    /// inside a body, the one it leaves too, and how deep it leaves the palm; the pair's, what it does to
    /// either palm in the bodies. A step between two costs what it is longer than the clip's own (<see cref="Link"/>), in the frame of the bone touched.
    /// </summary>
    private static Exit?[]?[] Choose(Work work, Alone alone, float[] weights, int period, Func<int, int, int> step, Func<int, int, MotionTransform> frame, CancellationToken token)
    {
        var chosen = new Exit?[]?[3];
        // Twice: what one contact takes moves the hand the others are weighed with. The second time goes on from the first one's choice.
        foreach (var kind in (ReadOnlySpan<int>)[Pair, 0, 1, Pair, 0, 1])
        {
            var contact = kind;
            var given = alone.Given[contact];
            foreach (var (run, closed) in Contacts(given, period, step))
            {
                token.ThrowIfCancellationRequested();
                // What moves this contact's hand (the pair: the left from the right) at a sample besides the contact's own push.
                Vector3 Rest(int p) => (contact == Pair ? alone.Push[0][p] - alone.Push[1][p] : alone.Push[contact][p]) - given[p];
                Link Join(int p, int q, int apart, int bone)
                {
                    var (a, b) = (frame(p, bone), frame(q, bone));
                    var (first, second) = (Quaternion.Inverse(a.Rotation), Quaternion.Inverse(b.Rotation));
                    Vector3 Place(int at, MotionTransform on) => frame(at, work.Hand(contact)).Position - (contact == Pair ? frame(at, work.Hand(1)).Position : on.Position);
                    var clip = Vector3.Transform(Place(q, b), second) - Vector3.Transform(Place(p, a), first);
                    return new Link(clip + Vector3.Transform(Rest(q), second) - Vector3.Transform(Rest(p), first), first, second, Stride * clip.Length(), apart);
                }

                // The sample with the other arm where its own correction puts it: this palm comes out of it there.
                (Vector3[] Pushes, float[] Swings) Theirs(int p) => ([contact == 1 ? alone.Push[0][p] : Vector3.Zero, contact == 0 ? alone.Push[1][p] : Vector3.Zero],
                    [contact == 1 ? alone.Swing[0][p] : 0, contact == 0 ? alone.Swing[1][p] : 0]);
                // The sample standing so, -1 for another.
                var stands = -1;
                void Stand(int p)
                {
                    if (stands == p)
                        return;
                    var (pushes, swings) = Theirs(p);
                    work.Stand(p, pushes, swings);
                    stands = p;
                }
                static bool Known(List<Exit> exits, Vector3 push)
                {
                    foreach (var exit in exits)
                        if (Vector3.Distance(exit.Push, push) < Free)
                            return true;
                    return false;
                }

                var count = run.Length;
                var links = new Link[closed ? count : count - 1];
                var jumps = new bool[links.Length];
                for (var k = 0; k < links.Length; k++)
                {
                    var (p, q) = (run[k], run[(k + 1) % count]);
                    links[k] = Join(p, q, ((q - p) % period + period) % period, alone.Bone[contact][p]);
                    jumps[k] = links[k].Jump(given[p], given[q]) > 0;
                }
                // In and out of the contact, from and to a hand that isn't pushed.
                Link? Beside(int k, int by) => !closed && step(run[k], by) is var q && q >= 0 && weights[q] > 0 ? Join(run[k], q, 1, alone.Bone[contact][run[k]]) : null;
                var (into, outOf) = (Beside(0, -1), Beside(count - 1, 1));
                var (entry, leave) = (into?.Jump(given[run[0]], Vector3.Zero) > 0, outOf?.Jump(given[run[^1]], Vector3.Zero) > 0);
                if (!entry && !leave && !jumps.Contains(true))
                    continue;

                // Per sample its own exit first; the rest only where a way is followed.
                var exits = new List<Exit>?[count];
                // What the pair's push does to each palm in the bodies: without it the cheapest one cancels their own ways out.
                float Both(int p, Vector3 push)
                {
                    Stand(p);
                    var cost = 0f;
                    for (var side = 0; side < 2; side++)
                    {
                        var to = alone.Push[side][p] + (push - given[p]) * (side == 0 ? .5f : -.5f);
                        cost += Inside * work.MetresIn(side, to, arm: false) + Deep * Math.Clamp(work.InBodies(side, to) - Taken, 0, Most);
                    }
                    return cost;
                }
                float Cost(int p, Vector3 push, float left, float within)
                {
                    var gone = Rest(p) + push;
                    var far = gone.Length();
                    // The pair's hands go half of it each, apart.
                    return (contact == Pair ? far / 2 : far + Onward / 2 * (far + Vector3.Dot(gone, Vector3.Normalize(frame(p, work.Hand(contact)).Position - frame(p, work.Elbow(contact)).Position))))
                        + Inside * within + Deep * Math.Clamp(left - Taken, 0, Most) + (contact == Pair ? Both(p, push) : 0);
                }
                var plain = new float[count];
                for (var k = 0; k < count; k++)
                    plain[k] = Cost(run[k], given[run[k]], alone.Left[contact][run[k]], alone.Within[contact][run[k]]);
                Vector3 Turned(int p, int bone, Vector3 way) => Vector3.Transform(way, frame(p, bone).Rotation);
                Vector3 Local(int p, int bone, Vector3 way) => Vector3.Transform(way, Quaternion.Inverse(frame(p, bone).Rotation));

                foreach (var by in (ReadOnlySpan<int>)[1, -1])
                {
                    var trails = new List<Trail>();
                    for (var i = 0; i < (closed ? 2 * count : count); i++)
                    {
                        var k = by > 0 ? i % count : count - 1 - i % count;
                        var before = closed ? (k - by + count) % count : k - by;
                        var p = run[k];
                        // What the samples' own pay from the one before to here.
                        var saved = before >= 0 && before < count ? links[by > 0 ? before : k].Cost(given[run[by > 0 ? before : k]], given[run[by > 0 ? k : before]])
                            : (by > 0 ? into : outOf)?.Cost(given[p], Vector3.Zero) ?? 0;
                        if (i < count && (before >= 0 && before < count ? jumps[by > 0 ? before : k] : by > 0 ? entry : leave))
                        {
                            if (before >= 0 && before < count)
                            {
                                var (from, bone) = (run[before], alone.Bone[contact][run[before]]);
                                trails.Add(new Trail(Vector3.Normalize(Local(from, bone, given[from])), bone, alone.Into[contact][from], given[from].Length(), -1, 0, 0));
                            }
                            // In at once: the skin it met on its way from the sample outside.
                            else if ((by > 0 ? into : outOf) is { } link)
                            {
                                stands = -1;
                                if (work.Met(contact, p, Rest(p), Vector3.Transform(link.Between, frame(p, alone.Bone[contact][p]).Rotation)) is { } met)
                                    trails.Add(new Trail(Local(p, met.Bone, met.Way), met.Bone, met.Into, 0, -1, 0, 0));
                            }
                        }
                        if (trails.Count == 0)
                        {
                            if (i >= count)
                                break;
                            continue;
                        }
                        if ((i & 15) == 0)
                            token.ThrowIfCancellationRequested();
                        for (var t = trails.Count - 1; t >= 0; t--)
                        {
                            var trail = trails[t];
                            trails.RemoveAt(t);
                            // Turned toward the sample's own way by how shallow that one is, never toward one that points back.
                            var (way, own) = (Turned(p, trail.Bone, trail.Way), Vector3.Normalize(given[p]));
                            var toward = MathF.Max(0, Vector3.Dot(own, way)) * Sure / MathF.Max(given[p].Length(), Sure);
                            way = Vector3.Normalize(way + toward * toward * own);
                            // Looked for at every second sample, as long in between as it was: solving the sample brings it to the skin.
                            var (far, left, within) = (trail.Far, trail.Left, trail.Within);
                            // Come to one that is known already, its own or one followed here before: that one goes on from here.
                            var here = exits[k] ??= [new Exit(given[p], Vector3.Zero, alone.Bone[contact][p], alone.Into[contact][p], alone.Left[contact][p], alone.Within[contact][p], plain[k], false)];
                            if (Known(here, way * far))
                                continue;
                            if ((k & 1) == 0 || left < 0)
                            {
                                Stand(p);
                                if (work.Out(contact, trail.Into, Rest(p), way, far) is not var (found, leaves) || Known(here, way * found))
                                    continue;
                                (far, left, within) = (found, leaves, work.MetresIn(contact, Rest(p) + way * found));
                            }
                            var cost = Cost(p, way * far, left, within);
                            // Dearer by now than the samples' own with their jumps: left here, and taken up again from the next jump.
                            var debt = trail.Debt + cost - plain[k] - saved;
                            if (debt > 0)
                                continue;
                            // With no room left it takes the dearest one's place, or goes no farther.
                            var dearest = 1;
                            for (var o = 2; o < here.Count; o++)
                                dearest = here[o].Cost > here[dearest].Cost ? o : dearest;
                            var full = here.Count > Followed;
                            if (full && here[dearest].Cost <= cost)
                                continue;
                            if (full)
                                here.RemoveAt(dearest);
                            here.Add(new Exit(way * far, way, trail.Bone, trail.Into, left, within, cost, false));
                            trails.Insert(t, new Trail(Local(p, trail.Bone, way), trail.Bone, trail.Into, far, left, within, debt));
                        }
                    }
                }

                var taken = Cheapest(run, given, exits, plain, links, into, outOf, closed);
                Vector3 Goes(int k) => taken[k] == 0 ? given[run[k]] : exits[k]![taken[k]].Push;
                // Still a jump: near it, places on the way across too, each as deep as it lies in anything, at least as far as from the nearer end.
                var near = new bool[count];
                void Near(int k)
                {
                    for (var d = -2 * Ease; d <= 2 * Ease; d++)
                        if (closed || k + d >= 0 && k + d < count)
                            near[((k + d) % count + count) % count] = true;
                }
                for (var k = 0; k < links.Length; k++)
                    if (links[k].Jump(Goes(k), Goes((k + 1) % count)) > 0)
                        Near(k);
                if (into?.Jump(Goes(0), Vector3.Zero) > 0)
                    Near(0);
                if (outOf?.Jump(Goes(count - 1), Vector3.Zero) > 0)
                    Near(count - 1);
                if (near.Contains(true))
                {
                    for (var k = 0; k < count; k++)
                    {
                        if (!near[k] || exits[k] is not { Count: > 1 } here || here.All(exit => Vector3.Distance(here[0].Push, exit.Push) <= 4 * Sure))
                            continue;
                        if ((k & 15) == 0)
                            token.ThrowIfCancellationRequested();
                        var p = run[k];
                        Stand(p);
                        for (var (e, last) = (1, here.Count); e < last; e++)
                            if (Vector3.Distance(here[0].Push, here[e].Push) is var apart && apart > 4 * Sure)
                                for (var part = 1; part <= Across; part++)
                                {
                                    var share = part / (Across + 1f);
                                    var place = Vector3.Lerp(here[0].Push, here[e].Push, share);
                                    var left = MathF.Max(work.DepthAt(contact, Rest(p) + place), apart * MathF.Min(share, 1 - share));
                                    var within = work.MetresIn(contact, Rest(p) + place);
                                    here.Add(new Exit(place, Vector3.Zero, here[e].Bone, here[e].Into, left, within, Cost(p, place, left, within), true));
                                }
                    }
                    taken = Cheapest(run, given, exits, plain, links, into, outOf, closed);
                }
                for (var k = 0; k < count; k++)
                {
                    var p = run[k];
                    var here = chosen[contact] ??= new Exit?[weights.Length];
                    if (taken[k] == 0)
                    {
                        here[p] ??= new Exit(given[p], Vector3.Zero, -1, -1, 0, 0, plain[k], false);
                        continue;
                    }
                    var exit = exits[k]![taken[k]];
                    here[p] = exit;
                    (alone.Bone[contact][p], alone.Into[contact][p], alone.Left[contact][p], alone.Within[contact][p]) = (exit.Bone, exit.Into, exit.Left, exit.Within);
                    if (contact == Pair)
                    {
                        alone.Push[0][p] += (exit.Push - given[p]) / 2;
                        alone.Push[1][p] -= (exit.Push - given[p]) / 2;
                    }
                    else
                        alone.Push[contact][p] += exit.Push - given[p];
                    given[p] = exit.Push;
                }
            }
        }
        return chosen;
    }

    /// <summary>
    /// The samples of each contact in order: those with a push, two groups at most two eases apart taken as one, as the correction bridges
    /// them; and whether it goes all round a loop.
    /// </summary>
    private static List<(int[] Run, bool Closed)> Contacts(Vector3[] given, int period, Func<int, int, int> step)
    {
        var contacts = new List<(int[], bool)>();
        int[] From(int start)
        {
            var run = new List<int> { start };
            for (var (q, gap) = (step(start, 1), 0); q >= 0 && q != start && gap <= 2 * Ease; q = step(q, 1))
                if (given[q] != Vector3.Zero)
                {
                    run.Add(q);
                    gap = 0;
                }
                else
                    gap++;
            return [.. run];
        }
        var first = -1;
        for (var p = 0; p < period; p++)
        {
            if (given[p] == Vector3.Zero)
                continue;
            first = first < 0 ? p : first;
            var (q, clear) = (step(p, -1), 0);
            for (; q >= 0 && clear <= 2 * Ease && given[q] == Vector3.Zero; q = step(q, -1))
                clear++;
            if (q < 0 || clear > 2 * Ease)
                contacts.Add((From(p), false));
        }
        if (contacts.Count == 0 && first >= 0)
            contacts.Add((From(first), true));
        return contacts;
    }

    /// <summary>The cheapest sequence of exits through a contact, as each sample's place in its list; round a loop, closed.</summary>
    private static int[] Cheapest(int[] run, Vector3[] given, List<Exit>?[] exits, float[] plain, Link[] links, Link? into, Link? outOf, bool closed)
    {
        var count = run.Length;
        int Choices(int k) => exits[k]?.Count ?? 1;
        Exit At(int k, int e) => exits[k] is { } here ? here[e] : new Exit(given[run[k]], Vector3.Zero, -1, -1, 0, 0, plain[k], false);
        // Round a loop, from the sample with the fewest choices, each tried as the start and the end.
        var cut = closed ? Enumerable.Range(0, count).MinBy(Choices) : 0;
        var from = new int[count][];
        for (var i = 0; i < count; i++)
            from[i] = new int[Choices((cut + i) % count)];
        var (best, taken) = (float.PositiveInfinity, new int[count]);
        for (var start = 0; start < (closed ? Choices(cut) : 1); start++)
        {
            var costs = new float[Choices(cut)];
            for (var e = 0; e < costs.Length; e++)
                costs[e] = closed && e != start ? float.PositiveInfinity : At(cut, e).Cost + (into?.Cost(At(cut, e).Push, Vector3.Zero) ?? 0);
            var last = new int[Choices(cut)];
            void On(int i, int k, Link link)
            {
                var next = new float[Choices(k)];
                for (var e = 0; e < next.Length; e++)
                {
                    var (exit, cheapest, prior) = (At(k, e), float.PositiveInfinity, 0);
                    for (var b = 0; b < costs.Length; b++)
                        if (costs[b] < cheapest && costs[b] + link.Cost(At((k - 1 + count) % count, b).Push, exit.Push) is var cost && cost < cheapest)
                            (cheapest, prior) = (cost, b);
                    next[e] = cheapest + exit.Cost;
                    if (i < count)
                        from[i][e] = prior;
                    else if (e == start)
                        next[e] -= exit.Cost;
                    if (i == count)
                        last[e] = prior;
                }
                costs = next;
            }
            for (var i = 1; i < count; i++)
                On(i, (cut + i) % count, links[(cut + i - 1) % count]);
            int end;
            float total;
            if (closed && count > 1)
            {
                On(count, cut, links[(cut + count - 1) % count]);
                (end, total) = (last[start], costs[start]);
            }
            else
            {
                for (var e = 0; e < costs.Length; e++)
                    costs[e] += outOf?.Cost(At(count - 1, e).Push, Vector3.Zero) ?? 0;
                end = Array.IndexOf(costs, costs.Min());
                total = costs[end];
            }
            if (total >= best)
                continue;
            best = total;
            for (var i = count - 1; i >= 0; i--)
            {
                taken[(cut + i) % count] = end;
                end = from[i][end];
            }
        }
        return taken;
    }

    private sealed partial class Work
    {
        /// <summary>
        /// Per contact (each side's palm, then the pair, as the left palm goes), the way in model space it comes out by where it was chosen for
        /// it, zero for the nearest surface's.
        /// </summary>
        public readonly Vector3[] Hold = new Vector3[3];

        /// <summary>Per contact, the surface it leaves by that way (<see cref="Into"/>); what else the palm meets pushes it as ever.</summary>
        public readonly int[] Leaving = new int[3];

        /// <summary>Per contact, whether the palm goes across what it is in, from one side to another, and isn't pushed out.</summary>
        public readonly bool[] Through = new bool[3];

        /// <summary>
        /// Per contact, whether its way out was chosen with its neighbours': testing again then takes the palm at most <see cref="Room"/> from
        /// where it was chosen to go, and what is left is left. Between two surfaces it would go from one to the other and end anywhere.
        /// </summary>
        public readonly bool[] Kept = new bool[3];

        /// <summary>Per contact kept, how far from there <see cref="Settle"/> starts.</summary>
        public readonly Vector3[] Off = new Vector3[3];

        // The farthest testing takes a kept palm from its place, in metres.
        private const float Room = .03f;

        /// <summary>Whether a palm held clear of its surface is brought back to it along its way.</summary>
        public bool Closing { get; set; }

        /// <summary>
        /// Per contact, how the last <see cref="Settle"/> pushed it (the pair: the left palm from the right one), the bone it first found it in and
        /// which surface: 0 the body, 1 the other arm, 2 the partner.
        /// </summary>
        public readonly Vector3[] Given = new Vector3[3];

        public readonly int[] From = [-1, -1, -1], Into = new int[3];

        // The most steps a way out is followed for, the least one and the farthest exit, in metres, and how far on from a clear place the next skin
        // is looked for.
        private const int Strides = 24;
        private const float Least = .001f, Farthest = .4f, Ahead = .06f;

        // Ways out of a body are looked for with every eighth point of a palm, out of an arm or a palm, small as they are, with all; solving a
        // sample along the one chosen tests them all.
        private const int Looked = 8;

        public int Hand(int contact) => chains[contact == Pair ? 0 : contact].End;

        public int Elbow(int side) => chains[side].Mid;

        /// <summary>
        /// The deepest point of a contact's palm, moved by <paramref name="by"/>, past its line in what it is kept out of, the bone touched and the
        /// surface (<see cref="Into"/>); null when it is clear. The pair: the left palm's in the right one, or the right one's in the left, its way
        /// turned to the left palm's.
        /// </summary>
        private (ClipHit Hit, int Bone, int Into)? DeepestIn(int contact, Vector3 by, int every = 1)
        {
            if (contact == Pair)
                return Against(Pair, 0, by, 0, every) is { } apart ? (apart.Hit, apart.Bone, 0) : null;
            (ClipHit Hit, int Bone, int Into)? deepest = null;
            for (var into = 0; into < 3; into++)
                if (Against(contact, into, by, 0, every) is { } hit && (deepest is not { } was || hit.Hit.Depth > was.Hit.Depth))
                    deepest = (hit.Hit, hit.Bone, into);
            return deepest;
        }

        /// <summary>The same against one surface, or up to <paramref name="past"/> short of its line.</summary>
        private (ClipHit Hit, int Bone)? Against(int contact, int into, Vector3 by, float past = 0, int every = 1)
        {
            if (contact == Pair)
            {
                var leftIn = DeepestHit(at[(int)ClipPart.PalmL], by, PalmOf(1), Slack - past);
                var rightIn = DeepestHit(at[(int)ClipPart.PalmR], -by, PalmOf(0), Slack - past);
                return leftIn is { } l && (rightIn is not { } r || l.Depth >= r.Depth) ? (l, chains[1].End)
                    : rightIn is { } right ? (right with { Normal = -right.Normal }, chains[0].End) : null;
            }
            if (!(into == 0 ? nearBody : into == 1 ? nearArm : nearThem)[contact])
                return null;
            var surface = into == 0 ? body : into == 1 ? Arm(contact) : partner;
            return DeepestHit(at[(int)Palm(contact)], by, surface, Slack - gap - past, into == 1 ? 1 : every) is not { } hit ? null
                : (hit, into == 0 ? rig.Owner(ClipPart.Body, hit.Nearest) : into == 1 ? ArmOwner(contact, hit.Nearest) : TheirOwner(hit.Nearest));
        }

        /// <summary>
        /// The move that takes a contact's palm out from its deepest point <paramref name="hit"/>: along the surface's normal there, or along
        /// the way it is held to (<see cref="Hold"/>) where the normal points to another side.
        /// </summary>
        private Vector3 Way(int contact, ClipHit hit, int into)
        {
            var need = hit.Depth + (contact == Pair ? 0 : gap);
            var facing = Vector3.Dot(hit.Normal, Hold[contact]);
            return Hold[contact] == Vector3.Zero || into != Leaving[contact] || facing > Facing ? hit.Normal * need : Hold[contact] * need;
        }

        /// <summary>A contact's move, shortened where it would take a kept palm (<see cref="Kept"/>) past its <see cref="Room"/>.</summary>
        private Vector3 Within(int contact, Vector3 move)
        {
            var gone = Off[contact] + Given[contact];
            if (!Kept[contact] || (gone + move).Length() is var far && far <= Room)
                return move;
            var bounded = (gone + move) * (Room / far) - gone;
            return bounded.Length() < Least ? Vector3.Zero : bounded;
        }

        // How far a way must lean out of a surface for its plane to say how long the way out is.
        private const float Facing = .3f;

        /// <summary>
        /// How far a held contact's palm, clear now, goes back along its way before it touches, at most twice <see cref="Sure"/>: the skin near the
        /// wrist goes with the arm too, so the palm brought out isn't quite the one the way out was measured on.
        /// </summary>
        private float Back(int contact)
        {
            if (!Closing || Hold[contact] == Vector3.Zero)
                return 0;
            var nearest = 2 * Sure;
            for (var into = 0; into < (contact == Pair ? 1 : 3); into++)
                if (Against(contact, into, Vector3.Zero, 2 * Sure) is { } hit)
                    nearest = MathF.Min(nearest, -hit.Hit.Depth - (contact == Pair ? 0 : gap));
            return nearest;
        }

        /// <summary>Loads a sample and poses it with these corrections.</summary>
        public void Stand(int sample, ReadOnlySpan<Vector3> push, ReadOnlySpan<float> swing)
        {
            Load(sample);
            Pose(push, swing);
        }

        /// <summary>How deep a contact's palm lies in anything, moved by <paramref name="by"/> at the sample loaded, 0 when clear.</summary>
        public float DepthAt(int contact, Vector3 by) => MathF.Max(0, DeepestIn(contact, by, Looked)?.Hit.Depth ?? 0);

        /// <summary>The same of a side's palm in the body and the partner, the other arm left out.</summary>
        public float InBodies(int side, Vector3 by) =>
            MathF.Max(0, MathF.Max(Against(side, 0, by, 0, Looked)?.Hit.Depth ?? 0, Against(side, 2, by, 0, Looked)?.Hit.Depth ?? 0));

        // How far apart a way is looked at for what it runs through: a palm is thicker.
        private const float Pace = .015f;

        // How often the way is halved for the place least deep between two bodies.
        private const int Halved = 5;

        /// <summary>
        /// The metres a side's palm runs inside the bodies, each counted, on the straight way from its place in the clip to
        /// <paramref name="to"/> from there, read at its middle, with <paramref name="moved"/> how far the pose standing has it moved already. Where
        /// a surface can't tell, or none of it is near, as deep in a trunk, it is as it was a step before. The pair: none. Without
        /// <paramref name="arm"/> the other arm doesn't count.
        /// </summary>
        public float MetresIn(int contact, Vector3 to, Vector3 moved = default, bool arm = true)
        {
            var points = contact == Pair ? [] : at[(int)Palm(contact)];
            if (points.Length == 0)
                return 0;
            var middle = Vector3.Zero;
            foreach (var point in points)
                middle += point;
            middle = middle / points.Length - moved;
            var steps = (int)MathF.Ceiling(to.Length() / Pace);
            var runs = 0;
            for (var into = 0; into < 3; into++)
            {
                if (!(into == 0 ? nearBody : into == 1 ? nearArm : nearThem)[contact] || into == 1 && !arm)
                    continue;
                var surface = into == 0 ? body : into == 1 ? Arm(contact) : partner;
                bool? inside = null;
                for (var i = 0; i < steps; i++)
                {
                    var hit = surface.Probe(middle + to * ((i + .5f) / steps));
                    if (hit is { Contact: not ClipContact.Unsure, Nearest: >= 0 })
                    {
                        var now = hit.Contact == ClipContact.Inside;
                        runs += inside == null && now ? i : 0;
                        inside = now;
                    }
                    runs += inside == true ? 1 : 0;
                }
            }
            return steps == 0 ? 0 : runs * to.Length() / steps;
        }

        /// <summary>
        /// How far along <paramref name="way"/> a contact's palm, moved by <paramref name="from"/> already, is out of the surface
        /// <paramref name="into"/> on the sample standing (<see cref="Stand"/>), looked for first at <paramref name="likely"/> (0 for not known), and how deep that
        /// leaves it in another; where it would, the place on the way there it is least deep in either. Null when it isn't in that surface or no
        /// such place is found.
        /// </summary>
        public (float Far, float Left)? Out(int contact, int into, Vector3 from, Vector3 way, float likely)
        {
            var margin = contact == Pair ? 0 : gap;
            ClipHit? In(float at, float past = 0) => Against(contact, into, from + way * at, past, Looked)?.Hit;
            bool Leaves(ClipHit hit) => Vector3.Dot(hit.Normal, way) > 0;
            // Followed from a neighbour the skin is close to where it was: one look says how far.
            var (far, clear) = (0f, false);
            if (likely > 0 && In(likely, 2 * Sure) is { } there && Leaves(there))
            {
                var need = there.Depth + margin;
                (far, clear) = (MathF.Max(0, likely + need), MathF.Abs(need) <= Sure);
            }
            else if (In(0) is null)
                return null;
            // A ball as deep as the point has no skin in it, so a step that long never passes the way out; near the skin the surface's plane takes
            // the rest.
            for (var i = 0; i < Strides && !clear && far < Farthest; i++)
            {
                if (In(far) is { } hit)
                {
                    var (need, facing) = (hit.Depth + margin, Vector3.Dot(hit.Normal, way));
                    far += MathF.Max(Least, facing > Facing ? MathF.Min(need / facing, MathF.Max(need, Sure)) : need);
                    continue;
                }
                // Clear: out, with the skin behind, or between two sides too far or too unlike to tell.
                if (In(far, Ahead) is { } behind && Leaves(behind))
                {
                    far = MathF.Max(0, far + MathF.Min(0, behind.Depth + margin));
                    clear = true;
                    continue;
                }
                var on = far + Ahead / 3;
                while (on <= far + Ahead && In(on) is null)
                    on += Ahead / 3;
                if (on > far + Ahead)
                    clear = true;
                else
                    far = on;
            }
            if (!clear)
                return null;
            if (contact == Pair)
                return (far, 0);
            float Other(float at)
            {
                var deep = 0f;
                for (var other = 0; other < 3; other++)
                    if (other != into && Against(contact, other, from + way * at, 0, Looked) is { } hit)
                        deep = MathF.Max(deep, hit.Hit.Depth);
                return deep;
            }
            var left = Other(far);
            if (left <= Taken)
                return (far, left);
            // Out of one into another: the place on the way where the palm is least deep in either.
            var (nearer, farther) = (0f, far);
            for (var i = 0; i < Halved; i++)
            {
                var half = (nearer + farther) / 2;
                var (still, other) = (In(half)?.Depth ?? 0, Other(half));
                if (still > other)
                    nearer = half;
                else
                    farther = half;
                if (MathF.Max(still, other) is var deepest && deepest < left)
                    (far, left) = (half, deepest);
            }
            return (far, left);
        }

        /// <summary>
        /// The way out of the skin a contact's palm, moved by <paramref name="from"/> already, first meets at sample <paramref name="sample"/> on its
        /// way from <paramref name="aside"/> of its place there to it, and back the way it came as much, with the bone and surface; null when it
        /// touches from the start or never.
        /// </summary>
        public (Vector3 Way, int Bone, int Into)? Met(int contact, int sample, Vector3 from, Vector3 aside)
        {
            Stand(sample, [Vector3.Zero, Vector3.Zero], [0, 0]);
            var steps = Math.Clamp((int)MathF.Ceiling(aside.Length() / Sure), 1, 40);
            for (var i = 0; i <= steps; i++)
                if (DeepestIn(contact, from + aside * (1 - (float)i / steps), Looked) is var (hit, bone, into))
                    return i == 0 ? null : (Vector3.Normalize(hit.Normal + Vector3.Normalize(aside)), bone, into);
            return null;
        }

        /// <summary>A side's palm as a surface, built on first use after each pose.</summary>
        private Obstacle PalmOf(int side)
        {
            if (!palmsBuilt[side])
            {
                palms[side].Build(at[(int)Palm(side)], normals[(int)Palm(side)]);
                Unusable |= palms[side].TooWide;
                palmsBuilt[side] = true;
            }
            return palms[side];
        }
    }
}
