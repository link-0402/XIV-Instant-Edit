using System.Collections.Immutable;
using System.Globalization;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The weight of lips made from a sound (<see cref="TimelineEvent.Weights"/>): points by frame from the lips' start that ease their
/// Mouth open up and down as a layer's weight does (<see cref="MotionEvaluator.WeightAt(ImmutableArray{MotionWeight}, float, float, float)"/>),
/// full at the lips' first and last frame unless a point is there. Points past the lips' end are kept but read as none.
/// No ImGui or Dalamud dependencies.
/// </summary>
internal static class LipWeights
{
    /// <summary>The weight of <paramref name="lips"/> at <paramref name="frame"/> from their start: 1 without points.</summary>
    public static float At(TimelineEvent lips, float frame) => MotionEvaluator.WeightAt(OnLips(lips), 0, lips.Duration, frame);

    /// <summary>The points of <paramref name="lips"/> on them, from their first frame to their last; empty for none.</summary>
    public static ImmutableArray<MotionWeight> OnLips(TimelineEvent lips) =>
        lips.Weights is not { IsDefaultOrEmpty: false } points ? []
        : points[^1].Frame <= lips.Duration ? points
        : [.. points.Where(point => point.Frame <= lips.Duration)];

    /// <summary>The index of the point of <paramref name="lips"/> at <paramref name="frame"/>, or -1.</summary>
    public static int Index(TimelineEvent lips, int frame)
    {
        if (lips.Weights is not { } points)
            return -1;
        for (var i = 0; i < points.Length; i++)
            if (points[i].Frame == frame)
                return i;
        return -1;
    }

    /// <summary>Whether two events' points are the same by content.</summary>
    public static bool Same(ImmutableArray<MotionWeight>? a, ImmutableArray<MotionWeight>? b) =>
        a is not { } x ? b is null : b is { } y && x.SequenceEqual(y);

    /// <summary>
    /// Sets the weight of the lips <paramref name="key"/> at <paramref name="frame"/> (kept on the lips) to <paramref name="value"/> (kept
    /// within 0 to 1), adding a point there or changing the one there. Unchanged for any other event, or a new point past
    /// <see cref="MotionEvaluator.MaxWeights"/>.
    /// </summary>
    public static TimelineDocument Set(TimelineDocument doc, string key, int frame, float value)
    {
        if (Find(doc, key) is not (var index, var lips) || !float.IsFinite(value))
            return doc;
        frame = Math.Clamp(frame, 0, Math.Max(0, lips.Duration));
        var point = new MotionWeight(frame, Math.Clamp(value, 0, 1));
        var points = lips.Weights ?? [];
        var at = Index(lips, frame);
        if (at >= 0 && points[at] == point || at < 0 && points.Length >= MotionEvaluator.MaxWeights)
            return doc;
        if (at >= 0)
            points = points.SetItem(at, point);
        else
        {
            var place = 0;
            while (place < points.Length && points[place].Frame < frame)
                place++;
            points = points.Insert(place, point);
        }
        return With(doc, index, lips, points);
    }

    /// <summary>
    /// Moves the point of the lips <paramref name="key"/> at <paramref name="frame"/> by <paramref name="delta"/> frames, never onto or past
    /// its neighbours or off the lips, and sets its value to <paramref name="value"/> when given. <paramref name="landed"/> is where it ends up.
    /// </summary>
    public static TimelineDocument Move(TimelineDocument doc, string key, int frame, int delta, float? value, out int landed)
    {
        landed = frame;
        if (Find(doc, key) is not (var index, var lips) || Index(lips, frame) is not (var at and >= 0))
            return doc;
        var points = lips.Weights!.Value;
        var end = Math.Max(0, lips.Duration);
        var low = at > 0 ? points[at - 1].Frame + 1 : 0;
        var high = Math.Min(at < points.Length - 1 ? points[at + 1].Frame - 1 : end, end);
        landed = Math.Clamp(frame + delta, low, Math.Max(low, high));
        var moved = new MotionWeight(landed, value is { } set && float.IsFinite(set) ? Math.Clamp(set, 0, 1) : points[at].Value);
        return moved == points[at] ? doc : With(doc, index, lips, points.SetItem(at, moved));
    }

    /// <summary>Deletes the point of the lips <paramref name="key"/> at <paramref name="frame"/>.</summary>
    public static TimelineDocument Delete(TimelineDocument doc, string key, int frame) =>
        Find(doc, key) is (var index, var lips) && Index(lips, frame) is var at and >= 0 ? With(doc, index, lips, lips.Weights!.Value.RemoveAt(at)) : doc;

    /// <summary>Deletes every point of the lips <paramref name="key"/>, so Mouth open holds over them again.</summary>
    public static TimelineDocument Clear(TimelineDocument doc, string key) =>
        Find(doc, key) is (var index, var lips) && lips.Weights != null ? With(doc, index, lips, []) : doc;

    /// <summary>The points as text, "frame:value" joined by ";"; "" for none.</summary>
    public static string Encode(ImmutableArray<MotionWeight>? points) =>
        points is not { IsDefaultOrEmpty: false } list ? ""
        : string.Join(';', list.Select(point => point.Frame.ToString(CultureInfo.InvariantCulture) + ":" + point.Value.ToString("0.###", CultureInfo.InvariantCulture)));

    /// <summary>
    /// The points <paramref name="text"/> (<see cref="Encode"/>) holds: by frame, the last for a frame kept, values within 0 to 1, at most
    /// <see cref="MotionEvaluator.MaxWeights"/>; parts that can't be read are left out. Null for none.
    /// </summary>
    public static ImmutableArray<MotionWeight>? Decode(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var read = new SortedDictionary<int, float>();
        foreach (var part in text.Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon > 0 && int.TryParse(part.AsSpan(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame) && frame >= 0 &&
                float.TryParse(part.AsSpan(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value))
                read[frame] = Math.Clamp(value, 0, 1);
        }
        return read.Count == 0 ? null : [.. read.Take(MotionEvaluator.MaxWeights).Select(pair => new MotionWeight(pair.Key, pair.Value))];
    }

    /// <summary>
    /// What a clip made from <paramref name="lips"/> depends on beyond the sound and Mouth open: their points on them and the end the line
    /// eases back to; "" without any, so such lips keep the names they had before points.
    /// </summary>
    public static string BakeText(TimelineEvent lips) =>
        OnLips(lips) is { IsEmpty: false } points ? Encode(points) + "@" + lips.Duration.ToString(CultureInfo.InvariantCulture) : "";

    private static (int Index, TimelineEvent Lips)? Find(TimelineDocument doc, string key)
    {
        if (doc.Events.IsDefault)
            return null;
        for (var i = 0; i < doc.Events.Length; i++)
            if (doc.Events[i].Key == key)
                return doc.Events[i] is { LipsOf: not null, Access: TimelineAccess.Editable } lips ? (i, lips) : null;
        return null;
    }

    private static TimelineDocument With(TimelineDocument doc, int index, TimelineEvent lips, ImmutableArray<MotionWeight> points) =>
        doc with { Events = doc.Events.SetItem(index, lips with { Weights = points.IsEmpty ? null : points }) };
}
