using System.Collections.Immutable;
using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>One bone's share of a skinned point: the bone, its weight, and the point in that bone's own space.</summary>
internal readonly record struct SkinPart(string Bone, float Weight, Vector3 Point);

/// <summary>
/// A point on the skin as the game skins it: across several bones, each carrying its share of it in its own space, so it moves with
/// the pose as the skin there does. Compared by content. Immutable.
/// </summary>
internal sealed class SkinPoint : IEquatable<SkinPoint>
{
    private SkinPoint(ImmutableArray<SkinPart> parts)
    {
        Parts = parts;
        Print = Fingerprint(parts);
    }

    /// <summary>The bones' shares, by bone name (ordinal), each weight above 0, the weights adding up to 1.</summary>
    public ImmutableArray<SkinPart> Parts { get; }

    /// <summary>The point's content as 16 hex digits, over the bone names and the float bits: the same for two points read alike.</summary>
    public string Print { get; }

    /// <summary>
    /// The point of <paramref name="parts"/>: those whose weight isn't finite or above 0 or whose point isn't finite left out, parts
    /// naming the same bone added up (their weights add, the point is their weighted mean), the weights made to add up to 1. Null when
    /// nothing is left.
    /// </summary>
    public static SkinPoint? From(IEnumerable<SkinPart> parts)
    {
        var merged = new SortedDictionary<string, (float Weight, Vector3 Sum)>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part.Bone) || !float.IsFinite(part.Weight) || !(part.Weight > 0) || !Finite(part.Point))
                continue;
            var (weight, sum) = merged.GetValueOrDefault(part.Bone);
            merged[part.Bone] = (weight + part.Weight, sum + part.Point * part.Weight);
        }
        var total = merged.Values.Sum(value => value.Weight);
        if (!(total > 0) || !float.IsFinite(total))
            return null;
        return new SkinPoint([.. merged.Select(pair => new SkinPart(pair.Key, pair.Value.Weight / total, pair.Value.Sum / pair.Value.Weight))]);
    }

    /// <summary>
    /// The point on a pose, <paramref name="model"/> its bones in model space by <paramref name="index"/>: each part the skeleton has
    /// placed by its bone (moved, turned and scaled), weighed by its share, over the shares of those parts. Null when the skeleton has none of the bones.
    /// </summary>
    public Vector3? At(MotionTransform[] model, Dictionary<string, int> index)
    {
        var sum = Vector3.Zero;
        var weight = 0f;
        foreach (var part in Parts)
        {
            if (!index.TryGetValue(part.Bone, out var b) || b < 0 || b >= model.Length)
                continue;
            var bone = model[b];
            sum += part.Weight * (bone.Position + Vector3.Transform(part.Point * bone.Scale, Quaternion.Normalize(bone.Rotation)));
            weight += part.Weight;
        }
        return weight > 0 ? sum / weight : null;
    }

    public bool Equals(SkinPoint? other) => other is not null && (ReferenceEquals(this, other) || string.Equals(Print, other.Print, StringComparison.Ordinal));

    public override bool Equals(object? obj) => Equals(obj as SkinPoint);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Print);

    // FNV-1a over the names' characters and the float bits, 64 bits wide, as LinkTrack.Print: stable across runs and machines.
    private static string Fingerprint(ImmutableArray<SkinPart> parts)
    {
        var hash = 14695981039346656037UL;
        void Byte(uint value) => hash = (hash ^ (value & 0xFF)) * 1099511628211UL;
        void Add(float value)
        {
            var bits = BitConverter.SingleToUInt32Bits(value);
            for (var i = 0; i < 4; i++, bits >>= 8)
                Byte(bits);
        }
        Add(parts.Length);
        foreach (var part in parts)
        {
            foreach (var c in part.Bone)
            {
                Byte(c);
                Byte((uint)c >> 8);
            }
            // The name ends here, so "ab" and "a" then "b" never print alike.
            Byte(0);
            Byte(0);
            Add(part.Weight);
            Add(part.Point.X);
            Add(part.Point.Y);
            Add(part.Point.Z);
        }
        return hash.ToString("x16");
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
