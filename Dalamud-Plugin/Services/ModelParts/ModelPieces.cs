using System.Numerics;
using System.Text.RegularExpressions;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.ModelParts;

/// <summary> The loose pieces of a model's parts: what a split makes, and what finds the same part in another size or race of the item. </summary>
internal static partial class ModelPieces
{
    /// <summary> A split makes no more parts than this; the smallest pieces past it stay with the nearest larger one. </summary>
    public const int MaxPieces = 24;

    /// <summary> More pairs of alike pieces than this (a mail shirt's rings) take too long to sort out. </summary>
    private const int MaxPairs = 1_000_000;

    /// <summary> How far apart the middles of two pieces' UVs may be for them to be the same piece in two sizes. </summary>
    private const float UvTolerance = 0.002f;

    /// <summary> The triangles of each loose piece, the largest piece first. Vertices at the same place hold triangles together, as UV seams double them. </summary>
    public static List<int[]> Loose(ModelMeshPart mesh, int[] corners)
    {
        var places = new Dictionary<Vector3, int>();
        var parent = new List<int>();
        int Find(int node)
        {
            while (parent[node] != node)
                node = parent[node] = parent[parent[node]];
            return node;
        }
        int Place(int vertex)
        {
            if (!places.TryGetValue(mesh.Positions[vertex], out var place))
            {
                places[mesh.Positions[vertex]] = place = parent.Count;
                parent.Add(place);
            }
            return place;
        }
        var first = new int[corners.Length / 3];
        for (var triangle = 0; triangle < first.Length; triangle++)
        {
            first[triangle] = Place(corners[triangle * 3]);
            for (var corner = 1; corner < 3; corner++)
                parent[Find(Place(corners[triangle * 3 + corner]))] = Find(first[triangle]);
        }
        return [.. Enumerable.Range(0, first.Length).GroupBy(triangle => Find(first[triangle])).Select(group => group.ToArray())
            .OrderByDescending(piece => piece.Length).ThenBy(piece => piece[0])];
    }

    /// <summary> The parts a split makes: the loose pieces, with those past <see cref="MaxPieces"/> added to the piece they are nearest to. </summary>
    public static List<int[]> Split(ModelMeshPart mesh, int[] corners)
    {
        var pieces = Loose(mesh, corners);
        if (pieces.Count <= MaxPieces)
            return pieces;
        var kept = pieces.Take(MaxPieces).Select(piece => piece.ToList()).ToList();
        foreach (var piece in pieces.Skip(MaxPieces))
        {
            var middle = Middle(mesh, corners, piece);
            var nearest = Enumerable.Range(0, MaxPieces).MinBy(i => pieces[i].Min(triangle => Vector3.DistanceSquared(middle, mesh.Positions[corners[triangle * 3]])));
            kept[nearest].AddRange(piece);
        }
        return [.. kept.Select(piece => piece.Order().ToArray())];
    }

    private static Vector3 Middle(ModelMeshPart mesh, int[] corners, int[] piece)
        => piece.Aggregate(Vector3.Zero, (sum, triangle) => sum + mesh.Positions[corners[triangle * 3]]) / piece.Length;

    /// <summary> A loose piece of a part, with what the same piece has in common with it in another size. </summary>
    private sealed record Piece(ModelPart Part, int[] Triangles, string Material, Vector2 Uv, Vector3 Middle);

    private static List<Piece> All(ModelPartsFile file)
        => [.. file.Parts.Where(part => part.Triangles > 0).SelectMany(part =>
        {
            var mesh = file.Geometry(part.Mesh);
            // Each race's files name their own race in the material.
            var material = RaceCode().Replace(part.Material, "c");
            return Loose(mesh, part.Corners).Select(piece => new Piece(part, piece, material,
                piece.Aggregate(Vector2.Zero, (sum, triangle) => sum + mesh.Uvs[part.Corners[triangle * 3]] + mesh.Uvs[part.Corners[triangle * 3 + 1]] + mesh.Uvs[part.Corners[triangle * 3 + 2]])
                / (piece.Length * 3), Middle(mesh, part.Corners, piece)));
        })];

    [GeneratedRegex(@"c\d{4}(?=[a-z]\d{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RaceCode();

    /// <summary> What an edit does to a piece. </summary>
    private sealed record Change(bool Removed, string Added, string Dropped)
    {
        public static readonly Change None = new(false, string.Empty, string.Empty);
    }

    /// <summary>
    /// The same edit for another file of the item (another size or race): each piece the edit changes is found there by its material, its
    /// triangle count and its UVs, and by its place when several are alike. Null when one of them isn't there, or nothing changes.
    /// </summary>
    /// <param name="source">The edited file as it was.</param>
    /// <param name="parts">The parts it is written with.</param>
    public static List<ModelPartWrite>? Same(ModelPartsFile source, IReadOnlyList<ModelPartWrite> parts, ModelPartsFile other)
    {
        var changes = All(source).Select(piece => (Piece: piece, Change: ChangeOf(piece, parts))).ToList();
        if (changes.All(item => item.Change == Change.None))
            return null;
        var free = All(other);
        var found = new Dictionary<Piece, Change>();
        // Pieces that are alike (a left and a right buckle) are matched together, so an untouched one takes its own place first when it is nearer.
        foreach (var alike in changes.GroupBy(item => (item.Piece.Material, item.Piece.Triangles.Length)))
        {
            if (alike.All(item => item.Change == Change.None))
                continue;
            var candidates = free.Where(piece => piece.Material == alike.Key.Material && piece.Triangles.Length == alike.Key.Length).ToList();
            if ((long)alike.Count() * candidates.Count > MaxPairs)
                return null;
            var pairs = alike.SelectMany(item => candidates.Where(piece => Vector2.Distance(piece.Uv, item.Piece.Uv) <= UvTolerance)
                .Select(piece => (item.Piece, item.Change, Match: piece))).OrderBy(pair => Vector3.DistanceSquared(pair.Piece.Middle, pair.Match.Middle)).ToList();
            var done = new HashSet<Piece>();
            foreach (var (piece, change, match) in pairs)
                if (!done.Contains(piece) && !found.ContainsKey(match))
                {
                    done.Add(piece);
                    found[match] = change;
                }
            if (alike.Any(item => item.Change != Change.None && !done.Contains(item.Piece)))
                return null;
        }

        var result = new List<ModelPartWrite>();
        foreach (var part in other.Parts)
        {
            var pieces = free.Where(piece => ReferenceEquals(piece.Part, part)).GroupBy(piece => found.GetValueOrDefault(piece, Change.None)).ToList();
            if (pieces.Count == 0)
                result.Add(new ModelPartWrite(part.Mesh, part.Number, null, part.Attributes));
            foreach (var group in pieces.Where(group => !group.Key.Removed).OrderBy(group => group.Min(piece => piece.Triangles[0])))
                result.Add(new ModelPartWrite(part.Mesh, part.Number, pieces.Count == 1 ? null : [.. group.SelectMany(piece => piece.Triangles).Order()],
                    [.. part.Attributes.Except(Tags(group.Key.Dropped)).Union(Tags(group.Key.Added))]));
        }
        return result;
    }

    private static string[] Tags(string joined) => joined.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static Change ChangeOf(Piece piece, IReadOnlyList<ModelPartWrite> parts)
    {
        var write = parts.FirstOrDefault(part => part.Mesh == piece.Part.Mesh && part.Number == piece.Part.Number && (part.Triangles?.Contains(piece.Triangles[0]) ?? true));
        return write == null
            ? new Change(true, string.Empty, string.Empty)
            : new Change(false, Joined(write.Attributes.Except(piece.Part.Attributes)), Joined(piece.Part.Attributes.Except(write.Attributes)));

        static string Joined(IEnumerable<string> tags) => string.Join(',', tags.Order(StringComparer.Ordinal));
    }
}
