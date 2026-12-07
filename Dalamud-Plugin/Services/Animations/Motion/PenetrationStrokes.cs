using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The sound a penetration layer plays at the deepest point of each stroke: a sound event's file <paramref name="Path"/>, its sound
/// <paramref name="Entry"/> and <paramref name="Pin"/> (one alternative of a random set; null plays any), and <paramref name="Timing"/>,
/// how many frames after the deepest point each hit plays (<see cref="PenetrationStrokes.MaxTiming"/> either way).
/// </summary>
internal sealed record StrokeSound(string Path, int Entry = 0, string? Pin = null, int Timing = 0);

/// <summary>Where a penetration layer's strokes are deepest, read from its clip and partner track. Pure.</summary>
internal static class PenetrationStrokes
{
    /// <summary>How far, in metres, the shaft goes in and comes back out for a stroke to count: smaller moves make no sound.</summary>
    public const float Prominence = 0.01f;

    /// <summary>How many frames a stroke's sound may play before or after its deepest point (0.2 s).</summary>
    public const int MaxTiming = 6;

    /// <summary>
    /// How deep, in metres, the shaft is along the canal at each sample of <paramref name="clip"/> (<see cref="PenetrationSolver.Depth"/>);
    /// NaN outside penetration layer <paramref name="layer"/>. A giving layer reads its shaft on <paramref name="clip"/>, which has the
    /// layer applied, against the opening <paramref name="track"/> has there after the partner's edits. A receiving layer reads the
    /// partner's shaft on <paramref name="track"/> against the opening it aimed at when the track carries it, else against her skin
    /// opening on <paramref name="clip"/> (the layers before this one applied), else the opening bone's joint. Null when the track
    /// isn't this role's or the skeleton lacks the bones.
    /// </summary>
    public static float[]? Depths(MotionClip clip, MotionLayer layer, LinkTrack track, CancellationToken token)
    {
        if (layer.Penetration is not { } penetration || clip.Samples == 0)
            return null;
        var skeleton = clip.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        var end = clip.Frame(clip.Samples - 1);
        var depths = new float[clip.Samples];
        Array.Fill(depths, float.NaN);
        var local = new MotionTransform[clip.Bones];
        MotionTransform[] Model(int i)
        {
            for (var b = 0; b < local.Length; b++)
                local[b] = clip.Get(i, b);
            return MotionEvaluator.ModelSpace(skeleton, local);
        }

        if (penetration.Role == PenetrationRole.Giving)
        {
            var shaft = MotionPenetrations.Shaft(skeleton, index);
            if (track.Width != 1 || shaft.IsEmpty)
                return null;
            var points = new Vector3[shaft.Length + 1];
            for (var i = 0; i < clip.Samples; i++)
            {
                if ((i & 63) == 0)
                    token.ThrowIfCancellationRequested();
                var frame = clip.Frame(i);
                if (!MotionEvaluator.Inside(layer, frame, end))
                    continue;
                var model = Model(i);
                PenetrationSolver.Points(skeleton, local, model, shaft.AsSpan(), points);
                var opening = track.At(frame).After;
                depths[i] = Finite(PenetrationSolver.Depth(points, opening.Position, PenetrationSolver.Inward(opening)));
            }
            return depths;
        }

        var count = track.Opening >= 0 ? track.Width - 1 : track.Width;
        var bone = index.TryGetValue(MotionPenetrations.Opening(penetration.Target), out var found) ? found : -1;
        if (count < 2 || track.Opening < 0 && bone < 0)
            return null;
        var shaftPoints = new Vector3[count];
        for (var i = 0; i < clip.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            var frame = clip.Frame(i);
            if (!MotionEvaluator.Inside(layer, frame, end))
                continue;
            for (int k = 0, n = 0; k < track.Width; k++)
                if (k != track.Opening)
                    shaftPoints[n++] = track.At(frame, k).After.Position;
            MotionTransform at;
            if (track.Opening >= 0)
                at = track.At(frame, track.Opening).After;
            else
            {
                var model = Model(i);
                at = track.Skin?.At(model, index) is { } skin ? model[bone] with { Position = skin } : model[bone];
            }
            depths[i] = Finite(PenetrationSolver.Depth(shaftPoints, at.Position, PenetrationSolver.Inward(at)));
        }
        return depths;
    }

    /// <summary>
    /// The frame of each stroke's deepest sample, rounded, in order: a stroke goes at least <see cref="Prominence"/> deeper than where it
    /// started and then back out as far; its frame is the first sample at its deepest. NaN samples (outside the layer) end a stroke.
    /// On a looping clip (<paramref name="loops"/>) the last sample is the first again and isn't read; on a layer that wraps the loop
    /// (<paramref name="wraps"/>) the strokes are read round once first, so one over the seam counts once.
    /// </summary>
    public static ImmutableArray<int> Peaks(ReadOnlySpan<float> frames, ReadOnlySpan<float> depths, bool loops, bool wraps)
    {
        var count = Math.Min(frames.Length, depths.Length);
        if (loops && count > 1)
            count--;
        var found = new SortedSet<int>();
        var stroke = new Stroke();
        for (var pass = wraps ? 0 : 1; pass < 2; pass++)
            for (var i = 0; i < count; i++)
            {
                var depth = depths[i];
                if (!float.IsFinite(depth))
                {
                    stroke = new Stroke();
                    continue;
                }
                if (stroke.Step(depth, i) is { } at && pass == 1)
                    found.Add((int)MathF.Round(frames[at]));
            }
        return [.. found];
    }

    /// <summary>
    /// Where the hits for <paramref name="peaks"/> play: each <paramref name="timing"/> frames later, wrapped round a looping clip of
    /// <paramref name="length"/> frames (<paramref name="loops"/>), else kept on it; once per frame, in order.
    /// </summary>
    public static ImmutableArray<int> Placed(IEnumerable<int> peaks, int timing, int length, bool loops)
    {
        var placed = new SortedSet<int>();
        foreach (var peak in peaks)
        {
            var frame = peak + timing;
            placed.Add(loops && length > 0 ? (frame % length + length) % length : Math.Clamp(frame, 0, Math.Max(0, length)));
        }
        return [.. placed];
    }

    private static float Finite(float depth) => float.IsFinite(depth) ? depth : 0;

    /// <summary>One stroke being read: rising toward its deepest point from its shallowest, or falling back out after it.</summary>
    private struct Stroke
    {
        private bool started, falling;
        private float deepest, shallowest;
        private int at;

        /// <summary>Takes sample <paramref name="i"/>'s depth; the sample a stroke was deepest at once it has come back out far enough.</summary>
        public int? Step(float depth, int i)
        {
            if (!started)
            {
                started = true;
                deepest = shallowest = depth;
                at = i;
                return null;
            }
            if (falling)
            {
                if (depth < shallowest)
                    shallowest = depth;
                else if (depth - shallowest >= Prominence)
                {
                    falling = false;
                    deepest = depth;
                    at = i;
                }
                return null;
            }
            if (depth > deepest)
            {
                deepest = depth;
                at = i;
            }
            else if (deepest - depth >= Prominence && deepest - shallowest >= Prominence)
            {
                falling = true;
                shallowest = depth;
                return at;
            }
            // Shallower than where it started: the stroke starts again from here.
            if (depth < shallowest)
            {
                deepest = shallowest = depth;
                at = i;
            }
            return null;
        }
    }
}
