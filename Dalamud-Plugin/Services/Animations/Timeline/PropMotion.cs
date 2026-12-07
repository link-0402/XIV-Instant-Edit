using System.Collections.Immutable;
using System.Text.Json.Serialization;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations.Timeline;

/// <summary>What a bending prop's own motion starts from, before its layers. Saved as numbers; Follows first, so a missing value reads as Follows.</summary>
internal enum PropBase : byte
{
    /// <summary>Copies the character's bones of the same name, as a prop without motion of its own does.</summary>
    Follows,
    /// <summary>Holds its rest pose at the attach point.</summary>
    Still,
    /// <summary>Its motion as the mod's slot <c>weapon.pap</c> holds it.</summary>
    AsSaved,
}

/// <summary>
/// The motion of one bending prop (a gear model on a game prop slot): what it starts from and the bone layers on top, applied in
/// order as a clip's are. The layers name the prop's bones and take their keys from the document's <see cref="TimelineDocument.NextMotionKey"/>.
/// </summary>
internal sealed record PropMotion(PropBase Base, ImmutableArray<MotionLayer> Layers = default)
{
    // A default array is none; an autosave from before a kind was removed opens without its layers of that kind.
    public ImmutableArray<MotionLayer> Layers { get; init; } = MotionLayerKinds.WithoutRemoved(Layers);

    /// <summary>Follows with no layers: what a prop without an entry does, so such an entry is never kept.</summary>
    [JsonIgnore]
    public bool Plain => Base == PropBase.Follows && Layers.IsEmpty;
}

/// <summary>
/// A bending prop's motion as its mod holds it when the clip was loaded, which As saved starts from: the slot's <c>weapon.pap</c>,
/// its hash, the bone names of the slot skeleton it was made on, and whether one of its race clips was saved with motion of its own.
/// </summary>
internal sealed record PropBaseFile(byte[] Pap, string Hash, ImmutableArray<string> Bones, bool Animated)
{
    /// <summary>Whether its clips fit a prop whose skeleton has the bones <paramref name="layout"/>: the same names in the same order, as its tracks bind by index.</summary>
    public bool Fits(IReadOnlyList<string> layout) => !Bones.IsDefault && Bones.SequenceEqual(layout, StringComparer.Ordinal);
}

/// <summary>How a save makes one race's clip of a bending prop.</summary>
internal enum PropRacePlan : byte
{
    /// <summary>A copy of the character's motion, as a prop without motion of its own gets.</summary>
    Plain,
    /// <summary>The race's saved clip, carried over as it is.</summary>
    Carry,
    /// <summary>Baked from the prop's base and layers.</summary>
    Bake,
    /// <summary>Baked as <see cref="Bake"/>, from Follows: As saved without a saved clip for the race.</summary>
    BakeAsFollows,
}

/// <summary>Edits of a document's <see cref="TimelineDocument.PropMotion"/>. Pure: a no-op returns the same instance.</summary>
internal static class PropMotions
{
    /// <summary>The motion of the prop on slot set <paramref name="set"/>; null when it follows the character with no layers.</summary>
    public static PropMotion? Of(TimelineDocument doc, ushort set) => doc.PropMotion.GetValueOrDefault(set);

    /// <summary><paramref name="doc"/> with <paramref name="motion"/> for the prop on <paramref name="set"/>; null or a <see cref="PropMotion.Plain"/> one removes its entry.</summary>
    public static TimelineDocument With(TimelineDocument doc, ushort set, PropMotion? motion)
    {
        var had = Of(doc, set);
        if (motion == null || motion.Plain)
            return had == null ? doc : doc with { PropMotion = doc.PropMotion.Remove(set) };
        return Equals(had, motion) ? doc : doc with { PropMotion = doc.PropMotion.SetItem(set, motion) };
    }

    /// <summary><paramref name="doc"/> with the prop on <paramref name="set"/> starting from <paramref name="kind"/>, its layers as they are.</summary>
    public static TimelineDocument SetBase(TimelineDocument doc, ushort set, PropBase kind) =>
        With(doc, set, (Of(doc, set) ?? new PropMotion(PropBase.Follows)) with { Base = kind });

    /// <summary>
    /// <paramref name="doc"/> without the entries whose prop is gone: those of a set no summon of the document rides
    /// (<see cref="GearPropSlots.Holds"/>, with or without a source).
    /// </summary>
    public static TimelineDocument Prune(TimelineDocument doc)
    {
        var kept = doc.PropMotion;
        foreach (var set in doc.PropMotion.Keys)
            if (!GearPropSlots.All.Any(slot => slot.Set == set && GearPropSlots.Holds(doc, slot)))
                kept = kept.Remove(set);
        return ReferenceEquals(kept, doc.PropMotion) ? doc : doc with { PropMotion = kept };
    }

    /// <summary>
    /// <paramref name="doc"/> with <paramref name="map"/> run over each prop's layers: what a cut, a new length or Scale events does to
    /// the character's layers, done to the props' too. A <paramref name="map"/> giving back the array it took changes nothing.
    /// </summary>
    public static TimelineDocument MapLayers(TimelineDocument doc, Func<ImmutableArray<MotionLayer>, ImmutableArray<MotionLayer>> map)
    {
        var props = doc.PropMotion;
        foreach (var (set, entry) in doc.PropMotion)
        {
            var mapped = map(entry.Layers);
            if (mapped == entry.Layers)
                continue;
            var next = entry with { Layers = mapped };
            props = next.Plain ? props.Remove(set) : props.SetItem(set, next);
        }
        return ReferenceEquals(props, doc.PropMotion) ? doc : doc with { PropMotion = props };
    }

    /// <summary>The base a prop bakes and shows with: <paramref name="kind"/>, or Follows for As saved without its file (<paramref name="asSavedOffered"/>).</summary>
    public static PropBase Effective(PropBase kind, bool asSavedOffered) => kind == PropBase.AsSaved && !asSavedOffered ? PropBase.Follows : kind;

    /// <summary>
    /// The view of the prop on <paramref name="set"/> in <paramref name="owner"/>: a document of the owner's length with the prop's
    /// layers as its own and nothing else, so the timeline's layer editing works on it as on a clip. It takes its layer keys from the
    /// owner's counter.
    /// </summary>
    public static TimelineDocument Project(TimelineDocument owner, ushort set) =>
        new(owner.Length, owner.Length, null, [], 1) { Motion = Of(owner, set)?.Layers ?? [], NextMotionKey = owner.NextMotionKey, Prop = set };

    /// <summary>
    /// <paramref name="owner"/> with the layers of <paramref name="view"/> (<see cref="Project"/>) as its prop's, the prop's base as
    /// it is, and the layer key counter as far as either got. The same <paramref name="owner"/> when the view changed no layer. Only
    /// layer edits come over: a view cut or given a new length had its layers moved for a length the owner doesn't have, so it merges
    /// as no edit.
    /// </summary>
    public static TimelineDocument Merge(TimelineDocument owner, TimelineDocument view) => Merge(owner, view, null, null, null, out _);

    /// <summary>
    /// <see cref="Merge(TimelineDocument, TimelineDocument)"/>, refused (the same <paramref name="owner"/>, with why in
    /// <paramref name="refused"/>) when the edit would give the prop a layer it can't hold (<see cref="Refusal"/>), its bones judged
    /// on <paramref name="bones"/> and its links' followed bones on <paramref name="ownerBones"/> when they are known.
    /// </summary>
    public static TimelineDocument Merge(TimelineDocument owner, TimelineDocument view, IReadOnlyDictionary<string, int>? bones,
        IReadOnlyDictionary<string, int>? ownerBones, string? partner, out string? refused)
    {
        refused = null;
        if (view.Prop is not { } set)
            throw new InvalidOperationException("Only a prop's view merges into its owner.");
        if (view.Length != owner.Length || view.LengthChanged || view.Cuts != null)
            return owner;
        var entry = Of(owner, set);
        var key = Math.Max(owner.NextMotionKey, view.NextMotionKey);
        if (view.Motion == (entry?.Layers ?? []) && key == owner.NextMotionKey)
            return owner;
        if (Refusal(entry, view.Motion, bones, ownerBones, partner) is { } why)
        {
            refused = why;
            return owner;
        }
        var merged = With(owner, set, (entry ?? new PropMotion(PropBase.Follows)) with { Layers = view.Motion });
        return key == merged.NextMotionKey ? merged : merged with { NextMotionKey = key };
    }

    /// <summary>
    /// Whether a prop's layers can hold <paramref name="layer"/>: a pose, an offset (Motion keys too), a swing, a noise, a smooth
    /// motion, or a link to its owner's bone. The rest work on a character's body or follow a partner.
    /// </summary>
    public static bool Takes(MotionLayer layer) => layer.Kind switch
    {
        MotionLayerKind.Pose or MotionLayerKind.Offset or MotionLayerKind.Swing or MotionLayerKind.Noise or MotionLayerKind.Smooth => true,
        MotionLayerKind.Link => layer.Link is { Owner: true },
        _ => false,
    };

    /// <summary>The bones <paramref name="layer"/> names: those it is limited to, those its keys set, and a link's own bone.</summary>
    public static IEnumerable<string> Named(MotionLayer layer) =>
        layer.Bones.Concat(layer.Keys.SelectMany(key => key.Bones.Keys)).Concat(layer.Link is { } link ? [link.Bone] : []);

    /// <summary>
    /// Why <paramref name="layers"/> can't be the prop's layers where its entry holds <paramref name="entry"/>: a layer it adds that the
    /// prop can't hold (<see cref="Takes"/>), or a bone a layer comes to name that the prop lacks (<paramref name="bones"/>, its
    /// bones it may name; unchecked while null), or a link that comes to follow a bone its character lacks (<paramref name="ownerBones"/>,
    /// the character's skeleton's index, named after <paramref name="partner"/>, null for your own). Null when they can. A layer is judged
    /// only on what the edit changes, so one that went bad before (the mod's bones changed) can still be edited or deleted.
    /// </summary>
    public static string? Refusal(PropMotion? entry, ImmutableArray<MotionLayer> layers, IReadOnlyDictionary<string, int>? bones,
        IReadOnlyDictionary<string, int>? ownerBones = null, string? partner = null)
    {
        var had = (entry?.Layers ?? []).ToDictionary(layer => layer.Key, StringComparer.Ordinal);
        foreach (var layer in layers)
        {
            had.TryGetValue(layer.Key, out var old);
            if (ReferenceEquals(old, layer))
                continue;
            if (old == null && !Takes(layer))
                return "Props don't support this layer type.";
            if (ownerBones != null && layer.Link is { Owner: true } link && !ownerBones.ContainsKey(link.PartnerBone) && old?.Link?.PartnerBone != link.PartnerBone)
                return partner == null ? $"Your skeleton doesn't have {AnimationPresentation.BoneName(link.PartnerBone)}."
                    : $"{partner}'s skeleton doesn't have {AnimationPresentation.BoneName(link.PartnerBone)}.";
            if (bones == null)
                continue;
            var named = old == null ? null : Named(old).ToHashSet(StringComparer.Ordinal);
            foreach (var bone in Named(layer))
                if (!bones.ContainsKey(bone) && named?.Contains(bone) != true)
                    return $"This prop has no {AnimationPresentation.BoneName(bone)}.";
        }
        return null;
    }

    /// <summary><paramref name="doc"/>, unless it is a prop's view: what saves, plays or keeps a document asks first.</summary>
    /// <exception cref="InvalidOperationException">It is a prop's view.</exception>
    public static TimelineDocument RequireWhole(TimelineDocument doc) =>
        doc.Prop == null ? doc : throw new InvalidOperationException("A prop's view can't be saved or played on its own.");

    /// <summary>
    /// Whether a layer of <paramref name="entry"/> changes the prop's motion: one that is active on its own, or a link to the owner's
    /// bone that is on with some weight (its track is only built in the bake).
    /// </summary>
    public static bool AnyActive(PropMotion entry) =>
        entry.Layers.Any(layer => MotionEvaluator.Active(layer) || layer.Link is { Owner: true } && MotionLinks.MayChange(layer));

    /// <summary>
    /// How a save makes the clip <paramref name="raceClip"/> of a prop with <paramref name="entry"/>. No entry is
    /// <see cref="PropRacePlan.Plain"/>. As saved needs <paramref name="file"/> to fit the prop's bones (<paramref name="layout"/>) and
    /// to hold that clip (<paramref name="savedEntries"/>, its clips after the slot's own), else the race is baked from Follows. With
    /// both, the saved clip is carried over while no layer changes it (<paramref name="anyActive"/>) and it lasts as long as the
    /// character's (<paramref name="sameLength"/>); a changed length bakes it again, fitted to the new one.
    /// </summary>
    public static PropRacePlan PlanRace(PropMotion? entry, PropBaseFile? file, IReadOnlyList<string> layout, string raceClip,
        IReadOnlyList<string> savedEntries, bool anyActive, bool sameLength)
    {
        if (entry == null)
            return PropRacePlan.Plain;
        if (entry.Base != PropBase.AsSaved)
            return PropRacePlan.Bake;
        var saved = file != null && file.Fits(layout) && savedEntries.Contains(raceClip, StringComparer.Ordinal);
        if (Effective(entry.Base, saved) != PropBase.AsSaved)
            return PropRacePlan.BakeAsFollows;
        return anyActive || !sameLength ? PropRacePlan.Bake : PropRacePlan.Carry;
    }
}
