using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>A frame where many bones have a marker at once: a key pose of the motion. <paramref name="Bones"/> is how many.</summary>
internal readonly record struct KeyPose(int Frame, int Bones);

/// <summary>
/// Where a motion keeps its own key frames: each moving bone's markers (whole timeline frames, sorted, with its
/// first and last) and the key poses they add up to. Bones that never move have none.
/// </summary>
internal sealed class MotionMarkerSet(IReadOnlyDictionary<string, ImmutableArray<int>> bones, ImmutableArray<KeyPose> poses, int length, bool loops, MarkerDetail detail)
{
    public IReadOnlyDictionary<string, ImmutableArray<int>> Bones { get; } = bones;
    public ImmutableArray<KeyPose> Poses { get; } = poses;

    /// <summary>The bones that have markers, which the Motion keys layer lists as rows.</summary>
    public IReadOnlyList<string> Moving { get; } = [.. bones.Keys];

    /// <summary>The timeline length in frames the markers were found for.</summary>
    public int Length { get; } = length;
    public bool Loops { get; } = loops;
    public MarkerDetail Detail { get; } = detail;

    /// <summary>A bone's marker frames, sorted; empty for a still or unknown bone.</summary>
    public ImmutableArray<int> Of(string bone) => Bones.TryGetValue(bone, out var frames) ? frames : [];
}

/// <summary>
/// Finds the key frames inside a decoded motion: per bone, the samples a straight line between its neighbours would
/// miss by more than the detail's tolerance, then the frames where many bones key together.
/// </summary>
internal static class MotionKeyMarkers
{
    /// <summary>How far a bone may stray from a straight line between two markers: degrees, metres and scale fraction.</summary>
    public static (float Degrees, float Metres, float Scale) Tolerance(MarkerDetail detail) => detail switch
    {
        MarkerDetail.Fewer => (2f, 0.005f, 0.02f),
        MarkerDetail.More => (0.1f, 0.0002f, 0.001f),
        _ => (0.5f, 0.001f, 0.005f),
    };

    /// <summary>
    /// Every moving bone's markers for a motion played over <paramref name="length"/> timeline frames, and the key poses.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="token"/> is cancelled.
    /// </summary>
    public static MotionMarkerSet Find(MotionClip motion, int length, MarkerDetail detail, CancellationToken token = default)
    {
        length = Math.Max(0, length);
        var tolerance = Tolerance(detail);
        var last = motion.Samples - 1;
        var frames = new int[motion.Samples];
        for (var s = 0; s < frames.Length; s++)
            frames[s] = s == 0 ? 0 : s == last ? length : Math.Clamp((int)MathF.Round(motion.Frame(s)), 0, length);

        var bones = new Dictionary<string, ImmutableArray<int>>(StringComparer.Ordinal);
        // The key poses always come from the Fewer level's markers: finer markers are so dense that nearly every frame
        // is a candidate, and the run merges into one. So the key poses stay the same whatever the detail.
        var coarse = new Dictionary<string, ImmutableArray<int>>(StringComparer.Ordinal);
        var coarseTolerance = Tolerance(MarkerDetail.Fewer);
        for (var bone = 0; bone < motion.Bones; bone++)
        {
            token.ThrowIfCancellationRequested();
            if (!Moves(motion, bone, tolerance))
                continue;
            var name = motion.Skeleton.Bones[bone].Name;
            // Each level starts from the coarser one's samples and only splits further, so a finer level keeps every coarser marker.
            var samples = new SortedSet<int> { 0, last };
            foreach (var level in Levels(detail))
            {
                Simplify(motion, bone, Tolerance(level), samples);
                if (level == MarkerDetail.Fewer && Moves(motion, bone, coarseTolerance))
                    coarse[name] = [.. samples.Select(sample => frames[sample]).Distinct()];
            }
            bones[name] = [.. samples.Select(sample => frames[sample]).Distinct()];
        }
        return new MotionMarkerSet(bones, Poses(coarse, length), length, motion.Loops, detail);
    }

    /// <summary>How many sets <see cref="FindCached"/> keeps.</summary>
    private const int Kept = 4;

    // The last sets FindCached gave, the newest last. Guarded by itself: Live bakes on a task while the draw thread reads.
    private static readonly List<CachedSet> Cache = [];
    private static int version;

    /// <summary>Goes up each time a set is added to the cache, so a bake that went without its motion keys can tell when they may have come.</summary>
    public static int Version => Volatile.Read(ref version);

    // The last clip this thread hashed, so a clip asked about every frame is hashed once while it stays as it is.
    [ThreadStatic]
    private static (WeakReference<MotionClip> Clip, int Version, ulong Hash)? lastHash;

    /// <summary>
    /// <see cref="Find"/> through a cache of the last few sets: the same set for the same transforms, length, loop and detail,
    /// whether the clip is one seen (and unchanged since) or a copy of it, as Live's clone of its basis on every rebake is. The
    /// transforms are matched by a 64-bit hash of them, never kept. Thread-safe; the search itself runs outside the lock.
    /// </summary>
    public static MotionMarkerSet FindCached(MotionClip motion, int length, MarkerDetail detail, CancellationToken token = default)
    {
        length = Math.Max(0, length);
        if (TryCached(motion, length, detail) is { } cached)
            return cached;
        var set = Find(motion, length, detail, token);
        var hash = HashOf(motion);
        lock (Cache)
        {
            // Another thread may have found it meanwhile: its set is the one given.
            if (Same(motion, length, detail, hash) is { } meanwhile)
                return meanwhile;
            Cache.Add(new CachedSet(motion, hash, set));
            if (Cache.Count > Kept)
                Cache.RemoveAt(0);
            Interlocked.Increment(ref version);
            return set;
        }
    }

    /// <summary>The set <see cref="FindCached"/> would give when it has one, else null: never searches, so the draw thread may ask.</summary>
    public static MotionMarkerSet? TryCached(MotionClip motion, int length, MarkerDetail detail)
    {
        length = Math.Max(0, length);
        lock (Cache)
            for (var i = Cache.Count - 1; i >= 0; i--)
                if (Cache[i] is var cached && cached.For(motion, length, detail) && cached.Saw(motion))
                {
                    // The newest again, so other clips' bakes don't push out the set in use.
                    Cache.RemoveAt(i);
                    Cache.Add(cached);
                    return cached.Set;
                }
        var hash = HashOf(motion);
        lock (Cache)
            return Same(motion, length, detail, hash);
    }

    /// <summary>
    /// Keeps <paramref name="set"/>, found on <paramref name="motion"/> for <paramref name="length"/> and <paramref name="detail"/>, the newest
    /// in the cache: the timeline's markers, handed out every frame, so other clips' bakes never push them out. Cheap while the set is
    /// cached (a reference look); put back, hashing the clip once, when it was pushed out.
    /// </summary>
    public static void Keep(MotionClip motion, int length, MarkerDetail detail, MotionMarkerSet set)
    {
        length = Math.Max(0, length);
        if (set.Length != length || set.Detail != detail)
            return;
        lock (Cache)
            for (var i = Cache.Count - 1; i >= 0; i--)
                if (Cache[i] is var cached && ReferenceEquals(cached.Set, set) && cached.For(motion, length, detail))
                {
                    if (!cached.Saw(motion))
                        cached.See(motion);
                    if (i != Cache.Count - 1)
                    {
                        Cache.RemoveAt(i);
                        Cache.Add(cached);
                    }
                    return;
                }
        var hash = HashOf(motion);
        lock (Cache)
        {
            if (Cache.Any(cached => ReferenceEquals(cached.Set, set)))
                return;
            Cache.Add(new CachedSet(motion, hash, set));
            if (Cache.Count > Kept)
                Cache.RemoveAt(0);
            Interlocked.Increment(ref version);
        }
    }

    /// <summary>The cached set for <paramref name="motion"/>'s transforms, made the newest and noted as seen on it; null when none. Called under the lock.</summary>
    private static MotionMarkerSet? Same(MotionClip motion, int length, MarkerDetail detail, ulong hash)
    {
        for (var i = Cache.Count - 1; i >= 0; i--)
        {
            var cached = Cache[i];
            if (!cached.For(motion, length, detail) || cached.Hash != hash)
                continue;
            cached.See(motion);
            Cache.RemoveAt(i);
            Cache.Add(cached);
            return cached.Set;
        }
        return null;
    }

    private static ulong HashOf(MotionClip motion)
    {
        if (lastHash is { } last && last.Clip.TryGetTarget(out var clip) && ReferenceEquals(clip, motion) && last.Version == motion.Version)
            return last.Hash;
        var hash = Hash(MemoryMarshal.AsBytes(motion.Values));
        lastHash = (new WeakReference<MotionClip>(motion), motion.Version, hash);
        return hash;
    }

    /// <summary>A 64-bit hash of <paramref name="bytes"/>: each 8 bytes mixed in by multiply and rotate, then the result avalanched.</summary>
    private static ulong Hash(ReadOnlySpan<byte> bytes)
    {
        const ulong prime1 = 0x9E3779B185EBCA87, prime2 = 0xC2B2AE3D27D4EB4F;
        var hash = prime1 ^ (ulong)bytes.Length;
        var words = MemoryMarshal.Cast<byte, ulong>(bytes);
        foreach (var word in words)
            hash = BitOperations.RotateLeft(hash ^ word * prime2, 31) * prime1;
        ulong tail = 0;
        for (var i = words.Length * sizeof(ulong); i < bytes.Length; i++)
            tail = tail << 8 | bytes[i];
        hash = BitOperations.RotateLeft(hash ^ tail * prime2, 31) * prime1;
        hash ^= hash >> 33;
        hash *= 0xFF51AFD7ED558CCD;
        hash ^= hash >> 33;
        hash *= 0xC4CEB9FE1A85EC53;
        return hash ^ hash >> 33;
    }

    /// <summary>A found set, the hash of the transforms it was found on and the last few clips seen with them (held weakly, each with its version then).</summary>
    private sealed class CachedSet(MotionClip motion, ulong hash, MotionMarkerSet set)
    {
        private readonly string fingerprint = motion.Skeleton.Fingerprint;
        private readonly (float Duration, int Samples, int Bones, bool Loops) shape = (motion.Duration, motion.Samples, motion.Bones, motion.Loops);
        // A few, so Live's clone on every rebake doesn't push out the draw thread's output clip.
        private readonly List<(WeakReference<MotionClip> Clip, int Version)> seen = [(new(motion), motion.Version)];

        public ulong Hash { get; } = hash;
        public MotionMarkerSet Set { get; } = set;

        /// <summary>Whether this set is for <paramref name="motion"/>'s skeleton, timing and loop, <paramref name="length"/> and <paramref name="detail"/>.</summary>
        public bool For(MotionClip motion, int length, MarkerDetail detail) =>
            length == Set.Length && detail == Set.Detail && shape == (motion.Duration, motion.Samples, motion.Bones, motion.Loops) &&
            fingerprint == motion.Skeleton.Fingerprint;

        /// <summary>Whether <paramref name="motion"/> is a clip seen with these transforms and unchanged since.</summary>
        public bool Saw(MotionClip motion) => seen.Any(s => s.Clip.TryGetTarget(out var clip) && ReferenceEquals(clip, motion) && s.Version == motion.Version);

        /// <summary>Notes <paramref name="motion"/> as seen with these transforms, dropping the clips gone or changed since.</summary>
        public void See(MotionClip motion)
        {
            seen.RemoveAll(s => !s.Clip.TryGetTarget(out var clip) || clip.Version != s.Version || ReferenceEquals(clip, motion));
            seen.Add((new(motion), motion.Version));
            if (seen.Count > 3)
                seen.RemoveAt(0);
        }
    }
    /// <summary>
    /// The key poses: frames where at least a quarter of the moving bones have a marker within a frame, those within
    /// two frames of each other merged into the one with the most bones (the earliest on a tie), and always frames 0 and <paramref name="length"/>.
    /// </summary>
    public static ImmutableArray<KeyPose> Poses(IReadOnlyDictionary<string, ImmutableArray<int>> bones, int length)
    {
        length = Math.Max(0, length);
        var threshold = Math.Max(1, (int)Math.Ceiling(bones.Count / 4.0));
        var count = new int[length + 1];
        var covered = new bool[length + 1];
        foreach (var markers in bones.Values)
        {
            Array.Clear(covered);
            foreach (var marker in markers)
                for (var f = Math.Max(0, marker - 1); f <= Math.Min(length, marker + 1); f++)
                    covered[f] = true;
            for (var f = 0; f <= length; f++)
                if (covered[f])
                    count[f]++;
        }

        var candidates = new List<int>();
        for (var f = 0; f <= length; f++)
            if (count[f] >= threshold || f == 0 || f == length)
                candidates.Add(f);

        var poses = ImmutableArray.CreateBuilder<KeyPose>();
        for (var i = 0; i < candidates.Count;)
        {
            var end = i + 1;
            while (end < candidates.Count && candidates[end] - candidates[end - 1] <= 2)
                end++;
            var ends = false;
            var best = candidates[i];
            for (var k = i; k < end; k++)
            {
                var f = candidates[k];
                if (f == 0 || f == length)
                {
                    ends = true;
                    poses.Add(new KeyPose(f, count[f]));
                }
                else if (count[f] > count[best])
                    best = f;
            }
            if (!ends)
                poses.Add(new KeyPose(best, count[best]));
            i = end;
        }
        return poses.ToImmutable();
    }

    private static bool Moves(MotionClip motion, int bone, (float Degrees, float Metres, float Scale) tolerance)
    {
        var first = motion.Get(0, bone);
        for (var s = 1; s < motion.Samples; s++)
            if (Error(first, motion.Get(s, bone), tolerance) > 1)
                return true;
        return false;
    }

    /// <summary>The levels from the coarsest up to <paramref name="detail"/>.</summary>
    private static MarkerDetail[] Levels(MarkerDetail detail) => detail switch
    {
        MarkerDetail.Fewer => [MarkerDetail.Fewer],
        MarkerDetail.More => [MarkerDetail.Fewer, MarkerDetail.Normal, MarkerDetail.More],
        _ => [MarkerDetail.Fewer, MarkerDetail.Normal],
    };

    /// <summary>Adds to <paramref name="kept"/> (holding at least the ends) each sample a straight line between its kept neighbours misses by more than the tolerance.</summary>
    private static void Simplify(MotionClip motion, int bone, (float Degrees, float Metres, float Scale) tolerance, SortedSet<int> kept)
    {
        var stack = new Stack<(int From, int To)>();
        var previous = -1;
        foreach (var sample in kept.ToArray())
        {
            if (previous >= 0)
                stack.Push((previous, sample));
            previous = sample;
        }
        while (stack.Count > 0)
        {
            var (from, to) = stack.Pop();
            if (to - from < 2)
                continue;
            var (a, b) = (motion.Get(from, bone), motion.Get(to, bone));
            var (worst, at) = (1f, -1);
            for (var k = from + 1; k < to; k++)
            {
                var t = (k - from) / (float)(to - from);
                var line = new MotionTransform(Vector3.Lerp(a.Position, b.Position, t), Quaternion.Slerp(a.Rotation, b.Rotation, t), Vector3.Lerp(a.Scale, b.Scale, t));
                var error = Error(motion.Get(k, bone), line, tolerance);
                if (error > worst)
                    (worst, at) = (error, k);
            }
            if (at < 0)
                continue;
            kept.Add(at);
            stack.Push((from, at));
            stack.Push((at, to));
        }
    }

    /// <summary>
    /// How far two transforms are apart in tolerances: the largest of the turn, the move and the scale change. The turn is
    /// the angle of the rotation from <paramref name="a"/> to <paramref name="b"/> by atan2, which stays exact for tiny turns
    /// and doesn't care whether the rotations are quite unit length (an acos of their dot does neither).
    /// </summary>
    private static float Error(MotionTransform a, MotionTransform b, (float Degrees, float Metres, float Scale) tolerance)
    {
        var (p, q) = (a.Rotation, b.Rotation);
        // conjugate(a) * b
        var w = (double)p.W * q.W + (double)p.X * q.X + (double)p.Y * q.Y + (double)p.Z * q.Z;
        var x = (double)p.W * q.X - (double)q.W * p.X - ((double)p.Y * q.Z - (double)p.Z * q.Y);
        var y = (double)p.W * q.Y - (double)q.W * p.Y - ((double)p.Z * q.X - (double)p.X * q.Z);
        var z = (double)p.W * q.Z - (double)q.W * p.Z - ((double)p.X * q.Y - (double)p.Y * q.X);
        var degrees = 2 * Math.Atan2(Math.Sqrt(x * x + y * y + z * z), Math.Abs(w)) * 180 / Math.PI;
        var error = (float)(degrees / tolerance.Degrees);
        error = Math.Max(error, Vector3.Distance(a.Position, b.Position) / tolerance.Metres);
        return Math.Max(error, Math.Max(Ratio(a.Scale.X, b.Scale.X), Math.Max(Ratio(a.Scale.Y, b.Scale.Y), Ratio(a.Scale.Z, b.Scale.Z))) / tolerance.Scale);
    }

    /// <summary>How far <paramref name="a"/> is from <paramref name="b"/> as a fraction of <paramref name="b"/>.</summary>
    private static float Ratio(float a, float b) => b == 0 ? (a == 0 ? 0 : float.PositiveInfinity) : MathF.Abs(a / b - 1);
}
