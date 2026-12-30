using System.Numerics;

namespace InstantEdit.Services.Materials;

/// <summary>
/// Groups the colours of a diffuse texture loosely into parts: a port of Resurface's <c>texture_classes</c> (indexmap.py)
/// and its helpers, with the same names (<see cref="MergeShading"/> replaces its <c>merge_gradients</c>). Texel arrays are flat (<c>y * width + x</c>); neighbours wrap at the texture edges.
/// </summary>
internal static class DiffuseGrouping
{
    internal const int MaxClasses = 31;

    internal static double MinArea(float detail) => Math.Max(4.0 * detail * detail, 4.0);

    private static readonly (int Dy, int Dx)[] N4 = [(0, 1), (1, 0), (0, -1), (-1, 0)];
    private static readonly (int Dy, int Dx)[] N8 = [(0, 1), (1, 0), (0, -1), (-1, 0), (1, 1), (1, -1), (-1, 1), (-1, -1)];

    /// <summary>
    /// Material classes of the texels in use. <paramref name="lab"/> holds the L*a*b* colour of every texel, <paramref name="domain"/>
    /// the texture island (-1: unused) and <paramref name="solid"/> the texels that are not see-through. <paramref name="tolerance"/>
    /// (delta E) is the smallest colour difference that keeps two classes apart; regions smaller than about <paramref name="detail"/>
    /// texels across join their surroundings. <paramref name="patches"/> holds the original connected regions before
    /// merging shading, if there were multiple classes. Returns the class per texel (-1 where unused) and the mean L*a*b* colour per class.
    /// </summary>
    internal static (int[] Class, Vector3[] MeanLab) Classes(Vector3[] lab, bool[] solid, int[] domain, int width, int height, float tolerance,
        out (int[] Region, int[] Area) patches, float detail = 2f, int maxClasses = MaxClasses)
    {
        patches = ([], []);
        var size = width * height;
        var cls = new int[size];
        Array.Fill(cls, -1);
        var mask = new bool[size];
        var used = 0;
        for (var i = 0; i < size; i++)
            if (mask[i] = domain[i] >= 0)
                used++;
        if (used == 0)
            return (cls, []);
        var solidMask = new bool[size];
        var solidCount = 0;
        for (var i = 0; i < size; i++)
            if (solidMask[i] = mask[i] && solid[i])
                solidCount++;
        if (solidCount < 0.05 * used)
        {
            solidMask = (bool[])mask.Clone();
            solidCount = used;
        }

        var f0 = SmoothColors(lab, solidMask, domain, width, height, 1, 2f * tolerance, 2); // grain evened out, edges kept
        var r = Math.Max((int)Math.Round(detail / 2.0), 1);
        var f = r > 1 ? SmoothColors(f0, solidMask, domain, width, height, r, 2f * tolerance, 2) : f0;
        var solidIndex = new int[solidCount];
        var x = new Vector3[solidCount];
        for (int i = 0, j = 0; i < size; i++)
        {
            if (!solidMask[i])
                continue;
            solidIndex[j] = i;
            x[j++] = f[i];
        }

        var c = KMeans(x, 40);
        var wk = new double[c.Length];
        foreach (var k0 in Nearest(x, c, 1).Index)
            wk[k0]++;
        var grp = WardMerge(c, wk, tolerance, maxClasses);
        var n = grp.Max() + 1;
        var centres = new Vector3[n];
        var sum = new double[n * 3];
        var weight = new double[n];
        for (var i = 0; i < c.Length; i++)
        {
            sum[grp[i] * 3] += c[i].X * wk[i];
            sum[grp[i] * 3 + 1] += c[i].Y * wk[i];
            sum[grp[i] * 3 + 2] += c[i].Z * wk[i];
            weight[grp[i]] += wk[i];
        }
        for (var g = 0; g < n; g++)
        {
            var w = Math.Max(weight[g], 1e-12);
            centres[g] = new Vector3((float)(sum[g * 3] / w), (float)(sum[g * 3 + 1] / w), (float)(sum[g * 3 + 2] / w));
        }

        var (cand, dist, kc) = Nearest(x, centres, 3);
        for (var j = 0; j < solidCount; j++)
            cls[solidIndex[j]] = cand[j * kc];
        if (n > 1)
        {
            for (var j = 0; j < dist.Length; j++)
                dist[j] /= tolerance;
            cls = PottsSmooth(cls, solidIndex, cand, dist, kc, domain, f0, width, height, 1f, tolerance / 2f);
        }
        var minArea = MinArea(detail);
        var radius = Math.Max((int)Math.Round(detail / 4.0), 1);
        cls = AbsorbSmall(cls, domain, width, height, minArea, radius, colours: f0);
        if (n > 1)
        {
            patches = TexelComponents(cls, domain, width, height);
            cls = MergeShading(cls, domain, width, height, lab, tolerance, c, patches);
            cls = AbsorbSmall(cls, domain, width, height, minArea, radius, colours: f0);
            // MergeShading fits the assembled surfaces to the original k-means palette. Merge the colours
            // that are now alike using the same tolerance as the first pass.
            n = c.Length;
            var (means, cnt) = ClassMeans(cls, f, n);
            var live = new List<int>();
            // A tiny island may have no neighbour for AbsorbSmall. If its entire class is below the
            // same detail limit, let FillPatches and the nearest-colour pass below give it an existing class.
            var floor = cnt.Max() >= minArea ? minArea : 1;
            for (var g = 0; g < n; g++)
                if (cnt[g] >= floor)
                    live.Add(g);
            var merged = WardMerge(live.Select(g => means[g]).ToArray(), live.Select(g => cnt[g]).ToArray(), tolerance, maxClasses);
            var g2 = new int[n];
            Array.Fill(g2, -1);
            for (var j = 0; j < live.Count; j++)
                g2[live[j]] = merged[j];
            for (var i = 0; i < size; i++)
                if (cls[i] >= 0)
                    cls[i] = g2[cls[i]];
        }

        // see-through texels: the class around them; islands without solid texels: nearest colour
        cls = FillPatches(cls, mask, domain, width, height);
        n = cls.Max() + 1;
        var solidCls = new int[size];
        for (var i = 0; i < size; i++)
            solidCls[i] = solidMask[i] ? cls[i] : -1;
        var (meanLab, counts) = ClassMeans(solidCls, lab, Math.Max(n, 1));
        var rest = new List<int>();
        for (var i = 0; i < size; i++)
            if (mask[i] && cls[i] < 0)
                rest.Add(i);
        if (rest.Count > 0)
        {
            if (n == 0)
            {
                foreach (var i in rest)
                    cls[i] = 0;
                n = 1;
                (meanLab, counts) = ClassMeans(cls, lab, 1);
            }
            else
            {
                var near = Nearest(rest.Select(i => lab[i]).ToArray(), meanLab, 1).Index;
                for (var j = 0; j < rest.Count; j++)
                    cls[rest[j]] = near[j];
            }
        }
        if (counts.Any(v => v == 0)) // classes seen only through see-through texels
        {
            var alt = ClassMeans(cls, lab, n).Means;
            for (var g = 0; g < n; g++)
                if (counts[g] == 0)
                    meanLab[g] = alt[g];
        }
        return (cls, meanLab);
    }

    /// <summary> Agglomerative (Ward) clustering of weighted points: the cheapest merge first while the two centres are closer than
    /// <paramref name="tol"/>, then on until at most <paramref name="maxK"/> clusters are left. With <paramref name="tier"/>, two clusters of
    /// different tiers merge only when no two clusters of one tier can. Returns the cluster (0 to k-1) of every point. </summary>
    internal static int[] WardMerge(Vector3[] points, double[] weights, double tol, int maxK, int[]? tier = null)
    {
        var n = points.Length;
        if (n == 0)
            return [];
        var c = new double[n * 3];
        var w = new double[n];
        for (var i = 0; i < n; i++)
        {
            c[i * 3] = points[i].X;
            c[i * 3 + 1] = points[i].Y;
            c[i * 3 + 2] = points[i].Z;
            w[i] = Math.Max(weights[i], 1e-12);
        }
        maxK = Math.Max(maxK, 1);
        var tol2 = tol * tol;
        var grp = new int[n];
        var live = new bool[n];
        for (var i = 0; i < n; i++)
        {
            grp[i] = i;
            live[i] = true;
        }
        var d2 = new double[n * n];
        var cost = new double[n * n];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
            {
                var dd = Dist2(c, i, j);
                d2[i * n + j] = dd;
                cost[i * n + j] = i == j ? double.PositiveInfinity : w[i] * w[j] / (w[i] + w[j]) * dd;
            }

        var alive = n;
        while (alive > 1)
        {
            var best = -1;
            var bestCost = double.PositiveInfinity;
            if (alive <= maxK && !(tol2 > 0))
                break;
            // a merged cluster keeps the tier of its first index; a pair across tiers only when no pair within a tier may merge
            for (var pass = tier == null ? 1 : 0; pass < 2 && best < 0; pass++)
                for (var k = 0; k < n * n; k++)
                    if (cost[k] < bestCost && (alive > maxK || d2[k] < tol2) && (pass == 1 || tier![k / n] == tier[k % n]))
                    {
                        bestCost = cost[k];
                        best = k;
                    }
            if (best < 0)
                break;
            var (bi, bj) = (best / n, best % n);
            if (alive <= maxK && d2[best] >= tol2)
                break;
            for (var a = 0; a < 3; a++)
                c[bi * 3 + a] = (c[bi * 3 + a] * w[bi] + c[bj * 3 + a] * w[bj]) / (w[bi] + w[bj]);
            w[bi] += w[bj];
            live[bj] = false;
            for (var i = 0; i < n; i++)
                if (grp[i] == bj)
                    grp[i] = bi;
            alive--;
            for (var t = 0; t < n; t++)
            {
                var dd = Dist2(c, t, bi);
                var cc = !live[t] || t == bi ? double.PositiveInfinity : w[t] * w[bi] / (w[t] + w[bi]) * dd;
                d2[bi * n + t] = d2[t * n + bi] = dd;
                cost[bi * n + t] = cost[t * n + bi] = cc;
                cost[bj * n + t] = cost[t * n + bj] = double.PositiveInfinity;
            }
        }
        return Relabel(grp);
    }

    /// <summary> Indices and distances (flat, <c>k</c> per row) of the <c>k</c> nearest centres to every point, nearest first. </summary>
    internal static (int[] Index, float[] Dist, int K) Nearest(Vector3[] x, Vector3[] centres, int k)
    {
        k = Math.Max(Math.Min(k, centres.Length), 1);
        var index = new int[x.Length * k];
        var dist = new float[x.Length * k];
        Span<double> bestD = stackalloc double[k];
        Span<int> bestI = stackalloc int[k];
        for (var p = 0; p < x.Length; p++)
        {
            var filled = 0;
            for (var ci = 0; ci < centres.Length; ci++)
            {
                double dx = x[p].X - centres[ci].X, dy = x[p].Y - centres[ci].Y, dz = x[p].Z - centres[ci].Z;
                var d = dx * dx + dy * dy + dz * dz;
                if (filled == k && d >= bestD[k - 1])
                    continue;
                var at = filled < k ? filled++ : k - 1;
                while (at > 0 && bestD[at - 1] > d)
                {
                    bestD[at] = bestD[at - 1];
                    bestI[at] = bestI[at - 1];
                    at--;
                }
                bestD[at] = d;
                bestI[at] = ci;
            }
            for (var j = 0; j < k; j++)
            {
                index[p * k + j] = bestI[j];
                dist[p * k + j] = (float)Math.Sqrt(bestD[j]);
            }
        }
        return (index, dist, k);
    }

    /// <summary> k-means++ centres of the points, fitted on a fixed random sample of at most <paramref name="sample"/> points
    /// (the same input always gives the same centres). </summary>
    internal static Vector3[] KMeans(Vector3[] x, int k, int iters = 15, int sample = 60000)
    {
        var rng = new Random(0);
        Vector3[] s;
        if (x.Length > sample)
        {
            var order = new int[x.Length];
            for (var i = 0; i < order.Length; i++)
                order[i] = i;
            s = new Vector3[sample];
            for (var i = 0; i < sample; i++)
            {
                var j = rng.Next(i, order.Length);
                (order[i], order[j]) = (order[j], order[i]);
                s[i] = x[order[i]];
            }
        }
        else
            s = x;
        k = Math.Max(Math.Min(k, s.Length), 1);
        var c = new Vector3[k];
        c[0] = s[rng.Next(s.Length)];
        var d2 = new double[s.Length];
        for (var i = 0; i < s.Length; i++)
            d2[i] = Dist2(s[i], c[0]);
        var m = 1;
        while (m < k)
        {
            var total = 0.0;
            foreach (var v in d2)
                total += v;
            if (!(total > 1e-12))
                break;
            var u = rng.NextDouble() * total;
            var pick = -1;
            var acc = 0.0;
            for (var i = 0; i < s.Length; i++)
            {
                if (d2[i] <= 0)
                    continue;
                pick = i;
                acc += d2[i];
                if (u < acc)
                    break;
            }
            c[m] = s[pick];
            for (var i = 0; i < s.Length; i++)
                d2[i] = Math.Min(d2[i], Dist2(s[i], c[m]));
            m++;
        }
        Array.Resize(ref c, m);

        var sum = new double[m * 3];
        var cnt = new int[m];
        for (var it = 0; it < iters; it++)
        {
            var lab = Nearest(s, c, 1).Index;
            Array.Clear(sum);
            Array.Clear(cnt);
            for (var i = 0; i < s.Length; i++)
            {
                sum[lab[i] * 3] += s[i].X;
                sum[lab[i] * 3 + 1] += s[i].Y;
                sum[lab[i] * 3 + 2] += s[i].Z;
                cnt[lab[i]]++;
            }
            var next = new Vector3[m];
            var close = true;
            for (var j = 0; j < m; j++)
            {
                next[j] = cnt[j] > 0 ? new Vector3((float)(sum[j * 3] / cnt[j]), (float)(sum[j * 3 + 1] / cnt[j]), (float)(sum[j * 3 + 2] / cnt[j])) : c[j];
                close &= AllClose(next[j].X, c[j].X) && AllClose(next[j].Y, c[j].Y) && AllClose(next[j].Z, c[j].Z);
            }
            if (close)
                break;
            c = next;
        }
        var final = new int[m];
        foreach (var j in Nearest(s, c, 1).Index)
            final[j]++;
        var kept = new List<Vector3>(m);
        for (var j = 0; j < m; j++)
            if (final[j] > 0)
                kept.Add(c[j]);
        return kept.ToArray();
    }

    /// <summary> Edge-preserving blur: every texel of <paramref name="m"/> takes the average of the texels of <paramref name="m"/> (same
    /// domain) within a (2r + 1)^2 box whose colour differs from its own by less than <paramref name="limit"/>, <paramref name="passes"/> times. </summary>
    internal static Vector3[] SmoothColors(Vector3[] f, bool[] m, int[] dom, int w, int h, int r, float limit, int passes = 1)
    {
        if (r <= 0)
            return f;
        var lim2 = limit * limit;
        var cur = f;
        for (var pass = 0; pass < passes; pass++)
        {
            var next = new Vector3[cur.Length];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var i = y * w + x;
                    if (!m[i])
                    {
                        next[i] = cur[i];
                        continue;
                    }
                    var acc = Vector3.Zero;
                    var wt = 0;
                    for (var dy = -r; dy <= r; dy++)
                    {
                        var row = Wrap(y + dy, h) * w;
                        for (var dx = -r; dx <= r; dx++)
                        {
                            var j = row + Wrap(x + dx, w);
                            if (m[j] && dom[j] == dom[i] && Vector3.DistanceSquared(cur[j], cur[i]) < lim2)
                            {
                                acc += cur[j];
                                wt++;
                            }
                        }
                    }
                    next[i] = wt > 0 ? acc / wt : cur[i];
                }
            cur = next;
        }
        return cur;
    }

    /// <summary> Connected regions (4-neighbours, wrapping) of texels with the same label in the same domain, numbered in the order
    /// of their first texel. Returns the region per texel (-1 where the label is -1) and the texel count per region. </summary>
    internal static (int[] Region, int[] Area) TexelComponents(int[] lab, int[] dom, int w, int h)
    {
        var size = w * h;
        var parent = new int[size];
        for (var i = 0; i < size; i++)
            parent[i] = i;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (lab[i] < 0)
                    continue;
                var right = y * w + Wrap(x + 1, w);
                var down = Wrap(y + 1, h) * w + x;
                if (lab[right] == lab[i] && dom[right] == dom[i])
                    Union(parent, i, right);
                if (lab[down] == lab[i] && dom[down] == dom[i])
                    Union(parent, i, down);
            }
        var region = new int[size];
        var id = new int[size];
        Array.Fill(id, -1);
        var count = 0;
        for (var i = 0; i < size; i++)
        {
            if (lab[i] < 0)
            {
                region[i] = -1;
                continue;
            }
            var root = Find(parent, i);
            if (id[root] < 0)
                id[root] = count++;
            region[i] = id[root];
        }
        var area = new int[count];
        foreach (var g in region)
            if (g >= 0)
                area[g]++;
        return (region, area);
    }

    /// <summary> Flat texel ids (p, q) of 4-neighbours in different regions of the same domain; q is the right neighbour of p for
    /// the first <c>Horizontal</c> pairs and the one below for the rest. </summary>
    private static (int[] P, int[] Q, int Horizontal) BorderPairs(int[] reg, int[] dom, int w, int h)
    {
        var ps = new List<int>();
        var qs = new List<int>();
        var horizontal = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var p = y * w + x;
                    var q = pass == 0 ? y * w + Wrap(x + 1, w) : Wrap(y + 1, h) * w + x;
                    if (reg[p] >= 0 && reg[q] >= 0 && reg[q] != reg[p] && dom[q] == dom[p])
                    {
                        ps.Add(p);
                        qs.Add(q);
                    }
                }
            if (pass == 0)
                horizontal = ps.Count;
        }
        return (ps.ToArray(), qs.ToArray(), horizontal);
    }

    /// <summary> Texels of <paramref name="m"/> without a label take, per connected patch of them, the most common label around the
    /// patch (same domain). Patches with no labelled neighbour stay -1. </summary>
    internal static int[] FillPatches(int[] lab, bool[] m, int[] dom, int w, int h)
    {
        var size = w * h;
        var todo = new int[size];
        var any = false;
        var labels = 0;
        for (var i = 0; i < size; i++)
        {
            var t = m[i] && lab[i] < 0;
            todo[i] = t ? 0 : -1;
            any |= t;
            labels = Math.Max(labels, lab[i] + 1);
        }
        if (!any)
            return lab;
        var reg = TexelComponents(todo, dom, w, h).Region;
        var keys = new List<long>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (todo[i] < 0)
                    continue;
                foreach (var (dy, dx) in N4)
                {
                    var j = Wrap(y + dy, h) * w + Wrap(x + dx, w);
                    if (lab[j] >= 0 && dom[j] == dom[i])
                        keys.Add((long)reg[i] * labels + lab[j]);
                }
            }
        if (keys.Count == 0)
            return lab;
        var sorted = keys.ToArray();
        Array.Sort(sorted);
        var fill = new int[reg.Max() + 1];
        Array.Fill(fill, -1);
        var bestCount = new int[fill.Length];
        ForEachRun(sorted, (key, votes) =>
        {
            var r = (int)(key / labels);
            if (votes > bestCount[r])
            {
                bestCount[r] = votes;
                fill[r] = (int)(key % labels);
            }
        });
        var outLab = (int[])lab.Clone();
        for (var i = 0; i < size; i++)
            if (todo[i] >= 0)
                outLab[i] = fill[reg[i]];
        return outLab;
    }

    /// <summary> Regions 0 to n-1 that are wider than 2 * radius texels somewhere: at least one texel keeps all neighbours within
    /// <paramref name="radius"/> steps (4-neighbourhood) in its region. </summary>
    internal static bool[] HasCore(int[] reg, int n, int radius, int w, int h)
    {
        var core = new bool[reg.Length];
        for (var i = 0; i < reg.Length; i++)
            core[i] = reg[i] >= 0;
        for (var step = 0; step < radius; step++)
        {
            var next = new bool[reg.Length];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var i = y * w + x;
                    var keep = core[i];
                    foreach (var (dy, dx) in N4)
                    {
                        if (!keep)
                            break;
                        var j = Wrap(y + dy, h) * w + Wrap(x + dx, w);
                        keep = core[j] && reg[j] == reg[i];
                    }
                    next[i] = keep;
                }
            core = next;
        }
        var outCore = new bool[n];
        for (var i = 0; i < reg.Length; i++)
            if (core[i])
                outCore[reg[i]] = true;
        return outCore;
    }

    /// <summary> Regions smaller than <paramref name="minArea"/> texels, or nowhere wider than 2 * radius texels (thin lines,
    /// anti-aliased bands along edges), take the label of the larger neighbouring region (same domain) they share the longest
    /// border with. With <paramref name="colours"/>, the larger neighbour whose mean colour is nearest wins first, so a thin
    /// stroke of a letter joins the letter rather than the fabric it mostly borders. Only ever toward a larger region, so two
    /// small neighbours never swap. </summary>
    internal static int[] AbsorbSmall(int[] lab, int[] dom, int w, int h, double minArea, int radius = 0, int rounds = 6, Vector3[]? colours = null)
    {
        for (var round = 0; round < rounds; round++)
        {
            var (reg, area) = TexelComponents(lab, dom, w, h);
            var n = area.Length;
            var small = new bool[n];
            var core = radius > 0 ? HasCore(reg, n, radius, w, h) : null;
            var anySmall = false;
            for (var g = 0; g < n; g++)
                anySmall |= small[g] = area[g] < minArea || core is { } cr && !cr[g];
            if (!anySmall)
                break;
            var (p, q, _) = BorderPairs(reg, dom, w, h);
            var keys = new List<long>();
            for (var t = 0; t < p.Length; t++)
            {
                int a = reg[p[t]], b = reg[q[t]];
                if (small[a] && (area[b] > area[a] || area[b] == area[a] && b > a))
                    keys.Add((long)a * n + b);
                if (small[b] && (area[a] > area[b] || area[a] == area[b] && a > b))
                    keys.Add((long)b * n + a);
            }
            if (keys.Count == 0)
                break;
            var sorted = keys.ToArray();
            Array.Sort(sorted);
            var target = new int[n];
            Array.Fill(target, -1);
            var bestVotes = new int[n];
            var bestDist = new float[n];
            var mean = colours == null ? null : ClassMeans(reg, colours, n).Means;
            ForEachRun(sorted, (key, votes) =>
            {
                int ka = (int)(key / n), kb = (int)(key % n);
                var d = mean == null ? 0f : Vector3.Distance(mean[ka], mean[kb]);
                if (target[ka] < 0 || d < bestDist[ka]
                    || d == bestDist[ka] && (votes > bestVotes[ka] || votes == bestVotes[ka] && area[kb] > area[target[ka]]))
                {
                    bestVotes[ka] = votes;
                    bestDist[ka] = d;
                    target[ka] = kb;
                }
            });
            var regLab = RegionLabels(lab, reg, n);
            var next = (int[])lab.Clone();
            for (var i = 0; i < next.Length; i++)
                if (reg[i] >= 0 && target[reg[i]] >= 0)
                    next[i] = regLab[target[reg[i]]];
            lab = next;
        }
        return lab;
    }

    /// <summary> Iterated conditional modes on a contrast-sensitive Potts model. Every texel of <paramref name="flat"/> (row-major
    /// order, matching <paramref name="cand"/> and <paramref name="cost"/>, <paramref name="k"/> per texel) picks the candidate label
    /// with the least colour cost plus <paramref name="beta"/> per 8-neighbour of the same domain that has another label;
    /// neighbours across a colour edge count less, so borders settle on edges. </summary>
    internal static int[] PottsSmooth(int[] lab, int[] flat, int[] cand, float[] cost, int k, int[] dom, Vector3[] f, int w, int h,
        float beta, float sigma, int iters = 5)
    {
        var count = flat.Length;
        var nb = new int[count * 8];
        var wt = new float[count * 8];
        for (var t = 0; t < count; t++)
        {
            var i = flat[t];
            int y = i / w, x = i % w;
            for (var l = 0; l < 8; l++)
            {
                var (dy, dx) = N8[l];
                var j = Wrap(y + dy, h) * w + Wrap(x + dx, w);
                var c2 = (double)Vector3.DistanceSquared(f[i], f[j]);
                var weight = dom[j] == dom[i] ? Math.Exp(-c2 / (2.0 * sigma * sigma)) : 0.0;
                nb[t * 8 + l] = j;
                wt[t * 8 + l] = (float)(weight * (dy != 0 && dx != 0 ? 0.7071 : 1.0) * beta);
            }
        }
        var cur = (int[])lab.Clone();
        var next = new int[count];
        for (var it = 0; it < iters; it++)
        {
            var changed = 0;
            for (var t = 0; t < count; t++)
            {
                var best = 0;
                var bestE = float.PositiveInfinity;
                for (var ci = 0; ci < k; ci++)
                {
                    var label = cand[t * k + ci];
                    var e = cost[t * k + ci];
                    for (var l = 0; l < 8; l++)
                    {
                        var nl = cur[nb[t * 8 + l]];
                        if (nl >= 0 && nl != label)
                            e += wt[t * 8 + l];
                    }
                    if (e < bestE)
                    {
                        bestE = e;
                        best = label;
                    }
                }
                next[t] = best;
                if (best != cur[flat[t]])
                    changed++;
            }
            for (var t = 0; t < count; t++)
                cur[flat[t]] = next[t];
            if (changed <= count / 1000)
                break;
        }
        return cur;
    }

    /// <summary> Contrast across a proposed cut in excess of the local slope. Use the original texels and
    /// span three intervals because the cut can fall in the middle of an antialiased edge. The median of five
    /// slopes estimates the gradient or weave even if one or two of them cross a sharp edge. </summary>
    private static float[] EdgeStrength(Vector3[] f, int[] reg, int w, int h, int[] p, int[] q, int horizontal)
    {
        var strength = new float[p.Length];
        Span<float> slopes = stackalloc float[5];
        for (var t = 0; t < p.Length; t++)
        {
            var (dy, dx) = t < horizontal ? (0, 1) : (1, 0);
            int Next(int i, int d)
            {
                var j = Wrap(i / w + d * dy, h) * w + Wrap(i % w + d * dx, w);
                return reg[i] == reg[j] ? j : i; // stop at a UV edge, a hole, a mask or another region
            }

            int a = p[t], b = q[t], u = Next(a, -1), v = Next(b, 1);
            slopes[0] = Vector3.Distance(f[Next(u, -1)], f[u]);
            slopes[1] = Vector3.Distance(f[u], f[a]);
            slopes[2] = Vector3.Distance(f[a], f[b]);
            slopes[3] = Vector3.Distance(f[b], f[v]);
            slopes[4] = Vector3.Distance(f[v], f[Next(v, 1)]);
            slopes.Sort();
            strength[t] = Math.Max(0f, Vector3.Distance(f[u], f[v]) - 3f * slopes[2]);
        }
        return strength;
    }

    /// <summary> Join neighbouring regions of each UV island across gradual transitions, softest first.
    /// Check the combined surfaces at every join. The mask can carry the full range of light down to black. </summary>
    private static int[] MergeShading(int[] labels, int[] dom, int w, int h, Vector3[] lab, float tolerance, Vector3[] palette,
        (int[] Region, int[] Area) patches)
    {
        var (reg, area) = patches;
        var (p, q, horizontal) = BorderPairs(reg, dom, w, h);
        if (p.Length == 0)
            return labels;
        var n = area.Length;
        var strength = EdgeStrength(lab, reg, w, h, p, q, horizontal);
        var keys = new long[p.Length];
        for (var t = 0; t < p.Length; t++)
        {
            int a = reg[p[t]], b = reg[q[t]];
            keys[t] = (long)Math.Min(a, b) * n + Math.Max(a, b);
        }
        Array.Sort(keys, strength);
        var borders = new List<(float Step, int A, int B)>();
        var contacts = new List<(int Other, int Vote)>?[n];
        for (var s = 0; s < keys.Length;)
        {
            var e = s;
            while (e < keys.Length && keys[e] == keys[s])
                e++;
            var len = e - s;
            Array.Sort(strength, s, len);
            int ka = (int)(keys[s] / n), kb = (int)(keys[s] % n);
            var step = strength[s + len / 2];
            var soft = step < tolerance;
            (contacts[ka] ??= []).Add((kb, soft ? len : -len));
            (contacts[kb] ??= []).Add((ka, soft ? len : -len));
            if (len >= 3)
                borders.Add((step, ka, kb));
            s = e;
        }
        if (borders.Count == 0)
            return labels;
        borders.Sort(); // ties by region, so the same input always joins the same way

        var parent = Enumerable.Range(0, n).ToArray();
        var (mean, weight) = ClassMeans(reg, lab, n);
        var lit = (Vector3[])mean.Clone();
        foreach (var (step, ka, kb) in borders)
        {
            int a = Find(parent, ka), b = Find(parent, kb);
            if (a == b)
                continue;
            if (contacts[a]!.Count > contacts[b]!.Count)
                (a, b) = (b, a);
            // After earlier joins the local colours may already be within the grouping tolerance.
            if (Dist2(mean[a], mean[b]) >= tolerance * tolerance)
            {
                // A shared shadow can hide a change of hue. Compare the best-lit regions of both surfaces.
                if (step >= tolerance || !SameShade(lit[a], lit[b], tolerance))
                    continue;
                // Count the whole shared outline. A short antialiased edge can otherwise provide a gradual
                // path from a letter to its background that bypasses a much longer sharp border.
                var vote = 0;
                foreach (var (other, length) in contacts[a]!)
                    if (Find(parent, other) == b)
                        vote += length;
                if (vote < 0)
                    continue;
            }
            parent[a] = b;
            contacts[b]!.AddRange(contacts[a]!);
            contacts[a] = null;
            mean[b] = (mean[a] * (float)weight[a] + mean[b] * (float)weight[b]) / (float)(weight[a] + weight[b]);
            weight[b] += weight[a];
            if (lit[a].X > lit[b].X)
                lit[b] = lit[a];
        }

        // Match whole surfaces to the fine palette. Reusing the class of the largest patch can put a
        // shaded fabric on the same row as a dark label elsewhere on the sheet.
        var colour = Nearest(mean, palette, 1).Index;
        var result = (int[])labels.Clone();
        for (var i = 0; i < result.Length; i++)
            if (reg[i] >= 0)
                result[i] = colour[Find(parent, reg[i])];
        return result;
    }

    /// <summary> Predict the darker patch using the lighter one and the same squared mask as ShadingFactor.
    /// For distinct colours the residual must fit the slider and be smaller than the change in lightness. </summary>
    private static bool SameShade(Vector3 a, Vector3 b, float tolerance)
    {
        if (Dist2(a, b) < tolerance * tolerance)
            return true;
        var (light, dark) = a.X >= b.X ? (a, b) : (b, a);
        var dim = DyeableColour.LinearLuminance(DyeableColour.LabToSrgb(dark));
        var shaded = DyeableColour.AtLuminance(DyeableColour.LabToSrgb(light), dim);
        var error = Vector3.Distance(DyeableColour.SrgbToLab(shaded), dark);
        return error <= tolerance && error <= light.X - dark.X;
    }

    /// <summary> Mean of <paramref name="f"/> per label 0 to n-1 and the texel count per label. </summary>
    internal static (Vector3[] Means, double[] Count) ClassMeans(int[] lab, Vector3[] f, int n)
    {
        var sum = new double[n * 3];
        var count = new double[n];
        for (var i = 0; i < lab.Length; i++)
        {
            var g = lab[i];
            if (g < 0)
                continue;
            sum[g * 3] += f[i].X;
            sum[g * 3 + 1] += f[i].Y;
            sum[g * 3 + 2] += f[i].Z;
            count[g]++;
        }
        var means = new Vector3[n];
        for (var g = 0; g < n; g++)
        {
            var c = Math.Max(count[g], 1.0);
            means[g] = new Vector3((float)(sum[g * 3] / c), (float)(sum[g * 3 + 1] / c), (float)(sum[g * 3 + 2] / c));
        }
        return (means, count);
    }

    /// <summary> Labels mapped to 0 to k-1 in ascending order. </summary>
    private static int[] Relabel(int[] labels)
    {
        var distinct = labels.Distinct().Order().ToArray();
        return labels.Select(l => Array.BinarySearch(distinct, l)).ToArray();
    }

    private static int[] RegionLabels(int[] lab, int[] reg, int n)
    {
        var regLab = new int[n];
        for (var i = 0; i < lab.Length; i++)
            if (reg[i] >= 0)
                regLab[reg[i]] = lab[i];
        return regLab;
    }

    /// <summary> Calls <paramref name="visit"/> with every distinct key of a sorted array and how often it occurs, in ascending order. </summary>
    private static void ForEachRun(long[] sorted, Action<long, int> visit)
    {
        for (var s = 0; s < sorted.Length;)
        {
            var e = s;
            while (e < sorted.Length && sorted[e] == sorted[s])
                e++;
            visit(sorted[s], e - s);
            s = e;
        }
    }

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }
        return i;
    }

    private static void Union(int[] parent, int a, int b)
    {
        a = Find(parent, a);
        b = Find(parent, b);
        if (a < b)
            parent[b] = a;
        else if (b < a)
            parent[a] = b;
    }

    private static int Wrap(int v, int n) => v >= 0 && v < n ? v : ((v % n) + n) % n;

    private static bool AllClose(float a, float b) => Math.Abs(a - b) <= 1e-8 + 1e-5 * Math.Abs(b);

    private static double Dist2(Vector3 a, Vector3 b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static double Dist2(double[] c, int i, int j)
    {
        double dx = c[i * 3] - c[j * 3], dy = c[i * 3 + 1] - c[j * 3 + 1], dz = c[i * 3 + 2] - c[j * 3 + 2];
        return dx * dx + dy * dy + dz * dz;
    }
}
