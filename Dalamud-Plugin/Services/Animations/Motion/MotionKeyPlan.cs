using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>What the user did to a motion key. Saved as numbers: new values only at the end.</summary>
internal enum MotionKeyChange : byte
{
    Moved,
    Added,
    Deleted,
    /// <summary>
    /// A found key with a value, held at its frame through a cut or a retime so its value stays on it (not the user's move): resolved as
    /// <see cref="Moved"/>, but edits treat the key as found, and it goes once the key moves with the key poses or loses its value.
    /// </summary>
    Pinned,
}

/// <summary>
/// One change to a motion key. <paramref name="Bone"/> null is a key pose. <paramref name="Source"/> is the key's frame
/// in the unedited output motion (fractional for an added key), <paramref name="Frame"/> its frame now (ignored for a delete).
/// </summary>
internal sealed record MotionKeyMove(string? Bone, float Source, int Frame, MotionKeyChange Change);

/// <summary>The Motion keys layer's timing: the marker detail and the user's moved, added and deleted keys.</summary>
internal sealed record MotionKeyTiming(MarkerDetail Detail = MarkerDetail.Normal, ImmutableArray<MotionKeyMove> Moves = default)
{
    public const int MaxMoves = MotionEvaluator.MaxKeys;

    public ImmutableArray<MotionKeyMove> Moves { get; init; } = Moves.IsDefault ? [] : Moves;
}

/// <summary>
/// A bone's key: its frame in the unedited motion, its frame now, whether it is the bone's key at a key pose, and whether it is a
/// marker the search found that stayed a key of its own (not taken in by a user's key nor hidden by a key pose; it may carry a value
/// or the user's move): the key a change at its source matches.
/// </summary>
internal readonly record struct PlannedKey(float Source, int Frame, bool Pose, bool Found = false);

/// <summary>A key pose: its frame in the unedited motion and its frame now.</summary>
internal readonly record struct PlannedPose(float Source, int Frame);

/// <summary>
/// The keys a Motion keys layer plays: the key poses and each bone's keys with where they came from, and the time maps
/// between the timeline and the unedited motion they make.
/// </summary>
internal sealed class MotionKeyPlan
{
    private readonly Dictionary<string, ImmutableArray<PlannedKey>> keys;
    private readonly Dictionary<string, ImmutableArray<(float From, float To)>> smoothed;

    internal MotionKeyPlan(ImmutableArray<PlannedPose> poses, int length, bool loops, string[] bones,
        Dictionary<string, ImmutableArray<PlannedKey>> keys, Dictionary<string, ImmutableArray<(float From, float To)>> smoothed)
    {
        Poses = poses;
        Length = length;
        Loops = loops;
        Bones = bones;
        this.keys = keys;
        this.smoothed = smoothed;
    }

    /// <summary>The key poses in order, the ends included.</summary>
    public ImmutableArray<PlannedPose> Poses { get; }
    public int Length { get; }
    public bool Loops { get; }

    /// <summary>The markers <see cref="MotionKeyPlans.Resolve"/> worked the plan out from, so an edit can work out the plan it leaves; null for a plan made by hand.</summary>
    public MotionMarkerSet? Markers { get; init; }

    /// <summary>Every bone with keys: the moving bones, the bones the user changed and the bones with an edited value.</summary>
    public IReadOnlyCollection<string> Bones { get; }

    /// <summary>A bone's keys in order; empty for an unknown bone.</summary>
    public ImmutableArray<PlannedKey> Of(string bone) => keys.TryGetValue(bone, out var found) ? found : [];

    /// <summary>
    /// The spans of the unedited motion, in its frames, where a deleted key leaves the bone's clean curve: sorted, merged. Each runs
    /// between the kept keys around the deleted one that the user didn't add (nor a value edit between keys), so a key added inside it
    /// leaves it as it was. An added key that took a found key's place (within two frames of it) ends spans as that key did.
    /// </summary>
    public ImmutableArray<(float From, float To)> Smoothed(string bone) => smoothed.TryGetValue(bone, out var found) ? found : [];

    /// <summary>The frame of the unedited motion a bone plays at timeline <paramref name="frame"/>; the frame itself for a bone without keys.</summary>
    public float SourceAt(string bone, float frame) => keys.TryGetValue(bone, out var found) ? SourceAt(found, frame) : frame;

    /// <summary>The frame of the unedited motion a bone with <paramref name="keys"/> (from <see cref="Of"/>) plays at timeline <paramref name="frame"/>.</summary>
    public float SourceAt(ImmutableArray<PlannedKey> keys, float frame) =>
        Math.Clamp((float)MotionKeyPlans.Through(keys, static k => k.Frame, static k => k.Source, frame), 0, Length);

    /// <summary>The frame of the unedited motion the key poses play at timeline <paramref name="frame"/>.</summary>
    public float PoseSourceAt(float frame) => Math.Clamp((float)MotionKeyPlans.Through(Poses, static p => p.Frame, static p => p.Source, frame), 0, Length);

    /// <summary>The timeline frame the key poses put the unedited motion's <paramref name="source"/> at, rounded.</summary>
    public int PoseFrameOf(float source) => Math.Clamp(MotionKeyPlans.Round(MotionKeyPlans.Through(Poses, static p => p.Source, static p => p.Frame, source)), 0, Length);

    /// <summary>Whether a bone plays its motion at other times than the timeline's: a key moved or a span smoothed.</summary>
    public bool Retimes(string bone) => Of(bone).Any(k => k.Frame != k.Source) || !Smoothed(bone).IsEmpty;

    public PlannedPose? PoseAt(int frame)
    {
        foreach (var pose in Poses)
            if (pose.Frame == frame)
                return pose;
        return null;
    }

    public PlannedKey? KeyAt(string bone, int frame)
    {
        foreach (var key in Of(bone))
            if (key.Frame == frame)
                return key;
        return null;
    }
}

/// <summary>Works out a Motion keys layer's keys from the found markers, the user's timing changes and its edited values.</summary>
internal static class MotionKeyPlans
{
    /// <summary>How far, in frames, a found key may be from a change's source and still be the key it changes.</summary>
    private const float Reach = 2;

    /// <summary>Whether a key value changes nothing: no turn, no move, scale one, within float rounding.</summary>
    public static bool IsIdentity(BoneTransform value)
    {
        var (r, p, s) = (value.Rotation, value.Position, value.Scale);
        return MathF.Abs(r.X) <= 1e-6f && MathF.Abs(r.Y) <= 1e-6f && MathF.Abs(r.Z) <= 1e-6f && MathF.Abs(MathF.Abs(r.W) - 1) <= 1e-6f &&
               MathF.Abs(p.X) <= 1e-7f && MathF.Abs(p.Y) <= 1e-7f && MathF.Abs(p.Z) <= 1e-7f &&
               MathF.Abs(s.X - 1) <= 1e-6f && MathF.Abs(s.Y - 1) <= 1e-6f && MathF.Abs(s.Z - 1) <= 1e-6f;
    }

    /// <summary>
    /// The keys the layer plays: the key poses from <paramref name="markers"/> with the user's pose changes, then every
    /// bone's keys (a key at each key pose plus its own markers) with its changes, plus a key wherever
    /// <paramref name="values"/> edits a bone between its keys. Ends never move; keys never change order.
    /// </summary>
    public static MotionKeyPlan Resolve(MotionMarkerSet markers, MotionKeyTiming timing, ImmutableArray<MotionKey> values)
    {
        var length = Math.Max(0, markers.Length);
        values = values.IsDefault ? [] : values;
        var moves = timing.Moves.IsDefault ? [] : timing.Moves;

        // 1. The key poses: the found ones, then the user's changes, kept in order between the fixed ends.
        var poses = new List<Slot> { new(0, 0) { End = true } };
        foreach (var pose in markers.Poses)
            if (pose.Frame > 0 && pose.Frame < length && poses.All(p => p.Frame != pose.Frame))
                poses.Add(new Slot(pose.Frame, pose.Frame) { Found = true });
        if (length > 0)
            poses.Add(new Slot(length, length) { End = true });
        var deletedPoses = new List<float>();
        // The deleted keys' sources that were found keys or key poses: a key that cancels such a delete ends spans as it did.
        var bounding = new HashSet<float>();
        foreach (var move in moves)
        {
            if (move.Bone != null)
                continue;
            var match = Nearest(poses, move.Source);
            if (move.Change != MotionKeyChange.Added && !Inside(move.Source, length))
                continue;
            switch (move.Change)
            {
                case MotionKeyChange.Deleted when match != null:
                    poses.Remove(match);
                    deletedPoses.Add(match.Source);
                    if (!match.Added)
                        bounding.Add(match.Source);
                    break;
                case MotionKeyChange.Moved or MotionKeyChange.Pinned when match != null:
                    (match.Source, match.Frame, match.Edited) = (move.Source, move.Frame, true);
                    break;
                case MotionKeyChange.Moved or MotionKeyChange.Pinned or MotionKeyChange.Added when Inside(move.Source, length):
                    var absorbed = poses.RemoveAll(p => p is { Found: true, Edited: false, End: false } && MathF.Abs(p.Source - move.Source) <= Reach) > 0;
                    poses.Add(new Slot(move.Source, move.Frame) { Edited = true, Added = true, Stands = absorbed });
                    break;
            }
        }
        // A key pose the user added back near a deleted one stands in for the delete.
        Cancel(deletedPoses, bounding, poses.Where(p => p.Added));
        poses = Order(poses, static p => p.End || !p.Edited ? 0 : 1);
        var planned = poses.Select(p => new PlannedPose(p.Source, p.Frame)).ToImmutableArray();

        // 2-3. The bones: each gets a key at every key pose, and a moving bone its markers away from the key poses.
        var bones = new List<string>(markers.Moving);
        var seen = new HashSet<string>(bones, StringComparer.Ordinal);
        foreach (var move in moves)
            if (move.Bone != null && seen.Add(move.Bone))
                bones.Add(move.Bone);
        var edited = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var value in values)
            foreach (var (bone, transform) in value.Bones.OrderBy(b => b.Key, StringComparer.Ordinal))
                if (!IsIdentity(transform))
                {
                    if (seen.Add(bone))
                        bones.Add(bone);
                    if (!edited.TryGetValue(bone, out var frames))
                        edited[bone] = frames = [];
                    frames.Add(value.Frame);
                }

        var poseSources = poses.Select(p => p.Source).Concat(deletedPoses).ToArray();
        // The sources that hide a bone's marker other than the key poses the user added.
        var otherSources = poses.Where(p => !p.Added).Select(p => p.Source).Concat(deletedPoses).ToArray();
        var keys = new Dictionary<string, ImmutableArray<PlannedKey>>(StringComparer.Ordinal);
        var smoothed = new Dictionary<string, ImmutableArray<(float From, float To)>>(StringComparer.Ordinal);
        foreach (var bone in bones)
        {
            // A key pose the user added is an added key of every bone.
            var slots = poses.Select(p => new Slot(p.Source, p.Frame) { Pose = true, End = p.End, Added = p.Added, Stands = p.Stands }).ToList();
            foreach (var marker in markers.Of(bone))
            {
                if (poseSources.All(source => MathF.Abs(source - marker) > Reach))
                    slots.Add(new Slot(marker, marker) { Found = true });
                // A key pose the user added that alone hides this bone's marker stands in for it.
                else if (otherSources.All(source => MathF.Abs(source - marker) > Reach))
                    foreach (var slot in slots)
                        if (slot is { Added: true, Pose: true } && MathF.Abs(slot.Source - marker) <= Reach)
                            slot.Stands = true;
            }
            var removed = new List<float>(deletedPoses);
            var boneBounding = new HashSet<float>(bounding);

            // 4. The bone's own changes.
            foreach (var move in moves)
            {
                if (move.Bone != bone)
                    continue;
                var match = Nearest(slots, move.Source);
                if (move.Change != MotionKeyChange.Added && !Inside(move.Source, length))
                    continue;
                switch (move.Change)
                {
                    case MotionKeyChange.Deleted when match != null:
                        slots.Remove(match);
                        removed.Add(match.Source);
                        if (match.Found || match is { Pose: true, Added: false })
                            boneBounding.Add(match.Source);
                        break;
                    case MotionKeyChange.Moved or MotionKeyChange.Pinned when match != null:
                        (match.Source, match.Frame, match.Edited, match.Pose) = (move.Source, move.Frame, true, false);
                        break;
                    case MotionKeyChange.Moved or MotionKeyChange.Pinned or MotionKeyChange.Added when Inside(move.Source, length):
                        var absorbed = slots.RemoveAll(k => k is { Found: true, Edited: false, Pose: false } && MathF.Abs(k.Source - move.Source) <= Reach) > 0;
                        slots.Add(new Slot(move.Source, move.Frame) { Edited = true, Added = true, Stands = absorbed });
                        break;
                }
            }
            // A key the user added back near a deleted one stands in for the delete, for this bone.
            Cancel(removed, boneBounding, slots.Where(k => k.Added));
            Absorb(slots);
            foreach (var slot in slots)
                if (!slot.Pose && !slot.Edited)
                    slot.Frame = Math.Clamp(Round(Through(planned, static p => p.Source, static p => p.Frame, slot.Source)), 0, length);
            slots = Order(slots, KeyRank);

            // 5. An edited value makes its key the user's; between the bone's keys it keys it there, at the source the keys
            // so far give that frame.
            if (edited.TryGetValue(bone, out var valueFrames))
            {
                var sofar = Planned(slots);
                foreach (var frame in valueFrames)
                {
                    if (frame < 0 || frame > length)
                        continue;
                    if (slots.Find(k => k.Frame == frame) is { } at)
                        (at.Edited, at.Valued) = (at.Edited || !at.Pose, true);
                    else
                        // Keyed there by the edit, as an added key is: it ends no smoothed span.
                        slots.Add(new Slot((float)Math.Clamp(Through(sofar, static k => k.Frame, static k => k.Source, frame), 0, length), frame)
                            { Edited = true, Valued = true, Added = true });
                }
                // A key with an edited value near a deleted one stands in for the delete too.
                Cancel(removed, boneBounding, slots.Where(k => k.Valued));
                Absorb(slots);
                slots = Order(slots, KeyRank);
            }

            // 6-7. The kept keys, and the spans their deleted neighbours smooth. An added key doesn't end a span: adding it
            // changes nothing there.
            keys[bone] = Planned(slots);
            smoothed[bone] = Spans([.. slots.Where(k => !k.Added || k.Stands).Select(k => k.Source)], removed);
        }
        return new MotionKeyPlan(planned, length, markers.Loops, [.. bones], keys, smoothed) { Markers = markers };
    }

    // The last plan For worked out and what for; swapped whole, as Live bakes on a task while the draw thread reads.
    private static LastPlan? last;

    /// <summary>
    /// The Motion keys layer <paramref name="layer"/>'s plan on <paramref name="markers"/> (<see cref="Resolve"/>): the last one
    /// again while the markers and the layer's timing and keys are the same instances, so a copy with another strength reuses it.
    /// </summary>
    public static MotionKeyPlan For(MotionMarkerSet markers, MotionLayer layer)
    {
        if (Volatile.Read(ref last) is { } cached && ReferenceEquals(cached.Markers, markers) && ReferenceEquals(cached.Timing, layer.Timing) && cached.Keys == layer.Keys)
            return cached.Plan;
        var plan = Resolve(markers, layer.Timing!, layer.Keys);
        Volatile.Write(ref last, new LastPlan(markers, layer.Timing!, layer.Keys, plan));
        return plan;
    }

    private sealed record LastPlan(MotionMarkerSet Markers, MotionKeyTiming Timing, ImmutableArray<MotionKey> Keys, MotionKeyPlan Plan);

    private static readonly BoneTransform Unchanged = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    /// <summary>
    /// The Motion keys layer's value changes as a plain offset: <paramref name="layer"/> without its timing, keyed with its changed
    /// values and no change at every other key <paramref name="plan"/> gives each changed bone, so a change goes back to the motion
    /// by the bone's keys either side. Its unchanged values elsewhere go. Keys keep their own ease. With <paramref name="forBone"/>, that
    /// bone has an entry at each of its keys too, no change where it has none: the curve view's strip, a dot at every key.
    /// </summary>
    public static MotionLayer AsOffset(MotionLayer layer, MotionKeyPlan plan, string? forBone = null)
    {
        var frames = new SortedDictionary<int, Dictionary<string, BoneTransform>>();
        Dictionary<string, BoneTransform> At(int frame) => frames.TryGetValue(frame, out var bones) ? bones : frames[frame] = new(StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var key in layer.Keys)
            foreach (var (bone, value) in key.Bones)
                if (!IsIdentity(value))
                {
                    if (!changed.Contains(bone))
                        changed.Add(bone);
                    At(key.Frame)[bone] = value;
                }
        foreach (var bone in changed)
            foreach (var key in plan.Of(bone))
                At(key.Frame).TryAdd(bone, Unchanged);
        if (forBone != null)
            foreach (var key in plan.Of(forBone))
                At(key.Frame).TryAdd(forBone, Unchanged);
        var own = layer.Keys.GroupBy(key => key.Frame).ToDictionary(group => group.Key, group => group.First());
        ImmutableArray<MotionKey> keys = [.. frames.Select(pair => own.TryGetValue(pair.Key, out var key)
            ? key with { Bones = pair.Value.ToImmutableDictionary(StringComparer.Ordinal), Moved = [] }
            : new MotionKey(pair.Key, pair.Value.ToImmutableDictionary(StringComparer.Ordinal)))];
        return layer with { Timing = null, Keys = keys };
    }

    /// <summary>
    /// <paramref name="at"/> through the piecewise linear map between <paramref name="points"/> (sorted by
    /// <paramref name="x"/>), held at the first and last; <paramref name="at"/> itself with no points.
    /// </summary>
    internal static double Through<T>(ImmutableArray<T> points, Func<T, double> x, Func<T, double> y, double at)
    {
        if (points.IsDefaultOrEmpty)
            return at;
        if (at <= x(points[0]))
            return y(points[0]);
        if (at >= x(points[^1]))
            return y(points[^1]);
        var (low, high) = (0, points.Length - 1);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (x(points[middle]) <= at)
                low = middle;
            else
                high = middle;
        }
        var (x0, x1, y0, y1) = (x(points[low]), x(points[high]), y(points[low]), y(points[high]));
        return at == x0 || x1 == x0 ? y0 : (y0 * (x1 - at) + y1 * (at - x0)) / (x1 - x0);
    }

    /// <summary>A frame rounded to the nearest whole frame, halves away from zero.</summary>
    internal static int Round(double frame) => (int)Math.Round(frame, MidpointRounding.AwayFromZero);

    private static bool Inside(float source, int length) => source > 0 && source < length;

    /// <summary>
    /// The key whose source is nearest <paramref name="source"/>, within <see cref="Reach"/>; the earlier on a tie. Never an end,
    /// nor a key another change already took: after a cut two changes can lie closer than that, and each keeps its own key.
    /// </summary>
    private static Slot? Nearest(List<Slot> slots, float source)
    {
        Slot? best = null;
        foreach (var slot in slots)
        {
            if (slot.End || slot.Edited && slot.Source != source)
                continue;
            var distance = MathF.Abs(slot.Source - source);
            if (distance <= Reach && (best == null || distance < MathF.Abs(best.Source - source) ||
                                      distance == MathF.Abs(best.Source - source) && slot.Source < best.Source))
                best = slot;
        }
        return best;
    }

    /// <summary>The bone keys' ranks for <see cref="Order"/>: the ends and key poses, the user's keys, the found keys.</summary>
    private static int KeyRank(Slot key) => key.End || key.Pose ? 0 : key.Edited ? 1 : 2;

    /// <summary>
    /// The keys in source order with their frames in order, by rank: rank 0 (the ends, key poses) stays where it is;
    /// rank 1 (the user's) is clamped a frame past the key before it, leaving a frame for each later one before the next
    /// rank 0 key (the latest are dropped when there are fewer frames than keys); rank 2 (found keys at their mapped
    /// frames) is dropped where it lands on or past a higher-ranked neighbour, and two on one frame keep the later source's.
    /// </summary>
    private static List<Slot> Order(List<Slot> slots, Func<Slot, int> rank)
    {
        var sorted = slots.OrderBy(s => s.Source).ThenBy(rank).ToList();
        var kept = sorted.Where(s => rank(s) == 0).ToList();
        for (var level = 1; level <= 2; level++)
        {
            var placed = new List<Slot>();
            var pending = new List<Slot>();
            var next = 0;
            foreach (var slot in sorted)
            {
                if (rank(slot) == level)
                {
                    pending.Add(slot);
                    continue;
                }
                if (next >= kept.Count || !ReferenceEquals(slot, kept[next]))
                    continue;
                if (placed.Count > 0)
                    Place(pending, placed, placed[^1].Frame, slot.Frame, level);
                pending.Clear();
                placed.Add(slot);
                next++;
            }
            kept = placed;
        }
        return kept;
    }

    private static void Place(List<Slot> pending, List<Slot> placed, int from, int to, int level)
    {
        var previous = from;
        if (level == 1)
        {
            var count = Math.Min(pending.Count, to - from - 1);
            for (var i = 0; i < count; i++)
            {
                pending[i].Frame = Math.Clamp(pending[i].Frame, previous + 1, to - (count - i));
                placed.Add(pending[i]);
                previous = pending[i].Frame;
            }
            return;
        }
        var first = placed.Count;
        foreach (var key in pending)
        {
            if (key.Frame <= from || key.Frame >= to)
                continue;
            if (placed.Count > first && key.Frame <= placed[^1].Frame)
            {
                key.Frame = placed[^1].Frame;
                placed[^1] = key;
            }
            else
                placed.Add(key);
        }
    }

    /// <summary>
    /// Takes out of <paramref name="removed"/> each delete one of <paramref name="keys"/> is within <see cref="Reach"/> of: that key stands in
    /// for it, and ends spans as it did when the deleted key was a found key or a key pose (in <paramref name="bounding"/>).
    /// </summary>
    private static void Cancel(List<float> removed, HashSet<float> bounding, IEnumerable<Slot> keys)
    {
        var by = keys.ToArray();
        removed.RemoveAll(source =>
        {
            var near = by.Where(k => MathF.Abs(k.Source - source) <= Reach).ToArray();
            if (bounding.Contains(source))
                foreach (var key in near)
                    key.Stands = true;
            return near.Length > 0;
        });
    }

    /// <summary>Drops the found keys within <see cref="Reach"/> of a user's key's source: they merge into the user's key, which stands in for them.</summary>
    private static void Absorb(List<Slot> slots)
    {
        var user = slots.Where(k => k.Edited).ToArray();
        if (user.Length == 0)
            return;
        foreach (var found in slots.Where(k => k is { Found: true, Edited: false, Pose: false }).ToArray())
            if (user.Where(k => MathF.Abs(k.Source - found.Source) <= Reach).ToArray() is { Length: > 0 } near)
            {
                slots.Remove(found);
                foreach (var key in near)
                    key.Stands = true;
            }
    }

    private static ImmutableArray<PlannedKey> Planned(List<Slot> slots) => [.. slots.Select(k => new PlannedKey(k.Source, k.Frame, k.Pose, k.Found))];

    /// <summary>
    /// For each removed key's source, the span between the keys around it (<paramref name="ends"/>: the kept keys' sources in order,
    /// the added ones left out); sorted, overlaps merged (spans meeting at a key stay apart).
    /// </summary>
    private static ImmutableArray<(float From, float To)> Spans(float[] ends, List<float> removed)
    {
        if (removed.Count == 0)
            return [];
        var spans = new List<(float From, float To)>();
        foreach (var source in removed)
        {
            float? before = null, after = null;
            foreach (var end in ends)
            {
                if (end < source)
                    before = end;
                else if (end > source)
                {
                    after = end;
                    break;
                }
            }
            if (before is { } from && after is { } to)
                spans.Add((from, to));
        }
        spans.Sort();
        var merged = ImmutableArray.CreateBuilder<(float From, float To)>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && span.From < merged[^1].To)
                merged[^1] = (merged[^1].From, Math.Max(merged[^1].To, span.To));
            else
                merged.Add(span);
        }
        return merged.ToImmutable();
    }

    /// <summary>A key or key pose while the plan is worked out.</summary>
    private sealed class Slot(float source, int frame)
    {
        public float Source = source;
        public int Frame = frame;
        /// <summary>Found by the marker search.</summary>
        public bool Found;
        /// <summary>A bone's key at a key pose.</summary>
        public bool Pose;
        /// <summary>Frame 0 or the last frame: never moves.</summary>
        public bool End;
        /// <summary>A user's key: moved, added or carrying an edited value. Its frame is the user's.</summary>
        public bool Edited;
        /// <summary>
        /// Added by the user (or moved with no key to match), with a key pose the user added, or keyed by a value edit between keys: it
        /// stands in for a delete near its source, and ends no smoothed span unless it <see cref="Stands"/> for a found key.
        /// </summary>
        public bool Added;
        /// <summary>Took a found key's place (absorbed it, or a key pose over its marker), so it ends smoothed spans as that key did.</summary>
        public bool Stands;
        /// <summary>Carries an edited value, so it stands in for a delete near its source too.</summary>
        public bool Valued;
    }
}
