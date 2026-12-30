using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary> One colour part of a diffuse: the colortable row pair it gets, its colours (sRGB 0 to 1), its share of the used
/// texels, the pair of the part it sits inside (if any) and its dye channel (0: Dye 1, 1: Dye 2, -1: none). <paramref name="Flat"/>:
/// a dark part whose shading the mask leaves out, so its row colour and dye show at full strength. <paramref name="Mask"/>: the name of the
/// region mask the part is, null for a colour part. <paramref name="Edited"/>: changed by hand (<see cref="DyeableEdits"/>). </summary>
internal sealed record DyeablePart(int Pair, Vector3 MeanSrgb, Vector3 BrightSrgb, float Share, int? InsidePair, int DyeChannel, bool Flat = false, string? Mask = null,
    bool Edited = false);

/// <summary> Which dye channel a region mask's part takes: Auto as a colour part of its size would, Dye 1, Dye 2 or none. </summary>
public enum DyeablePick { Auto, Dye1, Dye2, None }

/// <summary> A region mask: which texels at the diffuse's size are inside it, its name and its dye pick. </summary>
internal sealed record DyeablePartMask(string Name, bool[] Inside, DyeablePick Pick);

/// <summary> The parts of a diffuse in the order of their pairs (largest first, until edits by hand change it), and the pair (0 to 15) of every
/// texel at the diffuse's size. <paramref name="Map"/> comes with a preview only. </summary>
internal sealed record DyeableAnalysis(int Width, int Height, int[] PairOfTexel, IReadOnlyList<DyeablePart> Parts, bool Merged, bool WholeTexture,
    DyeableMap? Map = null);

/// <summary> Turns the colour classes of a diffuse into colour parts, one row pair each. </summary>
internal static partial class DyeableParts
{
    public const float DefaultSlider = 2f / 9f;
    public const int MaxParts = 16;
    internal const int WorkLimit = 1024;
    private const float Detail = 2f;
    private const double SmallInsideShare = 0.01;
    private const int NearGrow = 4;
    private const float ShadeMinChroma = 10f;
    private const double ShadeMinShare = 0.1;
    private const float DarkBodyRatio = 0.1f;

    private static readonly (int Dy, int Dx)[] N4 = [(0, 1), (1, 0), (0, -1), (-1, 0)];

    /// <summary> Grouping tolerance (delta E) for a slider position from 0 (Loose) to 1 (Strict). </summary>
    public static float Tolerance(float slider) => 24f - 18f * slider;

    /// <summary> Parts of <paramref name="diffuse"/>. <paramref name="domain"/> holds the UV island per texel at the diffuse's size
    /// (-1: unused); null reads the texels where alpha is 128 or more, or the whole texture when no texel is. Every used texel is solid:
    /// Compatibility mode does not read the diffuse's alpha (Ruling 36). <paramref name="cancel"/> is checked between the stages. </summary>
    public static DyeableAnalysis Find(DecodedTexture diffuse, int[]? domain, float tolerance, CancellationToken cancel = default)
        => Find(diffuse, domain, tolerance, null, cancel);

    /// <summary>
    /// <see cref="Find(DecodedTexture, int[], float, CancellationToken)"/> with region masks (each at the diffuse's size). A mask's used
    /// texels are one part of their own (where masks overlap, the earlier has them); a mask with none makes no part, and at most
    /// <see cref="MaxParts"/> - 1 masks make parts, the first in the list. The rest is split by colour as without masks, into at most
    /// the parts the masks leave. All parts are sorted by their texel count. Each part a mask makes takes the texels inside
    /// it, used or not, before the padding spreads. Dye picks come first; each dye no pick took goes to the largest part without one
    /// among the colour parts and the masks on Auto.
    /// </summary>
    public static DyeableAnalysis Find(DecodedTexture diffuse, int[]? domain, float tolerance, IReadOnlyList<DyeablePartMask>? masks, CancellationToken cancel = default)
        => Finish(Split(diffuse, domain, tolerance, masks, cancel), null, cancel: cancel);

    /// <summary> The automatic parts of a diffuse, as <see cref="Find(DecodedTexture, int[], float, IReadOnlyList{DyeablePartMask}, CancellationToken)"/>
    /// makes its analysis from: all the work that edits by hand don't change. </summary>
    public static DyeableSplit Split(DecodedTexture diffuse, int[]? domain, float tolerance, IReadOnlyList<DyeablePartMask>? masks = null, CancellationToken cancel = default)
    {
        int fullW = diffuse.Width, fullH = diffuse.Height;
        var domHi = domain ?? (AnyOpaque(diffuse.Bgra) ? UvDomain.FromAlpha(diffuse.Bgra, fullW, fullH) : new int[fullW * fullH]);
        // domRest: the texels the colours split, those no mask has. With masks, the used texels are those it keeps and the stamped
        // ones marked used (see MaskStamps): a domain made here is marked in place, the caller's is copied once.
        var (stamp, maskOf, domRest) = MaskStamps(masks, domHi, owned: domain == null);
        var nm = maskOf.Count;
        var (px, domLo, w, h, factor) = WorkTexels(diffuse.Bgra, domRest, fullW, fullH);
        cancel.ThrowIfCancellationRequested();

        var size = w * h;
        var lab = new Vector3[size];
        var solid = new bool[size];
        Array.Fill(solid, true);
        for (var i = 0; i < size; i++)
            lab[i] = DyeableColour.SrgbToLab(Srgb(px, i));
        var (cls, meanLab) = DiffuseGrouping.Classes(lab, solid, domLo, w, h, tolerance, out var patches, Detail);
        cancel.ThrowIfCancellationRequested();
        int[] partLo;
        int ng;
        int?[] inside;
        bool merged;
        if (meanLab.Length > 0)
        {
            var classes = JoinShades(cls, meanLab, domLo, tolerance);
            classes = KeepBrightDetails(cls, classes, patches, lab, tolerance);
            (partLo, ng, inside, merged) = ColourSplit(cls, classes, lab, domLo, w, h, tolerance, MaxParts - nm, cancel);
        }
        else
        {
            (partLo, ng, inside, merged) = (new int[size], 0, [], false);
            Array.Fill(partLo, -1);
        }

        var count = new long[ng + nm];
        foreach (var part in partLo)
            if (part >= 0)
                count[part] += (long)factor * factor;
        foreach (var mark in stamp)
            if (mark != NoMask && (mark & UsedBit) != 0)
                count[ng + (mark & ~UsedBit)]++;
        var pair = new int[count.Length];
        var next = 0;
        foreach (var id in Enumerable.Range(0, count.Length).OrderByDescending(id => count[id]))
            pair[id] = next++;
        return new DyeableSplit
        {
            Diffuse      = diffuse,
            WholeTexture = domain == null,
            Tolerance    = tolerance,
            Width        = w,
            Height       = h,
            Factor       = factor,
            Pixels       = px,
            Lab          = lab,
            Island       = domLo,
            PartOf       = partLo,
            Colours      = ng,
            Inside       = inside,
            Merged       = merged,
            Remainder    = domRest,
            Stamp        = stamp,
            Masks        = maskOf.Select(m => masks![m]).ToArray(),
            MaskColours  = nm > 0 ? MaskColours(diffuse.Bgra, stamp, nm, fullW, factor) : ([], [], []),
            Count        = count,
            AutoPair     = pair,
        };
    }

    /// <summary> A texel no mask part has, in <see cref="MaskStamps"/>' stamp. </summary>
    private const byte NoMask = byte.MaxValue;

    /// <summary> Set on a stamped texel the domain used, beside its mask part in the low bits. </summary>
    private const byte UsedBit = 0x80;

    /// <summary>
    /// Per texel the mask part (0 up to <see cref="MaxParts"/> - 2) of the first mask that makes a part and has the texel inside, used or
    /// not (<see cref="NoMask"/>: none), with <see cref="UsedBit"/> on the texels <paramref name="dom"/> uses; the list index of each mask
    /// that makes a part; and the domain without the stamped texels, which the colours split. A mask makes a part when it has a used
    /// texel no earlier such mask has; once <see cref="MaxParts"/> - 1 have, the rest are left out. Without a part, the stamp is empty
    /// and the domain is <paramref name="dom"/>; with one, <paramref name="dom"/> itself is marked when <paramref name="owned"/>, else a copy.
    /// </summary>
    private static (byte[] Stamp, List<int> MaskOf, int[] Remainder) MaskStamps(IReadOnlyList<DyeablePartMask>? masks, int[] dom, bool owned)
    {
        var maskOf = new List<int>();
        if (masks == null || masks.Count == 0)
            return ([], maskOf, dom);
        byte[]? stamp = null;
        var rest = dom;
        for (var m = 0; m < masks.Count && maskOf.Count < MaxParts - 1; m++)
        {
            var inside = masks[m].Inside;
            if (inside.Length != dom.Length)
                throw new ArgumentException($"the mask {masks[m].Name} is not at the diffuse's size", nameof(masks));
            // A texel an earlier mask stamped is out of the rest already, so the rest's used texels are those no mask has.
            var any = false;
            for (var i = 0; i < rest.Length && !any; i++)
                any = inside[i] && rest[i] >= 0;
            if (!any)
                continue;
            if (stamp == null)
            {
                stamp = new byte[dom.Length];
                Array.Fill(stamp, NoMask);
                if (!owned)
                    rest = (int[])dom.Clone();
            }
            var k = (byte)maskOf.Count;
            maskOf.Add(m);
            for (var i = 0; i < rest.Length; i++)
            {
                if (!inside[i] || stamp[i] != NoMask)
                    continue;
                if (rest[i] >= 0)
                {
                    stamp[i] = (byte)(k | UsedBit);
                    rest[i] = -1;
                }
                else
                {
                    stamp[i] = k;
                }
            }
        }
        return (stamp ?? [], maskOf, rest);
    }

    /// <summary>
    /// The colours of each mask part, as <see cref="PartColours"/> finds them, from its own used full-size texels: those on the work
    /// texels' block centres when it has any there (as many as the work size reads), else all of them (a mask too thin for a centre).
    /// </summary>
    private static (Vector3[] Mean, Vector3[] Bright, bool[] Flat) MaskColours(byte[] bgra, byte[] stamp, int nm, int fullW, int factor)
    {
        var texelsOf = new List<int>[nm];
        for (var k = 0; k < nm; k++)
            texelsOf[k] = [];
        var half = factor / 2;
        static bool Used(byte s) => s != NoMask && (s & UsedBit) != 0;
        for (var i = 0; i < stamp.Length; i++)
            if (Used(stamp[i]) && i % fullW % factor == half && i / fullW % factor == half)
                texelsOf[stamp[i] & ~UsedBit].Add(i);
        var thin = texelsOf.Select(texels => texels.Count == 0).ToArray(); // no texel on a centre: all of its texels
        if (thin.Any(t => t))
            for (var i = 0; i < stamp.Length; i++)
                if (Used(stamp[i]) && thin[stamp[i] & ~UsedBit])
                    texelsOf[stamp[i] & ~UsedBit].Add(i);
        var mean = new Vector3[nm];
        var bright = new Vector3[nm];
        var flat = new bool[nm];
        for (var k = 0; k < nm; k++)
        {
            var texels = texelsOf[k];
            var px = new byte[texels.Count * 4];
            var lab = new Vector3[texels.Count];
            for (var t = 0; t < texels.Count; t++)
            {
                Array.Copy(bgra, texels[t] * 4, px, t * 4, 4);
                lab[t] = DyeableColour.SrgbToLab(Srgb(px, t));
            }
            var solid = new bool[texels.Count];
            Array.Fill(solid, true);
            var one = PartColours(new int[texels.Count], px, lab, solid, 1);
            (mean[k], bright[k], flat[k]) = (one.Mean[0], one.Bright[0], one.Flat[0]);
        }
        return (mean, bright, flat);
    }

    /// <summary>
    /// The colour parts of the work texels <paramref name="domLo"/> uses: the pair of every work texel (-1: none), the number of parts,
    /// the pair each part sits inside and whether the cap merged parts. At most <paramref name="cap"/> parts, largest first.
    /// </summary>
    private static (int[] PairLo, int Count, int?[] Inside, bool Merged) ColourSplit(int[] cls, int nc, Vector3[] lab, int[] domLo,
        int w, int h, float tolerance, int cap, CancellationToken cancel)
    {
        var size = w * h;

        // the inside rule: connected regions of each class within each island, judged by a 2-texel ring
        var (reg, area) = DiffuseGrouping.TexelComponents(cls, domLo, w, h);
        var nReg = area.Length;
        var regClass = new int[nReg];
        var regDom = new int[nReg];
        var islands = 0;
        for (var i = 0; i < size; i++)
        {
            if (reg[i] < 0)
                continue;
            regClass[reg[i]] = cls[i];
            regDom[reg[i]] = domLo[i];
            islands = Math.Max(islands, domLo[i] + 1);
        }
        var islandUsed = new int[islands];
        var islandClassArea = new int[islands * nc];
        for (var r = 0; r < nReg; r++)
        {
            islandUsed[regDom[r]] += area[r];
            islandClassArea[regDom[r] * nc + regClass[r]] += area[r];
        }
        var (ringTotal, ringUnused, votes, regionVotes) = RingVotes(reg, cls, domLo, regDom, nReg, nc, w, h);
        cancel.ThrowIfCancellationRequested();
        var surround = new int[nReg];
        for (var r = 0; r < nReg; r++)
        {
            surround[r] = -1;
            if (area[r] >= islandUsed[regDom[r]] || 3 * ringUnused[r] >= ringTotal[r])
                continue; // fills its island, or hugs its edge (a third or more of the ring unused): part of its class's main part
            int best = -1, bestVotes = 0;
            for (var c = 0; c < nc; c++)
                if (c != regClass[r] && votes[r * nc + c] > bestVotes)
                    (best, bestVotes) = (c, votes[r * nc + c]);
            // more than half of the whole ring (unused texels too, so a band along the island edge is not inside) is one other class
            if (best >= 0 && 2 * bestVotes > ringTotal[r]
                && islandClassArea[regDom[r] * nc + best] > area[r]) // the surrounding class is larger here: fabric is never inside its text
                surround[r] = best;
        }

        // the hole of an O (a region inside a region that is itself inside the hole's own class) is not inside: it joins its class's
        // main part. The outer region is the neighbour of the surrounding class with the most ring votes, among those r does not enclose.
        var outerRegion = new int[nReg];
        var outerVotes = new int[nReg];
        Array.Fill(outerRegion, -1);
        foreach (var (key, count) in regionVotes)
        {
            int r = (int)(key / nReg), s = (int)(key % nReg);
            if (surround[r] < 0 || regClass[s] != surround[r] || count <= outerVotes[r])
                continue;
            if (2 * regionVotes.GetValueOrDefault((long)s * nReg + r) > ringTotal[s])
                continue; // r encloses s
            (outerRegion[r], outerVotes[r]) = (s, count);
        }
        var nested = new bool[nReg];
        for (var r = 0; r < nReg; r++)
            nested[r] = outerRegion[r] >= 0 && surround[outerRegion[r]] == regClass[r];
        for (var r = 0; r < nReg; r++)
            if (nested[r])
                surround[r] = -1;

        // keys: (class, surrounding class) for inside regions, (class, -1) for the rest
        var keyIndex = new Dictionary<(int Class, int Surround), int>();
        var keyOfRegion = new int[nReg];
        for (var r = 0; r < nReg; r++)
        {
            var key = (regClass[r], surround[r]);
            if (!keyIndex.TryGetValue(key, out var k))
                keyIndex[key] = k = keyIndex.Count;
            keyOfRegion[r] = k;
        }
        var keptKey = new bool[nReg];
        keyIndex = JoinSmallInside(keyIndex, keyOfRegion, keptKey, reg, w, lab, outerRegion, tolerance);
        cancel.ThrowIfCancellationRequested();
        var nk = keyIndex.Count;
        var keyOuter = new int[nk]; // the key of the first outer region of an inside key, for a surrounding class with no (class, -1) key
        Array.Fill(keyOuter, -1);
        for (var r = 0; r < nReg; r++)
            if (surround[r] >= 0 && outerRegion[r] >= 0 && keyOuter[keyOfRegion[r]] < 0 && keptKey[r]) // a merged key's outer comes from its own regions
                keyOuter[keyOfRegion[r]] = keyOfRegion[outerRegion[r]];
        var keyCount = new double[nk];
        var keyLab = new double[nk * 3];
        for (var i = 0; i < size; i++)
        {
            if (reg[i] < 0)
                continue;
            var k = keyOfRegion[reg[i]];
            keyCount[k]++;
            keyLab[k * 3] += lab[i].X;
            keyLab[k * 3 + 1] += lab[i].Y;
            keyLab[k * 3 + 2] += lab[i].Z;
        }
        var keyMean = new Vector3[nk];
        for (var k = 0; k < nk; k++)
            keyMean[k] = new Vector3((float)(keyLab[k * 3] / keyCount[k]), (float)(keyLab[k * 3 + 1] / keyCount[k]), (float)(keyLab[k * 3 + 2] / keyCount[k]));

        var keys = new (int Class, int Surround)[nk];
        foreach (var (key, k) in keyIndex)
            keys[k] = key;

        // the cap: inside keys and the others merge with each other only after every merge within one side (text and rim share a
        // mean, Rulings 35 and 45); identical logos on different colours still merge
        var merged = nk > cap;
        var groupOfKey = merged ? DiffuseGrouping.WardMerge(keyMean, keyCount, 0, cap, keys.Select(key => key.Surround >= 0 ? 1 : 0).ToArray())
            : Enumerable.Range(0, nk).ToArray();
        var ng = groupOfKey.Max() + 1;
        var groupCount = new double[ng];
        var groupMain = new int[ng]; // the group's largest key
        Array.Fill(groupMain, -1);
        for (var k = 0; k < nk; k++)
        {
            var g = groupOfKey[k];
            groupCount[g] += keyCount[k];
            if (groupMain[g] < 0 || keyCount[k] > keyCount[groupMain[g]])
                groupMain[g] = k;
        }
        var groupAtPair = Enumerable.Range(0, ng).OrderByDescending(g => groupCount[g]).ToArray();
        var pairOfGroup = new int[ng];
        for (var p = 0; p < ng; p++)
            pairOfGroup[groupAtPair[p]] = p;

        // the pair per work texel (reusing the region array)
        var pairLo = reg;
        for (var i = 0; i < size; i++)
            if (pairLo[i] >= 0)
                pairLo[i] = pairOfGroup[groupOfKey[keyOfRegion[pairLo[i]]]];

        var inside = new int?[ng];
        for (var p = 0; p < ng; p++)
        {
            var g = groupAtPair[p];
            var (_, sur) = keys[groupMain[g]];
            // the part around the key's own regions first, else the main part of the surrounding class
            var outer = sur >= 0 ? keyOuter[groupMain[g]] : -1;
            if (sur >= 0 && outer < 0 && keyIndex.TryGetValue((sur, -1), out var main))
                outer = main;
            inside[p] = outer >= 0 && pairOfGroup[groupOfKey[outer]] != p ? pairOfGroup[groupOfKey[outer]] : null;
        }
        return (pairLo, ng, inside, merged);
    }

    private static int BrightIndex(int count) => (int)(0.95 * (count - 1));

    /// <summary> A row can only darken. When a fine print on dark cloth looks like texture to the edge test,
    /// the row's 95th percentile can leave the print invisible even at full mask. Compare each original patch's
    /// 95th percentile against its assembled colour in L* (the slider's lightness units). Give the clipped patches
    /// of each colour a shared bright row, reusing an existing colour when possible. </summary>
    private static int KeepBrightDetails(int[] cls, int n, (int[] Region, int[] Area) patches, Vector3[] lab, float tolerance)
    {
        var (region, area) = patches;
        if (area.Length <= 1)
            return n;

        var histogram = new int[n, 101];
        var count = new int[n];
        for (var i = 0; i < cls.Length; i++)
            if (cls[i] >= 0)
            {
                histogram[cls[i], (int)MathF.Round(lab[i].X)]++;
                count[cls[i]]++;
            }
        var limit = new float[n];
        for (var c = 0; c < n; c++)
        {
            var rank = BrightIndex(count[c]);
            var level = 0;
            while (level < 100 && rank >= histogram[c, level])
                rank -= histogram[c, level++];
            limit[c] = level + tolerance;
        }

        var clipped = new int[area.Length];
        for (var i = 0; i < cls.Length; i++)
            if (region[i] >= 0 && lab[i].X > limit[cls[i]])
                clipped[region[i]]++;
        var minArea = DiffuseGrouping.MinArea(Detail);
        var bright = new int[n];
        var next = n;
        for (var i = 0; i < cls.Length; i++)
        {
            var r = region[i];
            if (r < 0 || area[r] < minArea || area[r] - clipped[r] > BrightIndex(area[r]))
                continue;
            if (bright[cls[i]] == 0)
                bright[cls[i]] = next++;
            cls[i] = bright[cls[i]];
        }
        if (next == n)
            return n;
        var (means, weights) = DiffuseGrouping.ClassMeans(cls, lab, next);
        var map = DiffuseGrouping.WardMerge(means, weights, tolerance, DiffuseGrouping.MaxClasses);
        for (var i = 0; i < cls.Length; i++)
            if (cls[i] >= 0)
                cls[i] = map[cls[i]];
        return map.Max() + 1;
    }

    /// <summary> Classes of one colour on separate UV islands under different baked shading join, largest first. Within an
    /// island the border already decided whether the two are one fabric. Both must cover at least <see cref="ShadeMinShare"/>
    /// of the used texels (small prints of one hue stay apart), have a chroma of at least <see cref="ShadeMinChroma"/>
    /// (grays stay apart by lightness), a hue difference
    /// (CIE delta H) of at most a quarter of <paramref name="tolerance"/> and a delta E of at most 1.5 times it. Rewrites
    /// <paramref name="cls"/> to dense labels and returns the class count. </summary>
    private static int JoinShades(int[] cls, Vector3[] meanLab, int[] island, float tolerance)
    {
        var n = meanLab.Length;
        if (n <= 1)
            return n;
        var count = new int[n];
        var islands = Enumerable.Range(0, n).Select(_ => new HashSet<int>()).ToArray();
        for (var i = 0; i < cls.Length; i++)
            if (cls[i] >= 0)
            {
                count[cls[i]]++;
                islands[cls[i]].Add(island[i]);
            }
        static float Chroma(Vector3 lab) => MathF.Sqrt(lab.Y * lab.Y + lab.Z * lab.Z);
        bool Shade(Vector3 a, Vector3 b)
        {
            if (Chroma(a) < ShadeMinChroma || Chroma(b) < ShadeMinChroma || Vector3.Distance(a, b) > 1.5f * tolerance)
                return false;
            float da = a.Y - b.Y, db = a.Z - b.Z, dc = Chroma(a) - Chroma(b);
            return da * da + db * db - dc * dc <= tolerance * tolerance / 16f;
        }
        var large = ShadeMinShare * count.Sum();
        var order = Enumerable.Range(0, n).OrderByDescending(c => count[c]).ToArray();
        var newOf = new int[n];
        var heads = new List<int>();
        foreach (var c in order)
        {
            var head = count[c] < large ? -1 : heads.FindIndex(hd => Shade(meanLab[hd], meanLab[c]) && !islands[hd].Overlaps(islands[c]));
            if (head < 0)
            {
                head = heads.Count;
                heads.Add(c);
            }
            else
            {
                islands[heads[head]].UnionWith(islands[c]);
            }
            newOf[c] = head;
        }
        for (var i = 0; i < cls.Length; i++)
            if (cls[i] >= 0)
                cls[i] = newOf[cls[i]];
        return heads.Count;
    }

    /// <summary> Small inside keys join a nearby part of the same hue (Rulings 24, 26 to 29). T(S) is the largest inside key with surround S
    /// (ties: the lower key). An inside key under <see cref="SmallInsideShare"/> of the used texels joins T(S) when its mean a*b* lies within
    /// <paramref name="tolerance"/> of T(S)'s and every one of its regions, grown by <see cref="NearGrow"/>, overlaps a region of T(S) (boxes,
    /// no wrap). Then a small key that joined nothing, and is no join target, joins T when every one of its regions sits in a region whose key
    /// joined that same T, and the hue matches. Rewrites <paramref name="keyOfRegion"/>, sets <paramref name="keptKey"/> for the regions whose
    /// key did not move, and returns the keys, numbered densely; a merged key keeps T's class and surround. </summary>
    internal static Dictionary<(int Class, int Surround), int> JoinSmallInside(Dictionary<(int Class, int Surround), int> keyIndex, int[] keyOfRegion,
        bool[] keptKey, int[] reg, int w, Vector3[] lab, int[] outerRegion, float tolerance)
    {
        Array.Fill(keptKey, true);
        var nk = keyIndex.Count;
        var keys = new (int Class, int Surround)[nk];
        foreach (var (key, k) in keyIndex)
            keys[k] = key;
        if (keys.All(key => key.Surround < 0))
            return keyIndex;

        var nReg = keyOfRegion.Length;
        var count = new int[nk];
        var ab = new Vector2[nk];
        int[] x0 = new int[nReg], y0 = new int[nReg], x1 = new int[nReg], y1 = new int[nReg];
        Array.Fill(x0, int.MaxValue);
        Array.Fill(y0, int.MaxValue);
        Array.Fill(x1, -1);
        Array.Fill(y1, -1);
        var used = 0;
        for (var i = 0; i < reg.Length; i++)
        {
            var r = reg[i];
            if (r < 0)
                continue;
            var k = keyOfRegion[r];
            int x = i % w, y = i / w;
            count[k]++;
            ab[k] += new Vector2(lab[i].Y, lab[i].Z);
            used++;
            (x0[r], y0[r], x1[r], y1[r]) = (Math.Min(x0[r], x), Math.Min(y0[r], y), Math.Max(x1[r], x), Math.Max(y1[r], y));
        }
        var regionsOf = new List<int>[nk];
        for (var k = 0; k < nk; k++)
        {
            regionsOf[k] = [];
            if (count[k] > 0)
                ab[k] /= count[k];
        }
        for (var r = 0; r < nReg; r++)
            regionsOf[keyOfRegion[r]].Add(r);

        bool Small(int k) => keys[k].Surround >= 0 && count[k] < SmallInsideShare * used;
        bool SameHue(int k, int t) => Vector2.Distance(ab[k], ab[t]) <= tolerance;
        bool Touches(int r, int q) => x0[r] - NearGrow <= x1[q] && x1[r] + NearGrow >= x0[q] && y0[r] - NearGrow <= y1[q] && y1[r] + NearGrow >= y0[q];
        bool Near(int k, int t) => regionsOf[k].All(r => regionsOf[t].Any(q => Touches(r, q)));

        // step 2: a small key joins the largest inside key with its surround
        var largest = new Dictionary<int, int>();
        for (var k = 0; k < nk; k++)
        {
            var s = keys[k].Surround;
            if (s >= 0 && (!largest.TryGetValue(s, out var t) || count[k] > count[t]))
                largest[s] = k;
        }
        var target = Enumerable.Range(0, nk).ToArray();
        var isTarget = new bool[nk];
        for (var k = 0; k < nk; k++)
        {
            if (!Small(k))
                continue;
            var t = largest[keys[k].Surround];
            if (t != k && SameHue(k, t) && Near(k, t))
                (target[k], isTarget[t]) = (t, true);
        }

        // step 3: a small key whose every region sits in a region of a key that joined T follows it (one pass: targets never move)
        var joined = (int[])target.Clone();
        for (var k = 0; k < nk; k++)
        {
            if (!Small(k) || joined[k] != k || isTarget[k])
                continue;
            var t = -1;
            foreach (var r in regionsOf[k])
            {
                var o = outerRegion[r];
                var into = o >= 0 && joined[keyOfRegion[o]] != keyOfRegion[o] ? joined[keyOfRegion[o]] : -1;
                if (into < 0 || t >= 0 && into != t)
                {
                    t = -1;
                    break;
                }
                t = into;
            }
            if (t >= 0 && SameHue(k, t))
                target[k] = t;
        }

        var dense = new int[nk];
        var result = new Dictionary<(int Class, int Surround), int>();
        for (var k = 0; k < nk; k++)
            if (target[k] == k)
                result[keys[k]] = dense[k] = result.Count;
        for (var r = 0; r < nReg; r++)
        {
            var k = keyOfRegion[r];
            keptKey[r] = target[k] == k;
            keyOfRegion[r] = dense[target[k]];
        }
        return result;
    }

    /// <summary> For every region, the texels within 2 steps (4-neighbours, wrapping) outside it, how many of them are unused, per class how many
    /// of them are used texels of the region's own island, and the same count per neighbouring region (key: region * nReg + neighbour). </summary>
    private static (int[] Total, int[] Unused, int[] Votes, Dictionary<long, int> RegionVotes) RingVotes(int[] reg, int[] cls, int[] dom, int[] regDom, int nReg, int nc, int w, int h)
    {
        var offsets = new List<(int Dy, int Dx)>();
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                if ((dy, dx) != (0, 0) && Math.Abs(dy) + Math.Abs(dx) <= 2)
                    offsets.Add((dy, dx));
        var total = new int[nReg];
        var unused = new int[nReg];
        var votes = new int[nReg * nc];
        var regionVotes = new Dictionary<long, int>();
        Span<int> near = stackalloc int[offsets.Count];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var q = y * w + x;
                var found = 0;
                foreach (var (dy, dx) in offsets)
                {
                    var r = reg[Wrap(y + dy, h) * w + Wrap(x + dx, w)];
                    if (r < 0 || r == reg[q] || near[..found].Contains(r))
                        continue;
                    near[found++] = r;
                }
                for (var t = 0; t < found; t++)
                {
                    var r = near[t];
                    total[r]++;
                    if (dom[q] < 0)
                        unused[r]++;
                    if (dom[q] >= 0 && dom[q] == regDom[r] && cls[q] >= 0)
                    {
                        votes[r * nc + cls[q]]++;
                        var key = (long)r * nReg + reg[q];
                        regionVotes[key] = regionVotes.GetValueOrDefault(key) + 1;
                    }
                }
            }
        return (total, unused, votes, regionVotes);
    }

    /// <summary> Mean sRGB, the same colour at the 95th luminance percentile, mean L*a*b*, share of the used texels and
    /// flatness per pair, from the work-size texels (only the solid ones when the pair has any). </summary>
    private static (Vector3[] Mean, Vector3[] Bright, Vector3[] MeanLab, float[] Share, bool[] Flat) PartColours(int[] pair, byte[] px, Vector3[] lab, bool[] solid, int n)
    {
        var count = new int[n];
        var solidCount = new int[n];
        var used = 0;
        for (var i = 0; i < pair.Length; i++)
        {
            if (pair[i] < 0)
                continue;
            count[pair[i]]++;
            used++;
            if (solid[i])
                solidCount[pair[i]]++;
        }
        bool Takes(int i) => pair[i] >= 0 && (solid[i] || solidCount[pair[i]] == 0);
        var start = new int[n + 1];
        for (var p = 0; p < n; p++)
            start[p + 1] = start[p] + (solidCount[p] > 0 ? solidCount[p] : count[p]);
        var index = new int[start[n]];
        var fill = (int[])start.Clone();
        for (var i = 0; i < pair.Length; i++)
            if (Takes(i))
                index[fill[pair[i]]++] = i;
        var luminance = new float[index.Length];

        var mean = new Vector3[n];
        var bright = new Vector3[n];
        var meanLab = new Vector3[n];
        var share = new float[n];
        var flat = new bool[n];
        for (var p = 0; p < n; p++)
        {
            var len = start[p + 1] - start[p];
            share[p] = used > 0 ? (float)count[p] / used : 0f;
            if (len == 0)
                continue;
            long r = 0, g = 0, b = 0;
            var sumLab = Vector3.Zero;
            for (var t = start[p]; t < start[p + 1]; t++)
            {
                var i = index[t];
                r += px[i * 4 + 2];
                g += px[i * 4 + 1];
                b += px[i * 4];
                sumLab += lab[i];
                luminance[t] = DyeableColour.LinearLuminance(Srgb(px, i));
            }
            mean[p] = new Vector3(r, g, b) / (255f * len);
            meanLab[p] = sumLab / len;
            Array.Sort(luminance, index, start[p], len);
            var high = luminance[start[p] + BrightIndex(len)];
            var mid = start[p] + (len - 1) / 2;
            // A solid dark print with a few glossy or antialiased edges needs full dye. A dark gradient still
            // has detail below its median and should keep the whole range in the mask.
            if (luminance[mid] < DarkBodyRatio * high && luminance[start[p] + (len - 1) / 20] >= 0.5f * luminance[mid])
            {
                (bright[p], flat[p]) = (Srgb(px, index[mid]), true);
                continue;
            }
            // A stitch or highlight can be the 95th-percentile texel. Take only the light level from it,
            // so that a single pixel can't tint the entire row.
            bright[p] = DyeableColour.AtLuminance(mean[p], high);
        }
        return (mean, bright, meanLab, share, flat);
    }

    /// <summary> Port of Resurface's <c>upsample_labels</c> (on the work blocks): every texel takes the label under it if it lies on the same
    /// island at the work size, else that of the nearest texel of its island, else the part closest to its own colour (a narrow island
    /// no block centre lies on has no work texel of its own). Where the 3x3 work texels around a texel's block hold more than one label,
    /// the texel takes the label of the one nearest its own colour (<paramref name="labLo"/>), so part borders follow the full-size
    /// edges instead of the work blocks. </summary>
    private static int[] UpsampleLabels(int[] lo, int[] domLo, Vector3[] labLo, int w, int h, int factor, int[] domHi, int fullW, int fullH, byte[] full, Vector3[] means)
    {
        var iy = BlockMap(fullH, factor, h);
        var ix = BlockMap(fullW, factor, w);
        var outLab = new int[fullW * fullH];
        for (var y = 0; y < fullH; y++)
            for (var x = 0; x < fullW; x++)
            {
                var i = y * fullW + x;
                var j = iy[y] * w + ix[x];
                outLab[i] = domHi[i] >= 0 && domLo[j] == domHi[i] ? lo[j] : -1;
                if (outLab[i] >= 0 && OnBorder(lo, domLo, w, h, ix[x], iy[y]))
                    outLab[i] = NearestColour(lo, domLo, labLo, w, h, ix[x], iy[y], DyeableColour.SrgbToLab(Srgb(full, i)));
            }
        Dilate(outLab, domHi, fullW, fullH, factor * 2 + 2);
        var rest = new List<int>();
        for (var i = 0; i < outLab.Length; i++)
            if (domHi[i] >= 0 && outLab[i] < 0)
                rest.Add(i);
        if (rest.Count > 0 && means.Length > 0)
        {
            var near = DiffuseGrouping.Nearest(rest.Select(i => DyeableColour.SrgbToLab(Srgb(full, i))).ToArray(), means, 1).Index;
            for (var t = 0; t < rest.Count; t++)
                outLab[rest[t]] = near[t];
        }
        return outLab;
    }

    /// <summary> Whether a labelled work texel of another label in the same island lies in the 3x3 around (<paramref name="bx"/>, <paramref name="by"/>). </summary>
    private static bool OnBorder(int[] lo, int[] domLo, int w, int h, int bx, int by)
    {
        var j = by * w + bx;
        for (var qy = Math.Max(by - 1, 0); qy <= Math.Min(by + 1, h - 1); qy++)
            for (var qx = Math.Max(bx - 1, 0); qx <= Math.Min(bx + 1, w - 1); qx++)
            {
                var q = qy * w + qx;
                if (domLo[q] == domLo[j] && lo[q] >= 0 && lo[q] != lo[j])
                    return true;
            }
        return false;
    }

    /// <summary> The label of the labelled work texel in the same island, in the 3x3 around (<paramref name="bx"/>, <paramref name="by"/>), nearest <paramref name="colour"/>. </summary>
    private static int NearestColour(int[] lo, int[] domLo, Vector3[] labLo, int w, int h, int bx, int by, Vector3 colour)
    {
        var j = by * w + bx;
        var (best, label) = (float.MaxValue, lo[j]);
        for (var qy = Math.Max(by - 1, 0); qy <= Math.Min(by + 1, h - 1); qy++)
            for (var qx = Math.Max(bx - 1, 0); qx <= Math.Min(bx + 1, w - 1); qx++)
            {
                var q = qy * w + qx;
                if (domLo[q] != domLo[j] || lo[q] < 0)
                    continue;
                var d = Vector3.DistanceSquared(colour, labLo[q]);
                if (d < best)
                    (best, label) = (d, lo[q]);
            }
        return label;
    }

    /// <summary> Texels without a label (-1) take the label of the nearest labelled texel (4-neighbours, wrapping), one step per round
    /// for at most <paramref name="limit"/> rounds. With <paramref name="dom"/>, only within the same domain. </summary>
    private static void Dilate(int[] lab, int[]? dom, int w, int h, int limit)
    {
        var frontier = new List<int>();
        for (var i = 0; i < lab.Length; i++)
        {
            if (lab[i] < 0)
                continue;
            int y = i / w, x = i % w;
            foreach (var (dy, dx) in N4)
            {
                var q = Wrap(y + dy, h) * w + Wrap(x + dx, w);
                if (lab[q] < 0 && (dom == null || dom[q] == dom[i]))
                {
                    frontier.Add(i);
                    break;
                }
            }
        }
        var next = new List<int>();
        for (var round = 0; round < limit && frontier.Count > 0; round++)
        {
            next.Clear();
            foreach (var p in frontier)
            {
                int y = p / w, x = p % w;
                foreach (var (dy, dx) in N4)
                {
                    var q = Wrap(y + dy, h) * w + Wrap(x + dx, w);
                    if (lab[q] >= 0 || dom != null && dom[q] != dom[p])
                        continue;
                    lab[q] = lab[p];
                    next.Add(q);
                }
            }
            (frontier, next) = (next, frontier);
        }
    }

    /// <summary> The work-size texels: <see cref="TextureDecoder.Downscale"/>'s power-of-two blocks, where every work texel takes the island
    /// of its block's centre texel and averages (colour and alpha) only the block's texels of that island, so island edges keep their colour. </summary>
    private static (byte[] Pixels, int[] Domain, int Width, int Height, int Factor) WorkTexels(byte[] bgra, int[] dom, int fullW, int fullH)
    {
        var factor = 1;
        while (Math.Max(fullW, fullH) / factor > WorkLimit)
            factor <<= 1;
        if (factor == 1)
            return (bgra, dom, fullW, fullH, 1);
        int w = Math.Max(1, fullW / factor), h = Math.Max(1, fullH / factor);
        var px = new byte[w * h * 4];
        var domLo = new int[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int x0 = x * factor, y0 = y * factor, x1 = Math.Min(fullW, x0 + factor), y1 = Math.Min(fullH, y0 + factor);
                var d = dom[Math.Min(y0 + factor / 2, y1 - 1) * fullW + Math.Min(x0 + factor / 2, x1 - 1)];
                long b = 0, g = 0, r = 0, a = 0;
                var count = 0;
                for (var sy = y0; sy < y1; sy++)
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var i = sy * fullW + sx;
                        if (dom[i] != d)
                            continue;
                        b += bgra[i * 4];
                        g += bgra[i * 4 + 1];
                        r += bgra[i * 4 + 2];
                        a += bgra[i * 4 + 3];
                        count++;
                    }
                var o = (y * w + x) * 4;
                (px[o], px[o + 1], px[o + 2], px[o + 3]) = ((byte)(b / count), (byte)(g / count), (byte)(r / count), (byte)(a / count));
                domLo[y * w + x] = d;
            }
        return (px, domLo, w, h, factor);
    }

    /// <summary> The work texel (block) of every full-size texel along one axis. </summary>
    private static int[] BlockMap(int full, int factor, int lo)
    {
        var map = new int[full];
        for (var t = 0; t < full; t++)
            map[t] = Math.Min(t / factor, lo - 1);
        return map;
    }

    private static bool AnyOpaque(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4)
            if (bgra[i] >= 128)
                return true;
        return false;
    }

    private static Vector3 Srgb(byte[] bgra, int i) => new(bgra[i * 4 + 2] / 255f, bgra[i * 4 + 1] / 255f, bgra[i * 4] / 255f);

    private static int Wrap(int v, int n) => v >= 0 && v < n ? v : ((v % n) + n) % n;
}
