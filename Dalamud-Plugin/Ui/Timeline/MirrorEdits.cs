using System.Collections.Immutable;
using System.Numerics;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Ui.Pose;

namespace InstantEdit.Ui.Timeline;

/// <summary>A prop still held on the side it was on before its clip was mirrored: its summon, the bone it is on and its place on the other side.</summary>
internal readonly record struct StayedProp(TimelineEvent Summon, string Bone, TimelinePropPlace Mirrored);

/// <summary>
/// Mirror animation on a timeline document: the mirrored motion in place of the clip's, with the bone layers and the left out bones changed to
/// match (<see cref="MotionFlip"/>), and back. The length, the cuts and every event stay. Pure.
/// </summary>
internal static class MirrorEdits
{
    /// <summary>Whether <paramref name="doc"/> plays its motion mirrored. A saved mirrored motion is the file's own: no longer.</summary>
    public static bool On(TimelineDocument doc) => doc.Replacement is { Kind: ReplacementKind.Mirrored };

    /// <summary><paramref name="doc"/> with <paramref name="mirrored"/>, its motion mirrored, in place; the same document when it already is.</summary>
    public static TimelineDocument Mirror(TimelineDocument doc, MotionReplacement mirrored, MotionFlip flip) => On(doc) ? doc
        : Flipped(doc, flip) with { Replacement = mirrored with { Before = doc.Replacement, Frames = doc.Replacement?.Frames ?? doc.SourceLength } };

    /// <summary><paramref name="doc"/> with the motion it had before <see cref="Mirror"/> and the props <see cref="MoveProp"/> moved back where they were.</summary>
    public static TimelineDocument Unmirror(TimelineDocument doc, MotionFlip flip)
    {
        if (doc.Replacement is not { Kind: ReplacementKind.Mirrored } mirrored)
            return doc;
        var events = doc.Events;
        if (mirrored.Places is { } places)
            events = [.. events.Select(ev => places.TryGetValue(ev.Key, out var place) && ev.Place != place ? ev with { Place = place } : ev)];
        return Flipped(doc, flip) with { Replacement = mirrored.Before, Events = events };
    }

    private static TimelineDocument Flipped(TimelineDocument doc, MotionFlip flip) => doc with
    {
        Motion = flip.Layers(doc.Motion),
        ExcludedBones = [.. flip.Names(doc.ExcludedBones).Order(StringComparer.Ordinal)],
    };

    /// <summary>
    /// The props of a mirrored clip still held on their old side. <paramref name="attach"/> gives a summon's attach entry in the game and its
    /// place now, null while its attach point is unknown. One on a bone in the middle, or on a gear prop slot, which follows the animation, isn't among them.
    /// </summary>
    public static IReadOnlyList<StayedProp> Stayed(TimelineDocument doc, MotionFlip flip, Func<TimelineEvent, (AtchEntry Base, TimelinePropPlace Place)?> attach)
    {
        if (doc.Replacement is not { Kind: ReplacementKind.Mirrored } mirrored)
            return [];
        var stayed = new List<StayedProp>();
        foreach (var ev in doc.Events)
            if (PropPlaceEditor.IsSummon(ev) && ReferenceEquals(PropPlaceEditor.SummonOf(doc, ev), ev) && ev.Source?.Slot == null &&
                mirrored.Places?.ContainsKey(ev.Key) != true && attach(ev) is { } at && Across(at.Base, at.Place, flip) is { } place)
                stayed.Add(new(ev, at.Place.Bone ?? at.Base.Bone, place));
        return stayed;
    }

    /// <summary>
    /// <paramref name="place"/> seen in a mirror: on the bone's twin, turned as the prop's reflection is. Null for a bone without one. The prop's
    /// own shape isn't mirrored, which shows on one whose sides differ.
    /// </summary>
    private static TimelinePropPlace? Across(AtchEntry from, TimelinePropPlace place, MotionFlip flip)
    {
        if (flip.Attached(place.Bone ?? from.Bone, from.Offset + place.Move, PropPlaceGizmo.FromRadians(from.Rotation + place.Turn)) is not { } at)
            return null;
        var turn = PropPlaceGizmo.ToRadians(at.Rotation) - from.Rotation;
        return place with { Bone = at.Bone == from.Bone ? null : at.Bone, Move = at.Offset - from.Offset, Turn = new(Wrapped(turn.X), Wrapped(turn.Y), Wrapped(turn.Z)) };

        static float Wrapped(float radians) => MathF.IEEERemainder(radians, 2 * MathF.PI);
    }

    /// <summary><paramref name="doc"/> with <paramref name="props"/> on their other side; turning Mirror animation off puts them back.</summary>
    public static TimelineDocument MoveProps(TimelineDocument doc, IReadOnlyList<StayedProp> props)
    {
        if (doc.Replacement is not { Kind: ReplacementKind.Mirrored } mirrored || props.Count == 0)
            return doc;
        var (events, places) = (doc.Events, mirrored.Places ?? ImmutableDictionary<string, TimelinePropPlace?>.Empty);
        foreach (var prop in props)
            if (events.FirstOrDefault(ev => ev.Key == prop.Summon.Key) is { } ev && !places.ContainsKey(ev.Key))
                (events, places) = (events.Replace(ev, ev with { Place = prop.Mirrored }), places.Add(ev.Key, ev.Place));
        return doc with { Events = events, Replacement = mirrored with { Places = places } };
    }

    /// <summary>
    /// A partner's spot and facing relative to you, seen in a mirror across your middle; null when that changes neither, as for one
    /// standing where you do or right in front of you.
    /// </summary>
    public static (Vector3 Offset, float Yaw)? Placed(Vector3 offset, float yaw)
    {
        yaw = MathF.IEEERemainder(yaw, 2 * MathF.PI);
        return MathF.Abs(offset.X) < 1e-4f && (MathF.Abs(yaw) < 1e-3f || MathF.PI - MathF.Abs(yaw) < 1e-3f) ? null : (MotionMirror.Position(offset), -yaw);
    }
}

/// <summary>
/// Whether what a clip plays is the mirror of what it played when it was opened. Kept by the motion's hash, so it holds over a save, which
/// makes the mirrored motion the file's own, over its undo, and over a motion made from the mirrored one. Pure.
/// </summary>
internal sealed class MirrorState
{
    private readonly Dictionary<string, bool> known = new(StringComparer.OrdinalIgnoreCase);
    private string? clip;
    private bool last;

    /// <summary>The state of <paramref name="document"/>, open as <paramref name="clip"/> on a file whose own motion is <paramref name="fileHash"/>.</summary>
    public bool Of(string clip, TimelineDocument document, string fileHash)
    {
        if (this.clip != clip)
        {
            known.Clear();
            (this.clip, last) = (clip, false);
        }
        return last = Of(document.Replacement, fileHash);
    }

    private bool Of(MotionReplacement? replacement, string fileHash)
    {
        // A motion never seen came from the one before it: a save, Blender's or a still pose. A mirrored one is the other way round than its own.
        var hash = replacement?.Hash ?? fileHash;
        if (!known.TryGetValue(hash, out var state))
            known[hash] = state = replacement is { Kind: ReplacementKind.Mirrored } ? !Of(replacement.Before, fileHash) : last;
        return state;
    }
}

/// <summary>
/// Keeps the partners' places in step with Mirror animation: once your clip and a partner's are both mirrored the partner stands on your
/// other side, and once neither is it goes back. While only one is, it stays. Framework thread only.
/// </summary>
internal sealed class MirrorPlaces(Func<Guid, (Vector3 Offset, float Yaw)?> placement, Func<Guid, Vector3, float, bool> place)
{
    // By partner in the scene: whether both clips were last seen mirrored, and whether the partner stands where the mirrored clips need it.
    private readonly Dictionary<Guid, (bool Both, bool Moved)> seen = [];

    /// <summary>
    /// Takes in whether you and each partner in the scene play a mirrored clip (<see cref="MirrorState"/>): null without a clip, while it is
    /// changing or while a scene is being restored. A partner seen for the first time is taken as standing right.
    /// </summary>
    public void Update(bool? you, IReadOnlyList<(Guid Preset, bool? State)> partners)
    {
        foreach (var gone in seen.Keys.Where(preset => !partners.Any(partner => partner.Preset == preset)).ToList())
            seen.Remove(gone);
        foreach (var (preset, state) in partners)
        {
            if (you is not { } yours || state is not { } theirs)
                continue;
            var both = yours && theirs;
            if (!seen.TryGetValue(preset, out var was))
                seen[preset] = (both, both);
            // A move that was refused isn't tried again until the clips change.
            else if (both && !was.Both)
                seen[preset] = (true, was.Moved || Flip(preset));
            else if (!yours && !theirs && was.Moved)
            {
                Flip(preset);
                seen[preset] = (false, false);
            }
            else if (!both)
                seen[preset] = (false, was.Moved);
        }
    }

    /// <summary>The partner was put somewhere else, so where it stands is right as it is.</summary>
    public void Forget(Guid preset) => seen.Remove(preset);

    private bool Flip(Guid preset)
    {
        if (placement(preset) is not { } at)
            return false;
        return MirrorEdits.Placed(at.Offset, at.Yaw) is not { } across || place(preset, across.Offset, across.Yaw);
    }
}
