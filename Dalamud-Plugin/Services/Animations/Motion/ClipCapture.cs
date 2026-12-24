using System.Collections.Immutable;
using System.Numerics;
using System.Text.RegularExpressions;
using InstantEdit.Services.Physics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Captures a measured body into a Fix clipping layer's <see cref="ClipBody"/>: its points by part, thinned, and the bones they ride.</summary>
internal static class ClipCapture
{
    /// <summary>The spacing the points of a body without triangles are thinned to, in metres.</summary>
    public const float BodyVoxel = .015f;

    /// <summary>The spacing a forearm's or upper arm's points are thinned to, and a palm's without triangles, in metres.</summary>
    public const float ArmVoxel = .01f;

    // The arm's named bones, side by the last letter; fingers aren't stored.
    private static readonly Regex ArmBone = new(@"^(j_te|n_hte|j_ude_b|n_hhiji|j_ude_a)_([lr])$", RegexOptions.CultureInvariant);
    private static readonly Regex Finger = new(@"^j_(?:oya|hito|naka|kusu|ko)_", RegexOptions.CultureInvariant);

    /// <summary>
    /// What part a bone's skin is on: its own name's or its nearest named ancestor's (a bone a body skeleton adds counts by it),
    /// <see cref="ClipPart.Body"/> past the root, and null for a finger.
    /// </summary>
    public static ClipPart? PartOf(string bone, Func<string, string> parentOf)
    {
        // A depth cap, as the rest pose has, against a skeleton whose parents go round.
        for (var (at, depth) = (bone, 0); at.Length > 0 && depth < 512; (at, depth) = (parentOf(at), depth + 1))
        {
            if (Finger.IsMatch(at))
                return null;
            if (ArmBone.Match(at) is { Success: true } arm)
            {
                var left = arm.Groups[2].Value == "l";
                return arm.Groups[1].Value switch
                {
                    "j_te" or "n_hte" => left ? ClipPart.PalmL : ClipPart.PalmR,
                    "j_ude_b" or "n_hhiji" => left ? ClipPart.ForearmL : ClipPart.ForearmR,
                    _ => left ? ClipPart.UpperL : ClipPart.UpperR,
                };
            }
        }
        return ClipPart.Body;
    }

    /// <summary>
    /// Why skin on <paramref name="bone"/> is left out of a measured body, or null to keep it: skirt bones always, and of the bones
    /// the game's physics moves (<paramref name="driven"/>) the ones that swing away from their rest place: hair, ears, earrings,
    /// tails and extra chains such as cloth. Physics-driven flesh (breasts, a body mod's butt, belly or thighs) stays, as its rest
    /// shape is about where the game draws it.
    /// </summary>
    public static string? LeaveOut(string bone, bool driven)
    {
        if (bone.StartsWith("j_sk_", StringComparison.Ordinal))
            return "skirt";
        if (!driven)
            return null;
        if (PhysicsAreas.KindOf(bone) is { } kind)
            return kind.Body ? null : kind.Part switch
            {
                PhysicsPart.Hair or PhysicsPart.FrontHair => "hair",
                PhysicsPart.Ears => "ears",
                PhysicsPart.Earrings => "earrings",
                PhysicsPart.Tail => "tail",
                _ => kind.Label.ToLowerInvariant(),
            };
        // Chains no area names: hair (j_kami, a hair skeleton's j_ex_h), Viera ears (j_zer), earrings, tails and the extra chains
        // of gear skeletons; any other physics bone is a body mod's flesh.
        return bone.StartsWith("j_kami_", StringComparison.Ordinal) || bone.StartsWith("j_ex_h", StringComparison.Ordinal) ? "hair"
            : bone.StartsWith("j_zer", StringComparison.Ordinal) ? "ears"
            : bone.StartsWith("n_ear_", StringComparison.Ordinal) ? "earrings"
            : bone.Contains("sippo", StringComparison.Ordinal) ? "tail"
            : bone.StartsWith("j_ex_", StringComparison.Ordinal) ? "extra chains"
            : null;
    }

    /// <summary>The bones of <paramref name="bones"/> and <paramref name="driven"/> whose skin <see cref="LeaveOut"/> leaves out, with why.</summary>
    public static Dictionary<string, string> LeftOut(IEnumerable<string> bones, IReadOnlySet<string> driven)
    {
        var left = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bone in bones.Concat(driven))
            if (!left.ContainsKey(bone) && LeaveOut(bone, driven.Contains(bone)) is { } why)
                left[bone] = why;
        return left;
    }

    /// <summary>
    /// <paramref name="body"/> as a measured body (a partner's with <paramref name="arms"/>, its arms spread as the trunk is): the trunk and the palms as points spread evenly over what is seen of its triangles
    /// (<see cref="ClipSpread"/>), the forearms and upper arms (everything, for a body without triangles) as its own points, the first
    /// per voxel per part (<see cref="BodyVoxel"/> for the body, <see cref="ArmVoxel"/> for the arms). Each is on the part of its
    /// heaviest bone (<see cref="PartOf"/>), fingers and points whose heaviest bone is in <paramref name="physicsDriven"/> (the bones
    /// <see cref="LeftOut"/> names) left out, weights in 1/255 adding up to 255. Influences
    /// on a bone the pose lacks are left out, and a point with none left. Its bones are the ones the kept points ride and their
    /// ancestors, at their <see cref="PhysicsBody.Pose"/> places.
    /// </summary>
    public static ClipBody From(PhysicsBody body, PhysicsSkeleton skeleton, IReadOnlyDictionary<string, PhysicsPlusBone>? plus, Vector3 bust,
        IReadOnlySet<string> physicsDriven, bool arms = false)
    {
        var bones = new List<ClipBone>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var voxels = new HashSet<(ClipPart, int, int, int)>();
        var points = new List<ClipPoint>();
        var slots = new int[PhysicsBody.Influences];
        var weights = new float[PhysicsBody.Influences];
        var parts = body.Bones.Select(bone => PartOf(bone, skeleton.ParentOf)).ToArray();
        var spread = body.Triangles.Length > 0;
        if (spread)
            foreach (var point in ClipSpread.Over(body, parts, [.. body.Bones.Select(physicsDriven.Contains)], arms))
                Store(point.Position, point.Normal, point.Part, point.Bones, point.Weights, point.Weights.Sum());
        for (var p = 0; p < body.Points.Length; p++)
        {
            if (body.Owner(p) is not (>= 0 and var owner) || physicsDriven.Contains(body.Bones[owner]) || parts[owner] is not { } part ||
                spread && ClipSpread.Covers(part, arms))
                continue;
            // The influences on posed bones, moved up so they stay heaviest first.
            var total = 0f;
            var used = 0;
            Array.Fill(slots, -1);
            Array.Clear(weights);
            for (var i = 0; i < slots.Length; i++)
            {
                var bone = body.PointBones[p * PhysicsBody.Influences + i];
                var weight = body.PointWeights[p * PhysicsBody.Influences + i];
                if (bone < 0 || weight <= 0 || !body.Pose.ContainsKey(body.Bones[bone]))
                    continue;
                slots[used] = bone;
                weights[used++] = weight;
                total += weight;
            }
            if (total <= 0)
                continue;
            var voxel = part == ClipPart.Body ? BodyVoxel : ArmVoxel;
            var position = body.Points[p];
            if (!voxels.Add((part, (int)MathF.Floor(position.X / voxel), (int)MathF.Floor(position.Y / voxel), (int)MathF.Floor(position.Z / voxel))))
                continue;
            Store(position, body.Normals[p], part, slots, weights, total);
        }
        return new ClipBody(ClipBody.CurrentVersion, [.. bones], plus?.ToImmutableDictionary(StringComparer.Ordinal), bust, ClipBody.Pack(points.ToArray()));

        void Store(Vector3 position, Vector3 normal, ClipPart part, int[] on, float[] shares, float total)
        {
            var bytes = Quantised(shares, total);
            var ids = new ushort[on.Length];
            for (var i = 0; i < on.Length; i++)
                ids[i] = on[i] >= 0 ? (ushort)Add(body.Bones[on[i]]) : (ushort)0;
            points.Add(new ClipPoint(position, normal, part, ids[0], ids[1], ids[2], ids[3], bytes[0], bytes[1], bytes[2], bytes[3]));
        }

        // A bone's index, added with its ancestors first, so a parent always comes before its children.
        int Add(string bone)
        {
            if (index.TryGetValue(bone, out var known))
                return known;
            // Up to a stored ancestor, the root, or a name met before (parents that go round).
            var chain = new List<string>();
            var at = bone;
            for (var depth = 0; at.Length > 0 && depth < 512 && !index.ContainsKey(at) && !chain.Contains(at); depth++)
            {
                chain.Add(at);
                at = skeleton.ParentOf(at);
            }
            // Each bone names its nearest stored ancestor, or none at the top.
            var parent = index.ContainsKey(at) ? at : "";
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                // An ancestor the pose lacks has no place to keep; its children name the one above it.
                if (!body.Pose.TryGetValue(chain[i], out var place))
                    continue;
                index[chain[i]] = bones.Count;
                bones.Add(new ClipBone(chain[i], parent, place.Position, place.Rotation, place.Scale));
                parent = chain[i];
            }
            return index[bone];
        }
    }

    /// <summary>Weights in 1/255 adding up to 255: each rounded down, the rest handed out to the largest remainders.</summary>
    private static byte[] Quantised(float[] weights, float total)
    {
        var bytes = new byte[weights.Length];
        var remainders = new float[weights.Length];
        var left = 255;
        for (var i = 0; i < weights.Length; i++)
        {
            var share = weights[i] / total * 255;
            bytes[i] = (byte)Math.Min(255, (int)MathF.Floor(share));
            remainders[i] = share - bytes[i];
            left -= bytes[i];
        }
        for (; left > 0; left--)
        {
            var most = 0;
            for (var i = 1; i < remainders.Length; i++)
                if (remainders[i] > remainders[most])
                    most = i;
            bytes[most]++;
            remainders[most] = -1;
        }
        return bytes;
    }
}
