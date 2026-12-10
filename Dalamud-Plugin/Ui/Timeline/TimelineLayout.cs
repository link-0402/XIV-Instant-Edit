using System.Collections.Immutable;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>One lane of the drawn timeline and the rows it takes; overlapping events stack into extra rows.</summary>
internal readonly record struct TimelineLaneRows(TimelineLane Lane, int FirstRow, int Rows)
{
    public int EndRow => FirstRow + Rows;
    public bool Contains(int row) => row >= FirstRow && row < EndRow;
}

/// <summary>
/// One bone layer row: the layer at <paramref name="Layer"/> in the document's layers (-1 for the row under the
/// layers, "+ Add layer"), or with <paramref name="Bone"/> one bone's keys of it, under its row.
/// </summary>
internal readonly record struct TimelineMotionRow(int Layer, string? Bone = null);

/// <summary>
/// Which row every event of a document is drawn in. Built once per document, not per frame, and
/// independent of the zoom: an event occupies [Start, Start + max(Duration, visible length, 1)), and
/// events whose spans overlap inside a lane are packed greedily into sub-rows. A motion the game plays
/// at its own speed counts as lasting what it plays (<see cref="Shown"/>). No ImGui or Dalamud dependencies.
/// </summary>
internal sealed class TimelineLayout
{
    /// <summary>Lanes the editor always shows, even empty: the motion and every lane an Add can fill.</summary>
    public static readonly ImmutableArray<TimelineLane> FixedLanes =
        [TimelineLane.Motion, TimelineLane.Expression, TimelineLane.LipSync, TimelineLane.Sound, TimelineLane.Effect, TimelineLane.Prop];

    /// <summary>How many rows tall the clip band and each layer's own row are; every other row is one.</summary>
    public const float TallRow = 1.5f;

    private readonly Dictionary<string, int> indexByKey;
    private readonly int[] rows;
    private readonly int[] ends;
    private readonly TimelineEvent[] shown;
    private readonly ImmutableArray<TimelineMotionRow> motionRows;
    private readonly int[] layerRows;
    // Where each row starts, in rows from the first, and the total after the last (RowCount + 1 entries).
    private readonly float[] tops;

    public TimelineDocument Document { get; }
    public ImmutableArray<TimelineLaneRows> Lanes { get; }

    /// <summary>Every row: the event lanes' and, below them, the bone layers'.</summary>
    public int RowCount { get; }

    /// <summary>The first bone layer row, right below the event lanes.</summary>
    public int MotionFirstRow { get; }

    /// <summary>
    /// The bone layer rows: one per layer, in the order they apply, each unfolded layer followed by one
    /// row per bone its keys name, then the row a new layer is added from. None on an expression's own
    /// timeline, whose face takes no bone layers.
    /// </summary>
    public int MotionRows => motionRows.Length;

    private TimelineLayout(TimelineDocument document, ImmutableArray<TimelineLaneRows> lanes, int rowCount,
        int[] rows, int[] ends, TimelineEvent[] shown, Dictionary<string, int> indexByKey, int motionFirstRow,
        ImmutableArray<TimelineMotionRow> motionRows, int[] layerRows, int tallRow = -1)
    {
        Document = document;
        Lanes = lanes;
        RowCount = rowCount;
        MotionFirstRow = motionFirstRow;
        this.rows = rows;
        this.ends = ends;
        this.shown = shown;
        this.indexByKey = indexByKey;
        this.motionRows = motionRows;
        this.layerRows = layerRows;
        tops = new float[rowCount + 1];
        for (var row = 0; row < rowCount; row++)
            tops[row + 1] = tops[row] + (LayerIndexAt(row) >= 0 || row == tallRow ? TallRow : 1);
    }

    /// <summary>The row of a prop view's Motion band, which says what the prop's motion starts from: its first.</summary>
    public const int MotionBandRow = 0;

    /// <summary>Whether <paramref name="row"/> is the Motion band of a prop's view (<see cref="TimelineDocument.Prop"/>); never on another document.</summary>
    public bool IsMotionBand(int row) => Document.Prop != null && row == MotionBandRow;

    /// <summary>Whether <paramref name="row"/> is a bone layer row, a layer's own or one of its bones'.</summary>
    public bool IsMotionRow(int row) => row >= MotionFirstRow && row < MotionFirstRow + MotionRows;

    /// <summary>What the bone layer row <paramref name="row"/> shows, or null for any other row.</summary>
    public TimelineMotionRow? MotionRowAt(int row) => IsMotionRow(row) ? motionRows[row - MotionFirstRow] : null;

    /// <summary>The index in the document's layers of the layer whose own row is <paramref name="row"/>, or -1 (a bone, empty or event row).</summary>
    public int LayerIndexAt(int row) => MotionRowAt(row) is { Bone: null, Layer: var layer } ? layer : -1;

    /// <summary>The layer and bone of the bone row <paramref name="row"/>, or null for any other row.</summary>
    public (int Layer, string Bone)? BoneAt(int row) => MotionRowAt(row) is { Bone: { } bone, Layer: var layer } ? (layer, bone) : null;

    /// <summary>How many layers have rows: every layer, or none on an expression's own timeline.</summary>
    public int LayerCount => layerRows.Length;

    /// <summary>The row the layer at <paramref name="index"/> is drawn in.</summary>
    public int LayerRow(int index) => layerRows[index];

    /// <summary>How many bone rows the layer at <paramref name="index"/> shows under it: none while it is folded.</summary>
    public int BoneRows(int index) => (index + 1 < layerRows.Length ? layerRows[index + 1] : MotionFirstRow + MotionRows - 1) - layerRows[index] - 1;

    /// <summary>Whether the layer can unfold into bone rows: an offset or pose with keys, or the Motion keys layer. Amplitudes, fixes, swings, smooth motions, noises, links, repeats, balances and penetrations have none.</summary>
    public static bool Unfolds(MotionLayer layer) => layer.Kind is not (MotionLayerKind.Amplitude or MotionLayerKind.Fix or MotionLayerKind.Swing or MotionLayerKind.Smooth or
        MotionLayerKind.Noise or MotionLayerKind.Link or MotionLayerKind.Repeat or MotionLayerKind.Balance or MotionLayerKind.Penetration or MotionLayerKind.Impact or
        MotionLayerKind.Jiggle or MotionLayerKind.Tail) && (MotionEdits.IsMotionKeys(layer) || layer.Keys.Any(key => !key.Bones.IsEmpty));

    /// <summary>
    /// Lays out <paramref name="doc"/>. <paramref name="visibleLength"/> gives the frames an event
    /// visibly takes beyond its duration (a sound's play length, a label); null counts only durations
    /// and Async VFX stops (<see cref="TimelineEffectEdit.Stop"/>).
    /// <paramref name="motionFrames"/> gives facial motions' own lengths by name (see
    /// <see cref="TimelineDocument.PlayedFrames"/>); without it they count what they store. The layers
    /// keyed in <paramref name="unfolded"/> get a row per bone, in <paramref name="boneOrder"/> (see
    /// <see cref="MotionEdits.KeyBones"/>). The Motion keys layer also gets a row for each of
    /// <paramref name="markerBones"/> its keys don't cover, all its rows in <paramref name="boneOrder"/>, those it doesn't
    /// know last (keyed ones first, then the rest as given). The row of the event <paramref name="tallEvent"/> (lips whose weight is
    /// edited) is <see cref="TallRow"/> tall too.
    /// </summary>
    public static TimelineLayout Build(TimelineDocument doc, Func<TimelineEvent, int>? visibleLength = null,
        IReadOnlyDictionary<string, int>? motionFrames = null, IReadOnlySet<string>? unfolded = null,
        IReadOnlyDictionary<string, int>? boneOrder = null, IReadOnlyList<string>? markerBones = null, string? tallEvent = null)
    {
        var events = doc.Events.IsDefault ? [] : doc.Events;
        var rows = new int[events.Length];
        var ends = new int[events.Length];
        var shown = new TimelineEvent[events.Length];
        var indexByKey = new Dictionary<string, int>(events.Length, StringComparer.Ordinal);
        var present = new bool[(int)TimelineLane.Other + 1];
        for (var index = 0; index < events.Length; index++)
        {
            var ev = events[index];
            // The game ignores the length a motion at its own speed stores: a face shows until the
            // next face or the end, a lip motion for its own length.
            if (doc.PlayedFrames(ev, motionFrames) is var played && played != ev.Duration)
                ev = ev with { Duration = played };
            shown[index] = ev;
            // Saturating: mods use int32 durations such as 9999999 for "until the end". An Async VFX with a stop shows a bar to it.
            var stop = ev.Magic == "C173" && ev.Look?.Stop is { } frames ? frames : 0;
            ends[index] = (int)Math.Min(int.MaxValue, (long)ev.Start + Math.Max(Math.Max(Math.Max(ev.Duration, visibleLength?.Invoke(ev) ?? 0), stop), 1));
            indexByKey.TryAdd(ev.Key, index);
            present[LaneIndex(ev.Lane)] = true;
        }

        var lanes = ImmutableArray.CreateBuilder<TimelineLaneRows>();
        // A prop's view has no event lanes: its first row is the Motion band, and its layers follow.
        var prop = doc.Prop != null;
        var next = prop ? MotionBandRow + 1 : 0;
        var subRowEnds = new List<int>();
        for (var lane = TimelineLane.Motion; lane <= TimelineLane.Other && !prop; lane++)
        {
            if (lane == TimelineLane.Other && !present[(int)lane])
                continue;
            // Earliest start first, then item order, so packing is stable across edits elsewhere.
            var members = Enumerable.Range(0, events.Length).Where(index => Normalize(events[index].Lane) == lane)
                .OrderBy(index => events[index].Start).ThenBy(index => index);
            subRowEnds.Clear();
            foreach (var index in members)
            {
                var row = subRowEnds.FindIndex(end => end <= events[index].Start);
                if (row < 0)
                {
                    row = subRowEnds.Count;
                    subRowEnds.Add(0);
                }
                subRowEnds[row] = ends[index];
                rows[index] = next + row;
            }
            var count = Math.Max(1, subRowEnds.Count);
            lanes.Add(new TimelineLaneRows(lane, next, count));
            next += count;
        }
        var motionFirst = next;
        var motion = ImmutableArray.CreateBuilder<TimelineMotionRow>();
        // An expression's own timeline has no motion; a face session's layers are the face's.
        var layered = doc.Layered;
        var layerRows = new int[layered ? doc.Motion.Length : 0];
        for (var index = 0; index < layerRows.Length; index++)
        {
            var layer = doc.Motion[index];
            layerRows[index] = motionFirst + motion.Count;
            motion.Add(new TimelineMotionRow(index));
            if (unfolded != null && unfolded.Contains(layer.Key) && Unfolds(layer))
            {
                var bones = MotionEdits.KeyBones(layer, boneOrder);
                if (markerBones is { Count: > 0 } && MotionEdits.IsMotionKeys(layer))
                    bones = [.. bones.Concat(markerBones).Distinct(StringComparer.Ordinal)
                        .Select((bone, at) => (bone, at)).OrderBy(item => boneOrder != null && boneOrder.TryGetValue(item.bone, out var place) ? place : int.MaxValue)
                        .ThenBy(item => item.at).Select(item => item.bone)];
                foreach (var bone in bones)
                    motion.Add(new TimelineMotionRow(index, bone));
            }
        }
        // The row under the layers, which "+ Add layer" names.
        if (layered)
            motion.Add(new TimelineMotionRow(-1));
        var tallRow = prop ? MotionBandRow : tallEvent != null && indexByKey.TryGetValue(tallEvent, out var tall) ? rows[tall] : -1;
        return new TimelineLayout(doc, lanes.ToImmutable(), next + motion.Count, rows, ends, shown, indexByKey, motionFirst,
            motion.ToImmutable(), layerRows, tallRow);
    }

    /// <summary>The index of the event with <paramref name="key"/> in the document's events, or -1.</summary>
    public int IndexOf(string key) => indexByKey.TryGetValue(key, out var index) ? index : -1;

    /// <summary>The row the event at <paramref name="index"/> is drawn in.</summary>
    public int RowOf(int index) => rows[index];

    /// <summary>The frame where the event at <paramref name="index"/> stops taking space in its row.</summary>
    public int EndOf(int index) => ends[index];

    /// <summary>
    /// The event at <paramref name="index"/> as it is drawn and grabbed: a motion at its own speed
    /// lasts what the game plays (<see cref="TimelineDocument.PlayedFrames"/>) instead of the length
    /// it stores. Every other event is the document's own.
    /// </summary>
    public TimelineEvent Shown(int index) => shown[index];

    public TimelineLaneRows? Lane(TimelineLane lane)
    {
        lane = Normalize(lane);
        foreach (var item in Lanes)
            if (item.Lane == lane)
                return item;
        return null;
    }

    /// <summary>The lane drawn in <paramref name="row"/>, or null outside the rows.</summary>
    public TimelineLaneRows? LaneAt(int row)
    {
        foreach (var lane in Lanes)
            if (lane.Contains(row))
                return lane;
        return null;
    }

    /// <summary>
    /// The top of <paramref name="row"/> below a ruler of <paramref name="rulerHeight"/>, with the rows scrolled up by
    /// <paramref name="scrollY"/>; a layer's own row is <see cref="TallRow"/> rows of <paramref name="rowHeight"/> tall.
    /// </summary>
    public float RowTop(int row, float rowHeight, float rulerHeight, float scrollY = 0) => rulerHeight + Offset(row) * rowHeight - scrollY;

    /// <summary>How tall <paramref name="row"/> is: <see cref="TallRow"/> rows for a layer's own row, else one.</summary>
    public float RowHeight(int row, float rowHeight) => (row >= 0 && row < RowCount ? tops[row + 1] - tops[row] : 1) * rowHeight;

    /// <summary>The height of every row together.</summary>
    public float RowsHeight(float rowHeight) => tops[RowCount] * rowHeight;

    // Rows past either end count one each.
    private float Offset(int row) => row <= 0 ? row : row >= RowCount ? tops[RowCount] + (row - RowCount) : tops[row];

    /// <summary>The row at <paramref name="y"/>, or -1 on the ruler or below the last row.</summary>
    public int RowAt(float y, float rowHeight, float rulerHeight, float scrollY = 0)
    {
        if (y < rulerHeight || rowHeight <= 0 || !float.IsFinite(y))
            return -1;
        var at = (y - rulerHeight + scrollY) / rowHeight;
        if (!(at >= 0) || at >= tops[RowCount])
            return -1;
        // The last row starting at or above it.
        var found = Array.BinarySearch(tops, 0, RowCount, at);
        return found >= 0 ? found : ~found - 1;
    }

    /// <summary>The height of the ruler and every row.</summary>
    public float Height(float rowHeight, float rulerHeight) => rulerHeight + RowsHeight(rowHeight);

    /// <summary>The top and bottom of a lane's rows, or (0, 0) when the lane is not shown.</summary>
    public (float Top, float Bottom) LaneSpan(TimelineLane lane, float rowHeight, float rulerHeight, float scrollY = 0) =>
        Lane(lane) is { } span
            ? (RowTop(span.FirstRow, rowHeight, rulerHeight, scrollY), RowTop(span.EndRow, rowHeight, rulerHeight, scrollY))
            : (0, 0);

    /// <summary>Lanes outside the enum (from a newer reader) are drawn with Other.</summary>
    private static TimelineLane Normalize(TimelineLane lane) => lane <= TimelineLane.Other ? lane : TimelineLane.Other;

    private static int LaneIndex(TimelineLane lane) => (int)Normalize(lane);
}
