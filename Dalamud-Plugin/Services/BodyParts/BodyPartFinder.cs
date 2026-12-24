using System.Numerics;
using System.Text.RegularExpressions;
using InstantEdit.Services.NeckSeam;
using InstantEdit.Studio.Services.Resources;

namespace InstantEdit.Services.BodyParts;

/// <summary> A part a body mod's bare body has on its skin: one piercing, or the pubes of one material. </summary>
internal sealed class BodyPart
{
    /// <summary> The part's material and number, the same in every size of the body. </summary>
    public required string Key { get; init; }
    /// <summary> What the card calls it: "Piercings, chest left". </summary>
    public required string Label { get; init; }
    /// <summary> The attribute an on/off option switches it by. </summary>
    public required string Attribute { get; init; }
    public required bool Piercing { get; init; }
    public required string Material { get; init; }
    public required int Mesh { get; init; }
    /// <summary> The mesh's submeshes the part is; empty for all of it. </summary>
    public required IReadOnlyList<int> Submeshes { get; init; }
    public required int[] Triangles { get; init; }
    /// <summary> The body's skin under the part. </summary>
    public required IReadOnlyList<SkinPoint> Skin { get; init; }
}

/// <summary> A skin vertex: its material's name after the body code ("bibo.mtrl"), which says which body's UVs it has, and its place. </summary>
internal readonly record struct SkinPoint(string Suffix, Vector2 Uv, Vector3 Position, SkinMesh Mesh, int Vertex);

/// <summary> One size of a body mod's bare body, with the parts on it. </summary>
/// <param name="Name">The option the size is, or "" when the mod has only one.</param>
/// <param name="Active">Whether the character's collection uses this size now.</param>
internal sealed record BodySize(string Name, bool Active, BodyPartModel Model, SkinModel Skin, IReadOnlyList<BodyPart> Parts);

/// <summary> A gear model as worn: the parts drawn now, and all it has. </summary>
internal sealed record WornGear(SkinModel Drawn, SkinModel All);

/// <summary> A part that sits on a worn model's skin. </summary>
/// <param name="Gear">The worn model's place in the list.</param>
/// <param name="Present">Whether the gear has it already.</param>
/// <param name="Gap">How far the gear's skin under the part is off the body's, in metres (the median).</param>
/// <param name="Moves">How far each of the part's vertices moves to follow the gear's skin; null when the skin is the body's own.</param>
internal sealed record BodyPartMatch(BodyPart Part, BodySize Size, int Gear, bool Present, float Gap, IReadOnlyDictionary<int, Vector3>? Moves);

/// <summary>
/// Finds the parts of a body mod's bare body that worn gear leaves out. Gear made for a body keeps that body's skin with its UVs, so the
/// skin under a part is looked up in the gear by UV: where it is there, the part fits, and the distance between the two says which size the
/// gear was made for and how far a reshaped chest or hip moved.
/// </summary>
internal static class BodyPartFinder
{
    /// <summary> How far from a part its skin counts. </summary>
    private const float SkinReach = 0.015f;
    /// <summary> UVs closer than this are the same point of the skin: half-precision UVs round by up to 0.00025. </summary>
    private const float UvTolerance = 0.0003f;
    /// <summary> A skin point further off than this is another place with the same UV, or a body the part can't fit. </summary>
    private const float MaxMove = 0.03f;
    /// <summary> Gear showing less of the skin under a part than this covers it. Measured: cut-away skin overlaps up to 55%, the same skin at least 92%. </summary>
    private const float MinOverlap = 0.6f;
    /// <summary> The furthest nearly all the skin under a part may be off. Measured: reshaped chests reach 11 mm. </summary>
    private const float MaxGap = 0.015f;
    /// <summary> Skin this close is the same skin: rounding, not a reshaped body. </summary>
    private const float SameSkin = 0.0001f;
    private const float PresentReach = 0.003f;

    private static readonly Regex BodyMaterial = new(@"(?:^|/)mt_c\d{4}b\d{4}_(?<suffix>[^/]+\.mtrl)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary> The parts on a bare body's model; none for a body without any. </summary>
    /// <param name="legs">Whether this is the legs' model rather than the chest's.</param>
    public static BodySize ReadSize(byte[] bytes, string name, bool active, bool legs)
    {
        var model = new BodyPartModel(bytes);
        var skin = SkinModel.Read(bytes);
        var points = SkinPoints(skin);
        var parts = new List<BodyPart>();
        var labels = new Dictionary<string, int>();
        var pubeMaterials = skin.Meshes.Select(mesh => Suffix(mesh.Material)).OfType<string>().Where(SharedMaterials.IsPubes).Distinct().Count();
        foreach (var mesh in skin.Meshes)
        {
            if (Suffix(mesh.Material) is not { } suffix)
                continue;
            var piercing = SharedMaterials.IsPiercings(suffix);
            if (!piercing && !SharedMaterials.IsPubes(suffix))
                continue;
            // Each piercing is a submesh of its own; pubes are one style per material.
            var submeshes = model.Submeshes(mesh.MeshIndex);
            var groups = piercing && submeshes > 1 ? Enumerable.Range(0, submeshes).Select(i => new[] { i }).ToArray() : [[]];
            foreach (var group in groups)
            {
                var triangles = model.Triangles(mesh.MeshIndex, group);
                if (triangles.Length == 0)
                    continue;
                var vertices = triangles.Distinct().ToArray();
                var under = Under(points, vertices.Select(vertex => mesh.Positions[vertex]));
                if (under.Count == 0)
                    continue;
                var style = suffix[..suffix.LastIndexOf('.')].ToLowerInvariant();
                var label = piercing ? "Piercings, " + Place(mesh, vertices, legs) : pubeMaterials > 1 ? $"Pubes ({style})" : "Pubes";
                var same = labels.GetValueOrDefault(label);
                labels[label] = same + 1;
                parts.Add(new BodyPart
                {
                    Key = $"{(legs ? "legs" : "body")}/{suffix.ToLowerInvariant()}/{(group.Length == 0 ? 0 : group[0])}",
                    Label = same == 0 ? label : $"{label} {same + 1}",
                    Attribute = AttributeName(piercing ? "piercing_" + Place(mesh, vertices, legs) : style, same),
                    Piercing = piercing, Material = mesh.Material, Mesh = mesh.MeshIndex, Submeshes = group, Triangles = triangles, Skin = under,
                });
            }
        }
        return new BodySize(name, active, model, skin, parts);
    }

    /// <summary>
    /// Each part that sits on the skin of one of the worn models, with the size that fits it best; parts whose skin the gear covers are left out.
    /// Sizes that fit equally well are told apart by their weights, then by which one gives the most parts, then by which one is in use.
    /// </summary>
    public static IReadOnlyList<BodyPartMatch> Find(IReadOnlyList<WornGear> gear, IReadOnlyList<BodySize> sizes)
    {
        var skins = gear.Select(model => new UvIndex(SkinPoints(model.Drawn))).ToList();
        var fits = new Dictionary<string, List<Fit>>();
        var order = new List<string>();
        foreach (var size in sizes)
            foreach (var part in size.Parts)
            {
                if (!fits.TryGetValue(part.Key, out var list))
                {
                    fits[part.Key] = list = [];
                    order.Add(part.Key);
                }
                for (var g = 0; g < gear.Count; g++)
                    if (FitOf(part, size, g, skins[g]) is { } fit)
                        list.Add(fit);
            }

        // The best sizes of each part, on the model that shows the most of its skin.
        var best = new Dictionary<string, List<Fit>>();
        foreach (var key in order)
        {
            if (fits[key].Count == 0)
                continue;
            var most = fits[key].OrderByDescending(fit => MathF.Round(fit.Overlap, 2)).ThenBy(fit => fit.Gap).First().Gear;
            var there = fits[key].Where(fit => fit.Gear == most).ToList();
            var gap = there.Min(fit => fit.Gap + fit.Spread);
            var close = there.Where(fit => fit.Gap + fit.Spread <= gap + SameSkin).ToList();
            var weights = close.Min(fit => fit.WeightGap);
            best[key] = close.Where(fit => fit.WeightGap <= weights + 0.01f).ToList();
        }
        var chosen = new Dictionary<string, Fit>();
        while (chosen.Count < best.Count)
        {
            var open = best.Where(pair => !chosen.ContainsKey(pair.Key)).ToList();
            var size = open.SelectMany(pair => pair.Value.Select(fit => fit.Size)).GroupBy(size => size)
                .OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key.Active).First().Key;
            foreach (var (key, list) in open)
                if (list.FirstOrDefault(fit => ReferenceEquals(fit.Size, size)) is { } fit)
                    chosen[key] = fit;
        }

        var matches = new List<BodyPartMatch>();
        foreach (var key in order)
            if (chosen.TryGetValue(key, out var fit))
            {
                var moves = fit.Gap + fit.Spread <= SameSkin ? null : Moves(fit);
                matches.Add(new BodyPartMatch(fit.Part, fit.Size, fit.Gear, IsPresent(fit, moves, gear), fit.Gap, moves));
            }
        return matches;
    }

    /// <summary> The meshes that add these parts to a model, one per mesh they come from. </summary>
    /// <param name="attributes">Whether each part gets the attribute an on/off option switches.</param>
    public static IReadOnlyList<AddedMesh> Meshes(IEnumerable<BodyPartMatch> parts, bool attributes)
        => [.. parts.GroupBy(match => (match.Size, match.Part.Mesh)).Select(group => new AddedMesh(group.Key.Size.Model, group.Key.Mesh,
            [.. group.Select(match => new AddedPart(match.Part.Submeshes, attributes ? match.Part.Attribute : null, match.Moves))]))];

    /// <param name="Spread">How much further the 95th percentile of the gaps is than their median.</param>
    private sealed record Fit(BodyPart Part, BodySize Size, int Gear, float Overlap, float Gap, float Spread, float WeightGap,
        IReadOnlyList<(Vector3 At, Vector3 Move)> Skin);

    private static Fit? FitOf(BodyPart part, BodySize size, int gear, UvIndex skin)
    {
        var pairs = new List<(SkinPoint Body, SkinPoint Gear)>();
        foreach (var point in part.Skin)
            if (skin.Find(point) is { } found)
                pairs.Add((point, found));
        var overlap = pairs.Count / (float)part.Skin.Count;
        if (overlap < MinOverlap)
            return null;
        var gaps = pairs.Select(pair => Vector3.Distance(pair.Body.Position, pair.Gear.Position)).Order().ToList();
        float median = gaps[gaps.Count / 2], most = gaps[(int)((gaps.Count - 1) * 0.95f)];
        if (most > MaxGap)
            return null;
        // A few hundred points say which weights the gear was made with.
        var step = Math.Max(1, pairs.Count / 200);
        float weights = 0;
        var compared = 0;
        for (var i = 0; i < pairs.Count; i += step, compared++)
            weights += WeightGap(pairs[i].Body, pairs[i].Gear);
        return new Fit(part, size, gear, overlap, median, most - median, weights / compared,
            [.. pairs.Select(pair => (pair.Body.Position, pair.Gear.Position - pair.Body.Position))]);
    }

    /// <summary> How much of the weight two skin points give to different bones, 0 to 1. </summary>
    private static float WeightGap(SkinPoint first, SkinPoint second)
    {
        var bones = new Dictionary<string, float>(StringComparer.Ordinal);
        void Add(SkinPoint point, float sign)
        {
            var mesh = point.Mesh;
            for (var i = point.Vertex * mesh.Influences; i < (point.Vertex + 1) * mesh.Influences; i++)
                if (mesh.BlendWeights[i] > 0 && mesh.BlendIndices[i] < mesh.Bones.Length)
                    bones[mesh.Bones[mesh.BlendIndices[i]]] = bones.GetValueOrDefault(mesh.Bones[mesh.BlendIndices[i]]) + sign * mesh.BlendWeights[i];
        }
        Add(first, 1);
        Add(second, -1);
        return bones.Values.Sum(MathF.Abs) / 2;
    }

    /// <summary>
    /// How far each of the part's vertices moves to follow the skin: as far as the nearest skin did. Each piece of a piercing moves as one, so
    /// metal keeps its shape; pubes follow the skin vertex by vertex.
    /// </summary>
    private static IReadOnlyDictionary<int, Vector3> Moves(Fit fit)
    {
        const int nearest = 6;
        var positions = fit.Size.Skin.Meshes.First(mesh => mesh.MeshIndex == fit.Part.Mesh).Positions;
        var moves = new Dictionary<int, Vector3>();
        var closest = new (float Distance, Vector3 Move)[nearest];
        foreach (var vertex in fit.Part.Triangles.Distinct())
        {
            Array.Fill(closest, (float.MaxValue, Vector3.Zero));
            foreach (var (at, move) in fit.Skin)
            {
                var distance = Vector3.DistanceSquared(positions[vertex], at);
                if (distance >= closest[^1].Distance)
                    continue;
                var place = nearest - 1;
                for (; place > 0 && closest[place - 1].Distance > distance; place--)
                    closest[place] = closest[place - 1];
                closest[place] = (distance, move);
            }
            var sum = Vector3.Zero;
            float total = 0;
            foreach (var (distance, move) in closest)
                if (distance < float.MaxValue)
                {
                    var weight = 1 / (distance + 1e-8f);
                    sum += move * weight;
                    total += weight;
                }
            moves[vertex] = sum / total;
        }
        if (!fit.Part.Piercing)
            return moves;
        foreach (var piece in Pieces(fit.Part.Triangles, positions))
        {
            var mean = piece.Aggregate(Vector3.Zero, (sum, vertex) => sum + moves[vertex]) / piece.Count;
            foreach (var vertex in piece)
                moves[vertex] = mean;
        }
        return moves;
    }

    /// <summary> The connected pieces of a mesh; vertices at the same place, split by a UV seam, belong together. </summary>
    private static IEnumerable<List<int>> Pieces(int[] triangles, Vector3[] positions)
    {
        var parent = new Dictionary<int, int>();
        int Root(int vertex)
        {
            while (parent[vertex] != vertex)
                vertex = parent[vertex] = parent[parent[vertex]];
            return vertex;
        }
        var at = new Dictionary<Vector3, int>();
        foreach (var vertex in triangles.Distinct())
        {
            parent[vertex] = vertex;
            if (at.TryGetValue(positions[vertex], out var other))
                parent[Root(vertex)] = Root(other);
            else
                at[positions[vertex]] = vertex;
        }
        for (var i = 0; i < triangles.Length; i += 3)
        {
            parent[Root(triangles[i])] = Root(triangles[i + 1]);
            parent[Root(triangles[i + 1])] = Root(triangles[i + 2]);
        }
        return [.. parent.Keys.GroupBy(Root).Select(group => group.ToList())];
    }

    /// <summary> Whether worn gear has the part: the same material, with at least half the part's vertices right beside its own. </summary>
    private static bool IsPresent(Fit fit, IReadOnlyDictionary<int, Vector3>? moves, IReadOnlyList<WornGear> gear)
    {
        var suffix = Suffix(fit.Part.Material);
        var own = new PointGrid(PresentReach);
        foreach (var mesh in gear.SelectMany(model => model.All.Meshes))
            if (string.Equals(Suffix(mesh.Material), suffix, StringComparison.OrdinalIgnoreCase))
                foreach (var vertex in mesh.Triangles.Distinct())
                    own.Add(mesh.Positions[vertex]);
        if (own.Count == 0)
            return false;
        var positions = fit.Size.Skin.Meshes.First(mesh => mesh.MeshIndex == fit.Part.Mesh).Positions;
        var vertices = fit.Part.Triangles.Distinct().ToList();
        return vertices.Count(vertex => own.Near(positions[vertex] + (moves?[vertex] ?? Vector3.Zero))) * 2 >= vertices.Count;
    }

    /// <summary> The body skin a model shows. </summary>
    private static List<SkinPoint> SkinPoints(SkinModel model)
    {
        var points = new List<SkinPoint>();
        foreach (var mesh in model.Meshes)
            if (Suffix(mesh.Material) is { } suffix && SharedMaterials.IsSkin(suffix))
                foreach (var vertex in mesh.Triangles.Distinct())
                    points.Add(new SkinPoint(suffix.ToLowerInvariant(), mesh.Uv1[vertex], mesh.Positions[vertex], mesh, vertex));
        return points;
    }

    private static List<SkinPoint> Under(List<SkinPoint> skin, IEnumerable<Vector3> part)
    {
        var grid = new PointGrid(SkinReach);
        foreach (var position in part)
            grid.Add(position);
        return skin.Where(point => grid.Near(point.Position)).ToList();
    }

    /// <summary> The name of a body material after its body code; null for a material of the gear itself. </summary>
    private static string? Suffix(string material)
        => BodyMaterial.Match(material) is { Success: true } match ? match.Groups["suffix"].Value : null;

    /// <summary> Where on the body a piercing sits, by the bones that carry it. </summary>
    private static string Place(SkinMesh mesh, IReadOnlyList<int> vertices, bool legs)
    {
        float chest = 0, belly = 0;
        var centre = Vector3.Zero;
        foreach (var vertex in vertices)
        {
            centre += mesh.Positions[vertex];
            for (var i = vertex * mesh.Influences; i < (vertex + 1) * mesh.Influences; i++)
            {
                if (mesh.BlendWeights[i] <= 0 || mesh.BlendIndices[i] >= mesh.Bones.Length)
                    continue;
                var bone = mesh.Bones[mesh.BlendIndices[i]];
                if (bone.Contains("mune", StringComparison.Ordinal) || bone is "j_sebo_b" or "j_sebo_c")
                    chest += mesh.BlendWeights[i];
                else if (bone is "j_sebo_a" or "j_kosi")
                    belly += mesh.BlendWeights[i];
            }
        }
        var side = centre.X / vertices.Count;
        return (legs ? "hips" : chest >= belly ? "chest" : "belly") + (side > 0.015f ? " left" : side < -0.015f ? " right" : string.Empty);
    }

    /// <summary> An atrx_ attribute name, which can only have lowercase letters, digits and underscores, 30 at most. </summary>
    private static string AttributeName(string name, int same)
    {
        var number = same == 0 ? string.Empty : $"_{same + 1}";
        var text = "atrx_" + Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        return text[..Math.Min(text.Length, 30 - number.Length)] + number;
    }

    /// <summary> Skin points by UV. UVs repeat every 1, so only their fractions count. </summary>
    private sealed class UvIndex
    {
        private const float Cell = 0.001f;
        private readonly Dictionary<(string, int, int), List<SkinPoint>> _cells = [];

        public UvIndex(IEnumerable<SkinPoint> points)
        {
            foreach (var point in points)
            {
                var uv = Fraction(point.Uv);
                var key = (point.Suffix, (int)(uv.X / Cell), (int)(uv.Y / Cell));
                if (!_cells.TryGetValue(key, out var list))
                    _cells[key] = list = [];
                list.Add(point);
            }
        }

        /// <summary> The nearest point with the same UV, or null when the skin isn't there. </summary>
        public SkinPoint? Find(SkinPoint point)
        {
            var uv = Fraction(point.Uv);
            int x = (int)(uv.X / Cell), y = (int)(uv.Y / Cell);
            SkinPoint? found = null;
            var nearest = MaxMove;
            for (var u = x - 1; u <= x + 1; u++)
                for (var v = y - 1; v <= y + 1; v++)
                    if (_cells.TryGetValue((point.Suffix, u, v), out var list))
                        foreach (var candidate in list)
                        {
                            var off = Vector2.Abs(Fraction(candidate.Uv) - uv);
                            var distance = Vector3.Distance(candidate.Position, point.Position);
                            if (off.X > UvTolerance || off.Y > UvTolerance || distance >= nearest)
                                continue;
                            nearest = distance;
                            found = candidate;
                        }
            return found;
        }

        private static Vector2 Fraction(Vector2 uv) => new(uv.X - MathF.Floor(uv.X), uv.Y - MathF.Floor(uv.Y));
    }

    /// <summary> Points by place, to ask whether any lies within reach. </summary>
    private sealed class PointGrid(float reach)
    {
        private readonly Dictionary<(int, int, int), List<Vector3>> _cells = [];
        private readonly HashSet<Vector3> _known = [];

        public int Count => _known.Count;

        public void Add(Vector3 point)
        {
            if (!_known.Add(point))
                return;
            var key = Key(point);
            if (!_cells.TryGetValue(key, out var list))
                _cells[key] = list = [];
            list.Add(point);
        }

        public bool Near(Vector3 point)
        {
            var (x, y, z) = Key(point);
            for (var i = x - 1; i <= x + 1; i++)
                for (var j = y - 1; j <= y + 1; j++)
                    for (var k = z - 1; k <= z + 1; k++)
                        if (_cells.TryGetValue((i, j, k), out var list) && list.Any(other => Vector3.DistanceSquared(other, point) <= reach * reach))
                            return true;
            return false;
        }

        private (int, int, int) Key(Vector3 point)
            => ((int)MathF.Floor(point.X / reach), (int)MathF.Floor(point.Y / reach), (int)MathF.Floor(point.Z / reach));
    }
}
