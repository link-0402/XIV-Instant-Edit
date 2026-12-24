using System.Numerics;
using InstantEdit.Services.Materials;

namespace InstantEdit.Services.ModelParts;

/// <summary> A line of an outline, in the world. </summary>
internal readonly record struct OutlineLine(Vector3 From, Vector3 To);

/// <summary> The outline of a part in any pose: its open borders, and the edges where it turns away from the camera. </summary>
internal sealed class ModelPartsOutline
{
    /// <summary> More lines than this are thinned out: ImGui draws each one. </summary>
    public const int MaxLines = 2500;

    private readonly int[] _corners;
    // The triangles on both sides of each edge; the second is -1 at an open border.
    private readonly List<(int From, int To, int First, int Second)> _edges = [];

    /// <param name="positions">The mesh's vertices as the model has them.</param>
    /// <param name="corners">The part's triangles, three of those vertices each.</param>
    public ModelPartsOutline(Vector3[] positions, int[] corners)
    {
        _corners = corners;
        // A UV seam splits vertices that sit on the same spot: without joining them every seam would be a border.
        var spots = new Dictionary<Vector3, int>();
        var edges = new Dictionary<(int, int), int>();
        for (var i = 0; i + 2 < corners.Length; i += 3)
            for (var side = 0; side < 3; side++)
            {
                var (from, to) = (corners[i + side], corners[i + (side + 1) % 3]);
                var (a, b) = (Spot(from), Spot(to));
                if (a == b)
                    continue;
                var key = a < b ? (a, b) : (b, a);
                if (!edges.TryGetValue(key, out var known))
                {
                    edges[key] = _edges.Count;
                    _edges.Add((from, to, i / 3, -1));
                }
                else if (_edges[known].Second < 0)
                    _edges[known] = _edges[known] with { Second = i / 3 };
            }

        int Spot(int vertex)
        {
            var position = positions[vertex];
            if (!spots.TryGetValue(position, out var spot))
                spots[position] = spot = spots.Count;
            return spot;
        }
    }

    /// <summary> The outline seen from <paramref name="eye"/>. </summary>
    /// <param name="posed">The mesh's vertices where the pose puts them.</param>
    public List<OutlineLine> Lines(Vector3[] posed, Vector3 eye)
    {
        var towards = new bool[_corners.Length / 3];
        for (var i = 0; i < towards.Length; i++)
        {
            var a = posed[_corners[i * 3]];
            towards[i] = Vector3.Dot(Vector3.Cross(posed[_corners[i * 3 + 1]] - a, posed[_corners[i * 3 + 2]] - a), eye - a) > 0;
        }
        var lines = new List<OutlineLine>();
        foreach (var (from, to, first, second) in _edges)
            // A vertex without weights has no place in the world.
            if ((second < 0 || towards[first] != towards[second]) && float.IsFinite((posed[from] + posed[to]).LengthSquared()))
                lines.Add(new OutlineLine(posed[from], posed[to]));
        if (lines.Count <= MaxLines)
            return lines;
        var step = (float)lines.Count / MaxLines;
        return [.. Enumerable.Range(0, MaxLines).Select(i => lines[(int)(i * step)])];
    }

    /// <summary> The part the ray hits first, or null. </summary>
    /// <param name="parts">The parts to look at, with their triangles.</param>
    /// <param name="posed">The posed vertices of a part's mesh; null when the mesh isn't there.</param>
    public static DraftPart? Hit(IEnumerable<(DraftPart Part, int[] Corners)> parts, Func<DraftPart, Vector3[]?> posed, Vector3 origin, Vector3 direction)
    {
        DraftPart? hit = null;
        var nearest = float.MaxValue;
        foreach (var (part, corners) in parts)
        {
            if (posed(part) is not { } places)
                continue;
            for (var i = 0; i + 2 < corners.Length; i += 3)
                if (PickMath.Hit(origin, direction, places[corners[i]], places[corners[i + 1]], places[corners[i + 2]], out var distance, out _) && distance < nearest)
                    (hit, nearest) = (part, distance);
        }
        return hit;
    }
}
