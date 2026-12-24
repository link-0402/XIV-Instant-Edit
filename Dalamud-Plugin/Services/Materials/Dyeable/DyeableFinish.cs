using System.Numerics;
using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary>
/// A diffuse split into its automatic parts, before any edit by hand: what <see cref="DyeableParts.Finish"/> makes the analysis from,
/// as often as the edits change. Parts are numbered by id: the colour parts, then the masks' parts. Nothing in it is changed.
/// </summary>
internal sealed class DyeableSplit
{
    public required DecodedTexture Diffuse { get; init; }
    public required bool WholeTexture { get; init; }
    public required float Tolerance { get; init; }

    /// <summary> The size the parts are found at, and how many full-size texels one side of a work texel is. </summary>
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Factor { get; init; }

    /// <summary> The work texels: their colours, and the UV island of each one no mask has (-1: none). </summary>
    public required byte[] Pixels { get; init; }
    public required Vector3[] Lab { get; init; }
    public required int[] Island { get; init; }

    /// <summary> The colour part per work texel (-1: none), how many there are, the part each sits inside and whether the cap merged any. </summary>
    public required int[] PartOf { get; init; }
    public required int Colours { get; init; }
    public required int?[] Inside { get; init; }
    public required bool Merged { get; init; }

    /// <summary> The full-size texels no mask has by island, the masks' stamp (see MaskStamps) and the masks that make a part. </summary>
    public required int[] Remainder { get; init; }
    public required byte[] Stamp { get; init; }
    public required IReadOnlyList<DyeablePartMask> Masks { get; init; }
    public required (Vector3[] Mean, Vector3[] Bright, bool[] Flat) MaskColours { get; init; }

    /// <summary> Per automatic part, its full-size texels (a colour part's counted from the work texels) and the pair its size gives it. </summary>
    public required long[] Count { get; init; }
    public required int[] AutoPair { get; init; }

    /// <summary> How many automatic parts there are. </summary>
    public int Automatic => Colours + Masks.Count;

    private (int[] Region, int[] Area)? _regions;

    /// <summary> A reference to an automatic part: a mask's name, or a point well inside the colour part's largest area. </summary>
    public DyeableRef RefOf(int id)
    {
        if (id >= Colours)
        {
            var name = Masks[id - Colours].Name;
            return new DyeableRef(Mask: name, Nth: Masks.Take(id - Colours).Count(m => m.Name == name));
        }
        var (region, area) = _regions ??= DiffuseGrouping.TexelComponents(PartOf, Island, Width, Height);
        var largest = -1;
        for (var i = 0; i < region.Length; i++)
            if (PartOf[i] == id && (largest < 0 || area[region[i]] > area[largest]))
                largest = region[i];
        double sumX = 0, sumY = 0;
        for (var i = 0; i < region.Length; i++)
            if (largest >= 0 && region[i] == largest)
                (sumX, sumY) = (sumX + i % Width, sumY + i / Width);
        var (best, at) = (double.MaxValue, 0);
        for (var i = 0; i < region.Length; i++)
        {
            if (largest < 0 || region[i] != largest)
                continue;
            double dx = i % Width - sumX / area[largest], dy = i / Width - sumY / area[largest];
            if (dx * dx + dy * dy < best)
                (best, at) = (dx * dx + dy * dy, i);
        }
        return new DyeableRef(X: (at % Width + 0.5f) / Width, Y: (at / Width + 0.5f) / Height);
    }

    /// <summary> The automatic part a reference names, or null when it names none here. A point no colour part has (a mask covers it now,
    /// or the UVs changed) names the nearest one. </summary>
    public int? Find(DyeableRef part)
    {
        if (part.Mask != null)
        {
            var before = part.Nth;
            for (var k = 0; k < Masks.Count; k++)
                if (Masks[k].Name == part.Mask && before-- == 0)
                    return Colours + k;
            return null;
        }
        if (part.Hand >= 0 || Colours == 0)
            return null;
        int x = Math.Clamp((int)(part.X * Width), 0, Width - 1), y = Math.Clamp((int)(part.Y * Height), 0, Height - 1);
        if (PartOf[y * Width + x] is >= 0 and var id)
            return id;
        var (nearest, best) = ((int?)null, long.MaxValue);
        for (var i = 0; i < PartOf.Length; i++)
        {
            long dx = i % Width - x, dy = i / Width - y;
            if (PartOf[i] >= 0 && dx * dx + dy * dy < best)
                (nearest, best) = (PartOf[i], dx * dx + dy * dy);
        }
        return nearest;
    }
}

/// <summary>
/// Where a preview's parts lie, for picking them: per work texel the id of its part (-1: unused) and the mask that has it (-1: none),
/// per mask the part it went to, and per pair the id of its part (-1: none). Ids are the split's, then the hand parts.
/// </summary>
internal sealed record DyeableMap(int Width, int Height, int[] IdOf, int[] MaskOf, int[] MaskGoes, int[] IdOfPair, long[] Count);

internal static partial class DyeableParts
{
    /// <summary> The parts after the edits: per work texel and per mask the id of its part, and per id its texels, its pair (-1: no such part),
    /// the part it was merged into by the cap and whether it was changed by hand. </summary>
    private sealed record Placed(int[] IdOf, int[] MaskGoes, long[] Count, int[] Pair, int[] Into, bool[] Edited, bool Merged);

    /// <summary>
    /// The analysis of a split diffuse with the edits made by hand. With <paramref name="preview"/> it stays at the work size and carries
    /// a <see cref="DyeableMap"/>: the same parts, pairs and colours as at full size, in a fraction of the time.
    /// </summary>
    public static DyeableAnalysis Finish(DyeableSplit split, DyeableEdits? edits, bool preview = false, CancellationToken cancel = default)
    {
        int width = preview ? split.Width : split.Diffuse.Width, height = preview ? split.Height : split.Diffuse.Height;
        if (split.Automatic == 0)
            return new DyeableAnalysis(width, height, new int[width * height], [], false, split.WholeTexture);
        var placed = Place(split, edits);
        var n = placed.Pair.Length;
        cancel.ThrowIfCancellationRequested();

        // the parts with colour texels, numbered densely for the colours and the upsampling
        var hasColour = new bool[n];
        foreach (var id in placed.IdOf)
            if (id >= 0)
                hasColour[id] = true;
        var colourIds = Enumerable.Range(0, n).Where(id => hasColour[id]).ToArray();
        var dense = new int[n];
        for (var c = 0; c < colourIds.Length; c++)
            dense[colourIds[c]] = c;
        var labels = new int[placed.IdOf.Length];
        for (var i = 0; i < labels.Length; i++)
            labels[i] = placed.IdOf[i] < 0 ? -1 : dense[placed.IdOf[i]];
        var solid = new bool[labels.Length];
        Array.Fill(solid, true);
        var colours = PartColours(labels, split.Pixels, split.Lab, solid, colourIds.Length);
        cancel.ThrowIfCancellationRequested();

        if (!preview && split.Factor > 1)
            labels = UpsampleLabels(labels, split.Island, split.Lab, split.Width, split.Height, split.Factor, split.Remainder, width, height, split.Diffuse.Bgra, colours.MeanLab);
        for (var i = 0; i < labels.Length; i++)
            if (labels[i] >= 0)
                labels[i] = placed.Pair[colourIds[labels[i]]];
        var maskAt = split.Masks.Count > 0 && preview ? MasksAtWork(split) : null;
        if (split.Masks.Count > 0)
            for (var i = 0; i < labels.Length; i++)
                if ((maskAt?[i] ?? split.Stamp[i]) is var mark && mark != NoMask)
                    labels[i] = placed.Pair[placed.MaskGoes[mark & ~UsedBit]];
        cancel.ThrowIfCancellationRequested();
        Dilate(labels, null, width, height, int.MaxValue);
        if (labels.Length > 0 && labels[0] < 0)
            Array.Clear(labels); // nothing labelled at all

        var share = new float[n];
        if (split.Masks.Count == 0)
        {
            for (var c = 0; c < colourIds.Length; c++)
                share[colourIds[c]] = colours.Share[c];
        }
        else
        {
            var count = placed.Count;
            if (!preview)
            {
                var ofPair = new long[MaxParts];
                for (var i = 0; i < labels.Length; i++)
                    if (split.Remainder[i] >= 0 || split.Stamp[i] != NoMask && (split.Stamp[i] & UsedBit) != 0)
                        ofPair[labels[i]]++;
                count = placed.Pair.Select(p => p >= 0 ? ofPair[p] : 0).ToArray();
            }
            var used = count.Sum();
            for (var id = 0; id < n; id++)
                share[id] = used > 0 ? (float)((double)count[id] / used) : 0f;
        }

        var channel = DyeChannels(split, placed);
        var parts = new List<DyeablePart>();
        for (var id = 0; id < n; id++)
        {
            if (placed.Pair[id] < 0)
                continue;
            // the larger of what it holds gives its colours: its colour texels, or a mask that went to it
            var (mask, maskCount) = (-1, 0L);
            for (var k = 0; k < split.Masks.Count; k++)
                if (placed.MaskGoes[k] == id && split.Count[split.Colours + k] > maskCount)
                    (mask, maskCount) = (k, split.Count[split.Colours + k]);
            var fromMask = mask >= 0 && (!hasColour[id] || 2 * maskCount > placed.Count[id]);
            var (mean, bright, flat) = fromMask
                ? (split.MaskColours.Mean[mask], split.MaskColours.Bright[mask], split.MaskColours.Flat[mask])
                : (colours.Mean[dense[id]], colours.Bright[dense[id]], colours.Flat[dense[id]]);
            int? inside = id < split.Colours && split.Inside[id] is { } around && placed.Into[around] is var outer && outer != id && placed.Pair[outer] >= 0
                ? placed.Pair[outer] : null;
            parts.Add(new DyeablePart(placed.Pair[id], mean, bright, share[id], inside, channel[id], flat,
                id >= split.Colours && id < split.Automatic ? split.Masks[id - split.Colours].Name : null, placed.Edited[id]));
        }
        parts.Sort((a, b) => a.Pair.CompareTo(b.Pair));

        DyeableMap? map = null;
        if (preview)
        {
            var idOfPair = new int[MaxParts];
            Array.Fill(idOfPair, -1);
            for (var id = 0; id < n; id++)
                if (placed.Pair[id] >= 0)
                    idOfPair[placed.Pair[id]] = id;
            var maskOf = new int[labels.Length];
            Array.Fill(maskOf, -1);
            for (var i = 0; maskAt != null && i < labels.Length; i++)
                if (maskAt[i] != NoMask && (maskAt[i] & UsedBit) != 0)
                {
                    maskOf[i] = maskAt[i] & ~UsedBit;
                    placed.IdOf[i] = placed.MaskGoes[maskOf[i]];
                }
            map = new DyeableMap(width, height, placed.IdOf, maskOf, placed.MaskGoes, idOfPair, placed.Count);
        }
        return new DyeableAnalysis(width, height, labels, parts, placed.Merged, split.WholeTexture, map);
    }

    /// <summary> The masks' stamp at the centre of every work texel's block, where the work texels take their island. </summary>
    private static byte[] MasksAtWork(DyeableSplit split)
    {
        int fullW = split.Diffuse.Width, fullH = split.Diffuse.Height;
        var at = new byte[split.Width * split.Height];
        for (var y = 0; y < split.Height; y++)
            for (var x = 0; x < split.Width; x++)
                at[y * split.Width + x] = split.Stamp[Math.Min(y * split.Factor + split.Factor / 2, fullH - 1) * fullW + Math.Min(x * split.Factor + split.Factor / 2, fullW - 1)];
        return at;
    }

    /// <summary> The dye channel per id: the masks' picks first, then each dye no pick took to the largest part without one, masks on Auto included. </summary>
    private static int[] DyeChannels(DyeableSplit split, Placed placed)
    {
        var channel = new int[placed.Pair.Length];
        Array.Fill(channel, -1);
        DyeablePick PickOf(int id) => id >= split.Colours && id < split.Automatic ? split.Masks[id - split.Colours].Pick : DyeablePick.Auto;
        var alive = Enumerable.Range(0, channel.Length).Where(id => placed.Pair[id] >= 0).ToArray();
        var picked = new bool[2];
        foreach (var id in alive)
            if (PickOf(id) is DyeablePick.Dye1 or DyeablePick.Dye2)
            {
                channel[id] = PickOf(id) == DyeablePick.Dye1 ? 0 : 1;
                picked[channel[id]] = true;
            }
        var free = Enumerable.Range(0, 2).Where(c => !picked[c]).ToArray();
        var next = 0;
        foreach (var id in alive.OrderByDescending(id => placed.Count[id]).ThenBy(id => id < split.Automatic ? split.AutoPair[id] : id))
            if (next < free.Length && PickOf(id) == DyeablePick.Auto)
                channel[id] = free[next++];
        return channel;
    }

    /// <summary>
    /// Puts every work texel and mask in its part and gives the parts their pairs: pinned ones first, then each automatic part the pair
    /// its size gives it, so one edit never renumbers the others. Above <see cref="MaxParts"/> parts (a stricter grouping under hand
    /// parts), the smallest automatic colour parts join the part nearest in colour.
    /// </summary>
    private static Placed Place(DyeableSplit split, DyeableEdits? edits)
    {
        var hands = edits?.Parts ?? [];
        var n = split.Automatic + hands.Count;
        var goes = new int[hands.Count];
        for (var h = 0; h < goes.Length; h++)
            goes[h] = hands[h].Joins is { } joined && split.Find(joined) is { } to ? to : split.Automatic + h;
        int? Resolved(DyeableRef part) => part.Hand < 0 ? split.Find(part) : part.Hand < goes.Length ? goes[part.Hand] : null;

        var edited = new bool[n];
        var idOf = (int[])split.PartOf.Clone();
        if (hands.Count > 0)
        {
            var labels = edits!.LabelsAt(split.Width, split.Height);
            for (var i = 0; i < idOf.Length; i++)
            {
                if (idOf[i] < 0 || labels[i] == 0 || labels[i] > goes.Length || goes[labels[i] - 1] == idOf[i])
                    continue;
                idOf[i] = goes[labels[i] - 1];
                edited[idOf[i]] = true;
            }
        }
        var maskGoes = Enumerable.Range(split.Colours, split.Masks.Count).ToArray();
        foreach (var move in edits?.Masks ?? [])
            if (split.Find(move.Mask) is { } own && Resolved(move.To) is { } to && to != own)
            {
                maskGoes[own - split.Colours] = to;
                edited[to] = true;
            }

        var count = new long[n];
        var colourCount = new int[n];
        foreach (var id in idOf)
            if (id >= 0)
                colourCount[id]++;
        for (var id = 0; id < n; id++)
            count[id] = (long)colourCount[id] * split.Factor * split.Factor;
        for (var k = 0; k < maskGoes.Length; k++)
            count[maskGoes[k]] += split.Count[split.Colours + k];

        var into = Enumerable.Range(0, n).ToArray();
        var over = count.Count(c => c > 0) - MaxParts;
        if (over > 0)
        {
            var solid = new bool[idOf.Length];
            Array.Fill(solid, true);
            var mean = PartColours(idOf, split.Pixels, split.Lab, solid, n).MeanLab;
            for (; over > 0; over--)
            {
                // masks make at most MaxParts - 1 parts, so at least two parts with colour texels are left here
                var live = Enumerable.Range(0, n).Where(id => colourCount[id] > 0).ToArray();
                var least = live.OrderBy(id => id < split.Colours ? 0 : id >= split.Automatic ? 1 : 2).ThenBy(id => count[id]).First();
                var nearest = live.Where(id => id != least).MinBy(id => Vector3.DistanceSquared(mean[id], mean[least]));
                mean[nearest] = (mean[nearest] * colourCount[nearest] + mean[least] * colourCount[least]) / (colourCount[nearest] + colourCount[least]);
                (count[nearest], count[least]) = (count[nearest] + count[least], 0);
                (colourCount[nearest], colourCount[least]) = (colourCount[nearest] + colourCount[least], 0);
                edited[nearest] |= edited[least];
                for (var id = 0; id < n; id++)
                    if (into[id] == least)
                        into[id] = nearest;
            }
            for (var i = 0; i < idOf.Length; i++)
                if (idOf[i] >= 0)
                    idOf[i] = into[idOf[i]];
            for (var k = 0; k < maskGoes.Length; k++)
                maskGoes[k] = into[maskGoes[k]];
        }

        var pair = new int[n];
        Array.Fill(pair, -1);
        var taken = new bool[MaxParts];
        void Give(int id, int p) => (pair[id], taken[p]) = (p, true);
        foreach (var pin in edits?.Pins ?? [])
            if (pin.Pair is >= 0 and < MaxParts && !taken[pin.Pair] && Resolved(pin.Part) is { } named && into[named] is var id && count[id] > 0 && pair[id] < 0)
            {
                Give(id, pin.Pair);
                edited[id] = true;
            }
        var order = Enumerable.Range(0, n).Where(id => count[id] > 0).OrderBy(id => id < split.Automatic ? split.AutoPair[id] : id).ToArray();
        foreach (var id in order)
            if (pair[id] < 0 && id < split.Automatic && !taken[split.AutoPair[id]])
                Give(id, split.AutoPair[id]);
        foreach (var id in order)
            if (pair[id] < 0)
            {
                // past the automatic pairs first: those never come free when a part is moved away
                var p = Array.IndexOf(taken, false, Math.Min(split.Automatic, MaxParts));
                Give(id, p >= 0 ? p : Array.IndexOf(taken, false));
            }
        return new Placed(idOf, maskGoes, count, pair, into, edited, split.Merged || into.Where((to, id) => to != id).Any());
    }
}
