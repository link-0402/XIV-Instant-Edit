using System.Numerics;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>Where a point lies against a surface: in front, behind, or among neighbours that disagree (two-sided cloth, layered gear).</summary>
internal enum ClipContact : byte
{
    Outside,
    Inside,
    Unsure,
}

/// <summary>
/// A query against a <see cref="ClipSurface"/>: how far it lies behind the surface along <paramref name="Normal"/> (negative in
/// front; 0 and no normal when unsure), and the caller's index of the nearest point, -1 with no point within reach.
/// </summary>
internal readonly record struct ClipHit(ClipContact Contact, float Depth, Vector3 Normal, int Nearest);

/// <summary>
/// Posed obstacle points with outward normals, on a uniform grid for nearest-neighbour queries. A query takes its <see cref="K"/>
/// nearest points within <see cref="Radius"/>: unsure when fewer than <see cref="K"/> lie there, or their normals disagree (mean resultant length under
/// <see cref="Agreement"/>), inside when more than half face away from it, its depth along their inverse-distance weighted
/// normal from their weighted place. Points without a normal are left out. Reuses its arrays from build to build. Pure.
/// </summary>
internal sealed class ClipSurface
{
    public const int K = 8;
    public const float Radius = .10f, Agreement = .5f, Cell = .05f;

    // Cells either side of the query's that a search within Radius can reach.
    private static readonly int Around = (int)MathF.Ceiling(Radius / Cell);

    // The kept points in bucket order: place, unit normal, grid cell and the caller's index.
    private Vector3[] points = [];
    private Vector3[] normals = [];
    private (int X, int Y, int Z)[] cells = [];
    private int[] source = [];
    // Bucket b holds kept points starts[b] to starts[b + 1], in the caller's order. Over a box of at most MostDense cells each cell is its own
    // bucket (dense); past it, buckets hash cells, so a bucket may hold several cells.
    private int[] starts = [];
    private int[] cursor = [];
    private int[] keys = [];
    private int mask;
    private bool built, dense;
    private (int X, int Y, int Z) origin, extent;

    // The most cells a dense table takes: 5 cm cells over a box of about 5 m a side.
    private const long MostDense = 1 << 20;

    /// <summary>Takes <paramref name="points"/> with their <paramref name="normals"/> as the surface, replacing what was there.</summary>
    public void Build(ReadOnlySpan<Vector3> points, ReadOnlySpan<Vector3> normals)
    {
        if (normals.Length != points.Length)
            throw new ArgumentException("Every point needs a normal.");
        Grow(ref keys, points.Length);
        var kept = 0;
        for (var p = 0; p < points.Length; p++)
        {
            var normal = normals[p];
            keys[p] = -1;
            if (normal.LengthSquared() > 1e-12f && Finite(normal) && Finite(points[p]))
            {
                keys[p] = 0;
                kept++;
            }
        }
        built = true;
        var (low, high) = ((int.MaxValue, int.MaxValue, int.MaxValue), (int.MinValue, int.MinValue, int.MinValue));
        for (var p = 0; p < points.Length; p++)
            if (keys[p] >= 0)
            {
                var cell = CellOf(points[p]);
                low = (Math.Min(low.Item1, cell.X), Math.Min(low.Item2, cell.Y), Math.Min(low.Item3, cell.Z));
                high = (Math.Max(high.Item1, cell.X), Math.Max(high.Item2, cell.Y), Math.Max(high.Item3, cell.Z));
            }
        var cellCount = kept == 0 ? 0 : ((long)high.Item1 - low.Item1 + 1) * ((long)high.Item2 - low.Item2 + 1) * ((long)high.Item3 - low.Item3 + 1);
        // Dense only where its table isn't much larger than the points: clearing and summing it is paid on every build.
        dense = kept > 0 && cellCount <= MostDense && cellCount <= 8L * kept;
        var size = 16;
        if (dense)
        {
            origin = low;
            extent = (high.Item1 - low.Item1 + 1, high.Item2 - low.Item2 + 1, high.Item3 - low.Item3 + 1);
            size = (int)cellCount;
        }
        else
            while (size < 2 * kept)
                size *= 2;
        mask = size - 1;
        Grow(ref starts, size + 1);
        Grow(ref cursor, size + 1);
        Grow(ref this.points, kept);
        Grow(ref this.normals, kept);
        Grow(ref cells, kept);
        Grow(ref source, kept);
        Array.Clear(starts, 0, size + 1);
        for (var p = 0; p < points.Length; p++)
            if (keys[p] >= 0)
            {
                keys[p] = Key(CellOf(points[p]));
                starts[keys[p] + 1]++;
            }
        for (var b = 0; b < size; b++)
            starts[b + 1] += starts[b];
        Array.Copy(starts, cursor, size + 1);
        for (var p = 0; p < points.Length; p++)
        {
            if (keys[p] < 0)
                continue;
            var at = cursor[keys[p]]++;
            this.points[at] = points[p];
            this.normals[at] = Vector3.Normalize(normals[p]);
            cells[at] = CellOf(points[p]);
            source[at] = p;
        }
    }

    /// <summary>Where <paramref name="query"/> lies against the surface.</summary>
    public ClipHit Probe(Vector3 query)
    {
        var outside = new ClipHit(ClipContact.Outside, 0, Vector3.Zero, -1);
        if (!Finite(query) || !built)
            return outside;

        // The K nearest within Radius, nearest first.
        Span<int> near = stackalloc int[K];
        Span<float> far = stackalloc float[K];
        var found = 0;
        var centre = CellOf(query);
        // Shell by shell outward from the query's cell (the cells s away, s from 0 to Around), until no cell left can hold a point
        // within Radius or nearer than the K-th held: the point beyond is then one the search would drop anyway.
        var inside = MathF.Min(MathF.Min(MathF.Min(query.X - centre.X * Cell, (centre.X + 1) * Cell - query.X),
                MathF.Min(query.Y - centre.Y * Cell, (centre.Y + 1) * Cell - query.Y)),
            MathF.Min(query.Z - centre.Z * Cell, (centre.Z + 1) * Cell - query.Z));
        // Per axis, how far the query lies from each cell's slab, squared: a cell whose sum is past Radius, or no nearer than the K-th held,
        // has no point the search would keep.
        Span<float> gx = stackalloc float[2 * Around + 1], gy = stackalloc float[2 * Around + 1], gz = stackalloc float[2 * Around + 1];
        for (var o = -Around; o <= Around; o++)
        {
            gx[o + Around] = Gap(query.X, centre.X + o);
            gy[o + Around] = Gap(query.Y, centre.Y + o);
            gz[o + Around] = Gap(query.Z, centre.Z + o);
        }
        for (var s = 0; s <= Around; s++)
        {
            if (s > 0)
            {
                // The nearest a point in this shell or past it can be: out of the block of cells within s - 1, less some room for rounding.
                var least = inside + (s - 1) * Cell - Room;
                if (least > Radius || found == K && least > 0 && least * least >= far[K - 1])
                    break;
            }
            for (var x = -s; x <= s; x++)
                for (var y = -s; y <= s; y++)
                {
                    // Off the shell's x and y faces only its z faces are on the shell.
                    var step = s == 0 || Math.Abs(x) == s || Math.Abs(y) == s ? 1 : 2 * s;
                    var across = gx[x + Around] + gy[y + Around];
                    if (across > Radius * Radius)
                        continue;
                    for (var z = -s; z <= s; z += step)
                    {
                        var bound = across + gz[z + Around];
                        if (bound > Radius * Radius || found == K && bound >= far[K - 1])
                            continue;
                        Scan((centre.X + x, centre.Y + y, centre.Z + z), query, near, far, ref found);
                    }
                }
        }
        if (found == 0)
            return outside;

        var nearest = source[near[0]];
        // Fewer than K within Radius: a point or two at the edge of a sparse patch, drifting in and out of reach from sample to sample,
        // would call the query up to Radius deep. A real contact has all K within a few centimetres.
        if (found < K)
            return new ClipHit(ClipContact.Unsure, 0, Vector3.Zero, nearest);
        var resultant = Vector3.Zero;
        var (place, normal, total) = (Vector3.Zero, Vector3.Zero, 0f);
        var away = 0;
        for (var k = 0; k < found; k++)
        {
            var i = near[k];
            var weight = 1 / MathF.Max(MathF.Sqrt(far[k]), 1e-4f);
            resultant += normals[i];
            place += points[i] * weight;
            normal += normals[i] * weight;
            total += weight;
            if (Vector3.Dot(normals[i], query - points[i]) < 0)
                away++;
        }
        if (resultant.Length() / found < Agreement || normal.LengthSquared() < 1e-12f)
            return new ClipHit(ClipContact.Unsure, 0, Vector3.Zero, nearest);
        normal = Vector3.Normalize(normal);
        var depth = Vector3.Dot(place / total - query, normal);
        return new ClipHit(2 * away > found ? ClipContact.Inside : ClipContact.Outside, depth, normal, nearest);
    }

    // How much a shell's nearest possible distance is shortened, so float rounding never ends the search before a point it would keep.
    private const float Room = 1e-4f;

    /// <summary>How far <paramref name="value"/> lies outside cell <paramref name="cell"/> along one axis, less Room, at least 0, squared.</summary>
    private static float Gap(float value, int cell)
    {
        var gap = MathF.Max(0, MathF.Max(cell * Cell - value, value - (cell + 1) * Cell) - Room);
        return gap * gap;
    }

    /// <summary>Takes the points of <paramref name="cell"/> within Radius into the K nearest held, nearest first.</summary>
    private void Scan((int X, int Y, int Z) cell, Vector3 query, Span<int> near, Span<float> far, ref int found)
    {
        var bucket = Key(cell);
        if (bucket < 0)
            return;
        for (var i = starts[bucket]; i < starts[bucket + 1]; i++)
        {
            if (!dense && cells[i] != cell)
                continue;
            var d = Vector3.DistanceSquared(points[i], query);
            if (d > Radius * Radius || found == K && d >= far[K - 1])
                continue;
            var at = Math.Min(found, K - 1);
            while (at > 0 && far[at - 1] > d)
            {
                near[at] = near[at - 1];
                far[at] = far[at - 1];
                at--;
            }
            near[at] = i;
            far[at] = d;
            found = Math.Min(found + 1, K);
        }
    }

    private static (int X, int Y, int Z) CellOf(Vector3 at) =>
        ((int)MathF.Floor(at.X / Cell), (int)MathF.Floor(at.Y / Cell), (int)MathF.Floor(at.Z / Cell));

    /// <summary>A cell's bucket: its place in the dense table (-1 off the box), else its hash.</summary>
    private int Key((int X, int Y, int Z) cell)
    {
        if (!dense)
            return Bucket(cell);
        var (x, y, z) = (cell.X - origin.X, cell.Y - origin.Y, cell.Z - origin.Z);
        return x < 0 || y < 0 || z < 0 || x >= extent.X || y >= extent.Y || z >= extent.Z ? -1 : (x * extent.Y + y) * extent.Z + z;
    }

    private int Bucket((int X, int Y, int Z) cell) => unchecked(cell.X * 73856093 ^ cell.Y * 19349663 ^ cell.Z * 83492791) & mask;

    private static void Grow<T>(ref T[] array, int length)
    {
        if (array.Length < length)
            array = new T[length];
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
