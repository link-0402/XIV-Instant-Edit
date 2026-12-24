using InstantEdit.Services.Previews;

namespace InstantEdit.Services.Materials;

/// <summary> What a parts editor shows at once: the split, the preview analysis with its map, and the connected areas (one part on one UV
/// island) per work texel, -1 where unused or in a mask. </summary>
internal sealed record DyeableView(DyeableSplit Split, DyeableAnalysis Analysis, int[] Area)
{
    public DyeableMap Map => Analysis.Map!;

    /// <summary> The view of a split with the edits, or null when the diffuse has no parts. </summary>
    public static DyeableView? Of(DyeableSplit split, DyeableEdits? edits, CancellationToken cancel = default)
    {
        var analysis = DyeableParts.Finish(split, edits, preview: true, cancel);
        if (analysis.Map is not { } map)
            return null;
        var colour = new int[map.IdOf.Length];
        for (var i = 0; i < colour.Length; i++)
            colour[i] = map.MaskOf[i] >= 0 ? -1 : map.IdOf[i];
        return new DyeableView(split, analysis, DiffuseGrouping.TexelComponents(colour, split.Island, split.Width, split.Height).Region);
    }
}

/// <summary> What is selected: how many areas, their share of the used texels, the pair of the part they are exactly (null: not one whole
/// part), and per pair whether all or some of its part is selected. </summary>
internal sealed record DyeableSelection(int Areas, float Share, int? Whole, IReadOnlySet<int> All, IReadOnlySet<int> Some)
{
    public static readonly DyeableSelection None = new(0, 0f, null, new HashSet<int>(), new HashSet<int>());

    public bool Any => Areas > 0;
}

/// <summary>
/// Edits a dyeable diffuse's parts by hand: areas picked in the picture or whole parts in the list, moved to another part or a new
/// one, split by colour, or given another pair, with undo. It changes <see cref="Edits"/>; the caller makes the next
/// <see cref="DyeableView"/> from them and shows it with <see cref="Show"/>. A mask's part is picked and moved whole.
/// </summary>
internal sealed class DyeableEditing
{
    /// <summary> The smallest share of the selection a split makes a part of. </summary>
    private const double SplitShare = 0.005;

    /// <summary> The tolerances a split tries, as shares of the one the parts were found with. </summary>
    private static readonly float[] SplitSteps = [1f, 0.7f, 0.5f, 0.35f, 0.25f];

    private readonly Stack<DyeableEdits?> _undo = new();
    private readonly HashSet<int> _pickedMasks = [];
    private bool[] _picked = [];

    public DyeableEditing(DyeableEdits? edits = null) => Edits = edits;

    public DyeableEdits? Edits { get; private set; }

    public DyeableView? View { get; private set; }

    public DyeableSelection Selection { get; private set; } = DyeableSelection.None;

    public bool CanUndo => _undo.Count > 0;

    /// <summary> Whether there is a pair left for another part. </summary>
    public bool HasRoom => View is { } view && view.Analysis.Parts.Count < DyeableParts.MaxParts;

    /// <summary> Whether the selection may be split: it has colour texels, no mask, and a pair is left. </summary>
    public bool CanSplit => Selection.Any && _pickedMasks.Count == 0 && HasRoom;

    /// <summary> Takes the view made from the current edits. The selection stays, unless the parts were found another way. </summary>
    public void Show(DyeableView view)
    {
        if (!ReferenceEquals(View?.Split, view.Split))
        {
            _picked = new bool[view.Split.Width * view.Split.Height];
            _pickedMasks.Clear();
        }
        View = view;
        Count();
    }

    /// <summary> Whether a work texel is selected. </summary>
    public bool IsPicked(int texel) => _picked[texel] || View!.Map.MaskOf[texel] is >= 0 and var mask && _pickedMasks.Contains(mask);

    /// <summary> Selects the area at a point of the picture (0 to 1), or takes it out when it was; a point on nothing selects nothing. With
    /// <paramref name="add"/>, the rest of the selection stays. </summary>
    public void PickAt(float x, float y, bool add)
    {
        if (View is not { } view)
            return;
        if (TexelAt(x, y) is not { } at)
        {
            if (!add)
                ClearSelection();
            return;
        }
        if (view.Map.MaskOf[at] is >= 0 and var mask)
        {
            var had = _pickedMasks.Contains(mask) && (add || Selection.Areas == 1);
            if (!add)
                Unpick();
            if (had)
                _pickedMasks.Remove(mask);
            else
                _pickedMasks.Add(mask);
        }
        else
        {
            var area = view.Area[at];
            var had = add ? _picked[at] : Selection.Areas == 1 && _picked[at];
            if (!add)
                Unpick();
            for (var i = 0; i < _picked.Length; i++)
                if (view.Area[i] == area)
                    _picked[i] = !had;
        }
        Count();
    }

    /// <summary> Selects the part of a pair, or takes it out when it was selected. With <paramref name="add"/>, the rest of the selection stays. </summary>
    public void PickPart(int pair, bool add)
    {
        if (View is not { } view || view.Map.IdOfPair[pair] is not (>= 0 and var id))
            return;
        var had = add ? Selection.All.Contains(pair) : Selection.Whole == pair;
        if (!add)
            Unpick();
        for (var i = 0; i < _picked.Length; i++)
            if (view.Map.IdOf[i] == id && view.Map.MaskOf[i] < 0)
                _picked[i] = !had;
        for (var k = 0; k < view.Map.MaskGoes.Length; k++)
            if (view.Map.MaskGoes[k] == id)
                _ = had ? _pickedMasks.Remove(k) : _pickedMasks.Add(k);
        Count();
    }

    public void ClearSelection()
    {
        Unpick();
        Count();
    }

    /// <summary> Moves the selection into the part of a pair. </summary>
    public void MoveTo(int pair)
    {
        if (View is { } view && Selection.Any && view.Map.IdOfPair[pair] is >= 0 and var id)
            Move(view, id);
    }

    /// <summary> Makes the selection a part of its own, on the first free pair. </summary>
    public void MoveToNew()
    {
        if (View is { } view && Selection is { Any: true, Whole: null } && HasRoom)
            Move(view, null);
    }

    /// <summary> Gives the wholly selected part another pair; the part that has it takes this one's. </summary>
    public void ChangePair(int pair)
    {
        if (View is not { } view || Selection.Whole is not { } from || from == pair || pair is < 0 or >= DyeableParts.MaxParts)
            return;
        int id = view.Map.IdOfPair[from], other = view.Map.IdOfPair[pair];
        var pins = (Edits?.Pins ?? []).Where(p => p.Pair != from && p.Pair != pair && !(IdOf(view, p.Part) is { } pinned && (pinned == id || pinned == other))).ToList();
        pins.Add(new DyeablePin(pair, RefOf(view, id)));
        if (other >= 0)
            pins.Add(new DyeablePin(from, RefOf(view, other)));
        Change(DyeableEdits.Create(view.Split.Width, view.Split.Height, Labels(view), Edits?.Parts ?? [], Edits?.Masks ?? [], pins));
    }

    public void Undo()
    {
        if (!_undo.TryPop(out var before))
            return;
        Edits = before;
        ClearSelection();
    }

    /// <summary> Drops every edit; Undo brings them back. </summary>
    public void Reset()
    {
        if (Edits == null)
            return;
        Change(null);
        ClearSelection();
    }

    /// <summary> The selected work texels, for <see cref="SplitByColour"/> off the draw thread. </summary>
    public bool[] PickedTexels() => (bool[])_picked.Clone();

    /// <summary>
    /// Splits texels by colour: per work texel 0 for the largest colour (and every texel not picked), 1 and up for the others, at most
    /// <paramref name="room"/> of them. The first tolerance at which there are two is taken; null when there is only one colour.
    /// </summary>
    public static int[]? SplitByColour(DyeableSplit split, bool[] picked, int room, CancellationToken cancel = default)
    {
        int w = split.Width, x0 = w, y0 = split.Height, x1 = -1, y1 = -1, total = 0;
        for (var i = 0; i < picked.Length; i++)
        {
            if (!picked[i])
                continue;
            (x0, x1, y0, y1) = (Math.Min(x0, i % w), Math.Max(x1, i % w), Math.Min(y0, i / w), Math.Max(y1, i / w));
            total++;
        }
        if (total == 0 || room < 1)
            return null;
        // only the selection's box, so a small area takes no time
        int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
        var bgra = new byte[bw * bh * 4];
        var domain = new int[bw * bh];
        Array.Fill(domain, -1);
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
            {
                int from = y * w + x, to = (y - y0) * bw + x - x0;
                Array.Copy(split.Pixels, from * 4, bgra, to * 4, 4);
                if (picked[from])
                    domain[to] = split.Island[from];
            }
        var box = new DecodedTexture(bgra, bw, bh, bw, bh, 0, 1);
        foreach (var step in SplitSteps)
        {
            var found = DyeableParts.Split(box, domain, split.Tolerance * step, null, cancel);
            var least = Math.Max(1, SplitShare * total);
            // colour parts are numbered by size
            var kept = Enumerable.Range(0, found.Colours).Where(id => id > 0 && found.Count[id] >= least).Take(room).ToArray();
            if (kept.Length == 0)
                continue;
            var labels = new int[picked.Length];
            for (var y = y0; y <= y1; y++)
                for (var x = x0; x <= x1; x++)
                    labels[y * w + x] = Array.IndexOf(kept, found.PartOf[(y - y0) * bw + x - x0]) + 1;
            return labels;
        }
        return null;
    }

    /// <summary> Gives each colour a split found past the first a part of its own, and selects the first of those. </summary>
    public void ApplySplit(int[] split)
    {
        if (View is not { } view || split.Length != _picked.Length || split.Max() is not (> 0 and var count))
            return;
        var parts = (Edits?.Parts ?? []).ToList();
        var pins = (Edits?.Pins ?? []).ToList();
        if (parts.Count + count > DyeableEdits.MaxHands)
            return;
        var labels = Labels(view);
        for (var i = 0; i < split.Length; i++)
        {
            if (split[i] > 0)
                labels[i] = (byte)(parts.Count + split[i]);
            _picked[i] = split[i] == 1;
        }
        var free = FreePairs(view);
        for (var s = 0; s < count; s++)
        {
            if (s < free.Count)
                pins.Add(new DyeablePin(free[s], new DyeableRef(Hand: parts.Count)));
            parts.Add(new DyeableHandPart());
        }
        Change(DyeableEdits.Create(view.Split.Width, view.Split.Height, labels, parts, Edits?.Masks ?? [], pins));
    }

    /// <summary> The selection goes to part <paramref name="target"/>, or to a new part (null). </summary>
    private void Move(DyeableView view, int? target)
    {
        var split = view.Split;
        var parts = (Edits?.Parts ?? []).ToList();
        var pins = (Edits?.Pins ?? []).ToList();
        var masks = (Edits?.Masks ?? []).ToList();
        // the hand part the texels get: the target when it is one, else the one that joins it, made when there is none
        int hand;
        DyeableRef to;
        if (target is { } id && id >= split.Automatic)
        {
            hand = id - split.Automatic;
            to = new DyeableRef(Hand: hand);
        }
        else
        {
            var joins = target is { } auto ? split.RefOf(auto) : null;
            hand = joins != null && parts.FindIndex(p => p.Joins == joins) is >= 0 and var had ? had : parts.Count;
            to = joins ?? new DyeableRef(Hand: hand);
            if (hand >= DyeableEdits.MaxHands)
                return;
            if (hand == parts.Count)
                parts.Add(new DyeableHandPart(joins));
            if (target == null)
                pins.Add(new DyeablePin(FreePairs(view)[0], to));
        }
        var labels = Labels(view);
        for (var i = 0; i < labels.Length; i++)
            if (_picked[i])
                labels[i] = split.PartOf[i] == target ? (byte)0 : (byte)(hand + 1);
        foreach (var k in _pickedMasks)
        {
            var mask = split.RefOf(split.Colours + k);
            masks.RemoveAll(m => m.Mask == mask);
            if (split.Colours + k != target)
                masks.Add(new DyeableMaskMove(mask, to));
        }
        Change(DyeableEdits.Create(split.Width, split.Height, labels, parts, masks, pins));
    }

    private void Change(DyeableEdits? edits)
    {
        _undo.Push(Edits);
        Edits = edits;
    }

    private byte[] Labels(DyeableView view) => (byte[])(Edits?.LabelsAt(view.Split.Width, view.Split.Height).Clone() ?? new byte[_picked.Length]);

    private static DyeableRef RefOf(DyeableView view, int id) => id >= view.Split.Automatic ? new DyeableRef(Hand: id - view.Split.Automatic) : view.Split.RefOf(id);

    private int? IdOf(DyeableView view, DyeableRef part)
        => part.Hand < 0 ? view.Split.Find(part) : part.Hand >= Edits!.Parts.Count ? null : Edits.Parts[part.Hand].Joins is { } joined && view.Split.Find(joined) is { } id ? id : view.Split.Automatic + part.Hand;

    private static List<int> FreePairs(DyeableView view) => Enumerable.Range(0, DyeableParts.MaxParts).Where(p => view.Map.IdOfPair[p] < 0).ToList();

    private int? TexelAt(float x, float y)
    {
        if (View is not { } view || x is < 0 or >= 1 || y is < 0 or >= 1 || float.IsNaN(x) || float.IsNaN(y))
            return null;
        var at = (int)(y * view.Split.Height) * view.Split.Width + (int)(x * view.Split.Width);
        return view.Area.Length > 0 && view.Map.IdOf[at] >= 0 ? at : null;
    }

    private void Unpick()
    {
        Array.Clear(_picked);
        _pickedMasks.Clear();
    }

    private void Count()
    {
        if (View is not { Area.Length: > 0 } view)
        {
            Selection = DyeableSelection.None;
            return;
        }
        var map = view.Map;
        var texels = new Dictionary<int, long>();
        var areas = new HashSet<int>();
        for (var i = 0; i < _picked.Length; i++)
        {
            if (!_picked[i] || view.Area[i] < 0)
                continue;
            areas.Add(view.Area[i]);
            texels[map.IdOf[i]] = texels.GetValueOrDefault(map.IdOf[i]) + (long)view.Split.Factor * view.Split.Factor;
        }
        foreach (var k in _pickedMasks)
            texels[map.MaskGoes[k]] = texels.GetValueOrDefault(map.MaskGoes[k]) + view.Split.Count[view.Split.Colours + k];
        if (texels.Count == 0)
        {
            Selection = DyeableSelection.None;
            return;
        }
        var all = new HashSet<int>();
        var some = new HashSet<int>();
        for (var pair = 0; pair < map.IdOfPair.Length; pair++)
            if (map.IdOfPair[pair] is >= 0 and var id && texels.TryGetValue(id, out var picked))
                (picked == map.Count[id] ? all : some).Add(pair);
        Selection = new DyeableSelection(areas.Count + _pickedMasks.Count, (float)((double)texels.Values.Sum() / map.Count.Sum()),
            all.Count == 1 && some.Count == 0 ? all.First() : null, all, some);
    }
}
