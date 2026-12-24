using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>A picked key of a bone layer: the whole key at <paramref name="Frame"/>, or with <paramref name="Bone"/> that bone's value in it.</summary>
internal readonly record struct KeyPick(int Frame, string? Bone = null);

/// <summary>
/// Keys copied from a layer of <paramref name="Kind"/>, frames counted from the first: a whole key as it was, a bone's
/// value alone in a key of its own without an ease. <paramref name="KeyPoses"/>: the Motion keys layer's key poses, which paste as key poses.
/// </summary>
internal sealed record KeyCopy(MotionLayerKind Kind, ImmutableArray<MotionKey> Keys, bool KeyPoses = false);

/// <summary>
/// Every change the editor makes to a document's bone layers, as <see cref="TimelineEdits"/> does for
/// its events: each takes a document and returns a new one, or the same instance when nothing changes.
/// Layers stay on the timeline and at least a frame long, fades fit inside their layer, and keys keep
/// their order. No ImGui or Dalamud dependencies.
/// </summary>
internal static class MotionEdits
{
    /// <summary>The longest name a layer keeps.</summary>
    public const int MaxName = 48;

    public static int IndexOf(TimelineDocument doc, string? key)
    {
        if (key == null)
            return -1;
        for (var index = 0; index < doc.Motion.Length; index++)
            if (doc.Motion[index].Key == key)
                return index;
        return -1;
    }

    public static MotionLayer? Find(TimelineDocument doc, string? key) => IndexOf(doc, key) is var index and >= 0 ? doc.Motion[index] : null;

    /// <summary>
    /// Whether <paramref name="layer"/> is in the file the game plays: <paramref name="saved"/>, the document as last saved, has it as it
    /// is now. Null unless <paramref name="layersSaved"/> (a save with layers stands, so they apply to the motion from before it).
    /// </summary>
    public static bool? InSavedFile(MotionLayer layer, TimelineDocument saved, bool layersSaved) =>
        layersSaved ? Find(saved, layer.Key) is { } kept && (ReferenceEquals(kept, layer) || kept == layer) : null;

    /// <summary>
    /// <paramref name="layer"/> as the timeline draws, grabs and snaps to it on a clip <paramref name="length"/> frames
    /// long: a match over the frames it blends (<see cref="MotionFixes.MatchSpan"/>), a close loop over the frames it changes
    /// on one side (the start's for After, else the end's), without fades; any other as it is.
    /// </summary>
    public static MotionLayer Shown(MotionLayer layer, int length)
    {
        if (IsMatch(layer) && MotionFixes.MatchSpan(layer, length) is var (matchStart, matchEnd))
            return layer with { Start = matchStart, End = matchEnd, FadeIn = 0, FadeOut = 0 };
        if (!IsAnchored(layer))
            return layer;
        var (end, start) = MotionFixes.CloseSpans(layer, length);
        var (from, to) = layer.Fix!.Placement == JoinPlacement.After ? start : end;
        return layer with { Start = from, End = to, FadeIn = 0, FadeOut = 0 };
    }

    /// <summary>Whether <paramref name="layer"/> is a Match startup to loop, which ends on the clip's last frame.</summary>
    public static bool IsMatch(MotionLayer layer) => layer.Fix?.Kind == MotionFixKind.MatchLoop;

    /// <summary>
    /// Whether <paramref name="layer"/> is anchored to the clip's ends, its stored frames carrying only its length: a Match
    /// startup to loop, or a Close loop, which follows its placement (<see cref="Anchored"/>).
    /// </summary>
    public static bool IsAnchored(MotionLayer layer) => layer.Fix?.Kind is MotionFixKind.MatchLoop or MotionFixKind.CloseLoop;

    /// <summary>
    /// An anchored layer on a clip <paramref name="length"/> frames long: its blend length kept, at least a frame and at most
    /// the clip, ending on the last frame, or for a Close loop placed After starting on frame 0. Cuts, stretches and pastes
    /// put it there, as its stored frames only carry that length.
    /// </summary>
    public static MotionLayer Anchored(MotionLayer layer, int length)
    {
        var frames = Math.Max(1, layer.End - layer.Start);
        return layer.Fix?.Placement == JoinPlacement.After
            ? layer with { Start = 0, End = Math.Min(frames, length) }
            : layer with { Start = Math.Max(0, length - frames), End = length };
    }

    public static string KindName(MotionLayerKind kind) => kind switch
    {
        MotionLayerKind.Offset => "Offset",
        MotionLayerKind.Amplitude => "Amplitude",
        MotionLayerKind.Symmetry => "Symmetry",
        MotionLayerKind.Pin => "Pin",
        MotionLayerKind.Fix => "Fix",
        MotionLayerKind.Idle => "Idle motion",
        MotionLayerKind.Swing => "Swing",
        MotionLayerKind.Smooth => "Smooth motion",
        MotionLayerKind.Noise => "Noise",
        MotionLayerKind.LookAt => "Look at",
        MotionLayerKind.Link => "Link",
        MotionLayerKind.Repeat => "Repeat",
        MotionLayerKind.Balance => "Balance",
        MotionLayerKind.CopyMotion => "Copy motion",
        MotionLayerKind.ExpressionMix => "Expression mix",
        MotionLayerKind.Penetration => "Penetration",
        MotionLayerKind.MouthShapes => "Mouth shapes",
        MotionLayerKind.Impact => "Impact",
        MotionLayerKind.Jiggle => "Jiggle",
        MotionLayerKind.Tail => "Tail",
        _ => "Pose",
    };

    /// <summary>
    /// The largest amount a kind takes: a pose, a symmetry or a pin blends at most fully, an expression mix, mouth shapes or a tail go up to
    /// 200%, the others up to 400%.
    /// </summary>
    public static float MaxAmount(MotionLayerKind kind) =>
        kind is MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes or MotionLayerKind.Tail ? 2 : MotionEvaluator.BlendsAtMostFully(kind) ? 1 : MotionEvaluator.MaxAmount;

    /// <summary>
    /// Adds a layer of <paramref name="kind"/> from <paramref name="start"/> to <paramref name="end"/> after
    /// the others, so it applies last, named "Offset 2" and so on, with no fades, so a loop
    /// stays seamless. An amplitude starts at 150%, every other kind at full strength; a swing starts with the
    /// default swing, a smooth motion with the default window, a noise with the default noise, a look turning the
    /// head, neck and upper back with the default limit, a repeat playing the 30 frames before it,
    /// a balance with the default balance, a jiggle bouncing every part, a tail with the default trail, only turning, and mouth shapes with no keys yet. A link or a penetration needs its partner, so it is
    /// refused here (see <see cref="AddLink"/> and <see cref="AddPenetration"/>).
    /// </summary>
    public static TimelineDocument Add(TimelineDocument doc, MotionLayerKind kind, int start, int end, out string key, out string? error)
    {
        key = string.Empty;
        error = null;
        if (kind == MotionLayerKind.Link)
        {
            error = "Add a link from the Link layer menu.";
            return doc;
        }
        if (kind == MotionLayerKind.Penetration)
        {
            error = "Add this layer from the Penetration layer menu.";
            return doc;
        }
        if (kind == MotionLayerKind.Impact)
        {
            error = "Add this layer from the Impact layer menu.";
            return doc;
        }
        if (doc.Motion.Length >= MotionEvaluator.MaxLayers)
        {
            error = $"An animation can have at most {MotionEvaluator.MaxLayers} bone layers.";
            return doc;
        }
        // A face takes only the layers that don't rely on body bones; a fix is checked by its kind (AddFix).
        if (doc.Face != null && kind != MotionLayerKind.Fix && !TimelineFace.Allows(kind, null))
        {
            error = $"A face can't use {KindName(kind).ToLowerInvariant()} layers.";
            return doc;
        }
        start = Math.Clamp(start, 0, TimelineDocument.MaxFrames - 1);
        end = Math.Clamp(end, start + 1, TimelineDocument.MaxFrames);
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        do key = "m" + (next++).ToString(CultureInfo.InvariantCulture);
        while (!keys.Add(key));
        var number = doc.Motion.Count(layer => layer.Kind == kind) + 1;
        var added = new MotionLayer(key, kind, kind == MotionLayerKind.Symmetry ? MotionSymmetry.DefaultName(MotionSide.Left) : $"{KindName(kind)} {number}",
            start, end, 0, 0,
            kind == MotionLayerKind.Amplitude ? 1.5f : 1,
            kind switch
            {
                MotionLayerKind.Offset or MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes => PoseComponents.All,
                MotionLayerKind.Symmetry or MotionLayerKind.LookAt or MotionLayerKind.CopyMotion or MotionLayerKind.Swing or MotionLayerKind.Tail => PoseComponents.Rotation,
                _ => PoseComponents.Rotation | PoseComponents.Position,
            },
            MotionInterpolation.Smooth,
            Bones: kind == MotionLayerKind.LookAt ? MotionLooks.Chain : default,
            Swing: kind == MotionLayerKind.Swing ? new MotionSwing() : null,
            Window: kind == MotionLayerKind.Smooth ? MotionSmoothing.DefaultWindow : 0,
            Noise: kind == MotionLayerKind.Noise ? new MotionNoise() : null,
            Look: kind == MotionLayerKind.LookAt ? new MotionLook() : null,
            // On a face the source starts no earlier than the face (FaceRepeat).
            Repeat: kind == MotionLayerKind.Repeat ? MotionRepeats.Fit(Math.Max(doc.Face?.Anchor ?? 0, start - 30), Math.Max(doc.Face?.Anchor ?? 0, start - 30) + 30, MotionRepeats.DefaultBlend) : null,
            Balance: kind == MotionLayerKind.Balance ? new MotionBalance() : null,
            Mix: kind == MotionLayerKind.ExpressionMix ? MotionExpressionMixes.Default : null,
            Mouth: kind == MotionLayerKind.MouthShapes ? MotionMouths.Default : null,
            Jiggle: kind == MotionLayerKind.Jiggle ? new MotionJiggle() : null,
            Tail: kind == MotionLayerKind.Tail ? new MotionTail() : null);
        return doc with { Motion = doc.Motion.Add(added), NextMotionKey = next };
    }

    /// <summary>
    /// Adds a link layer named <paramref name="name"/> over the whole clip after the others, at full pull, joining a bone to a
    /// partner's by <paramref name="link"/>; a hips link holding nothing holds both feet. Its key is this document's own next one.
    /// Unchanged, with an empty key, on a face, when the document has no room for another layer, or when it already has that link
    /// (<see cref="MotionLinks.HasLink"/>), which a second one would move twice as far.
    /// </summary>
    public static TimelineDocument AddLink(TimelineDocument doc, MotionLink link, string name, out string key)
    {
        key = string.Empty;
        if (doc.Motion.Length >= MotionEvaluator.MaxLayers || doc.Face != null || MotionLinks.HasLink(doc.Motion, link))
            return doc;
        if (link.Bone == PinChains.Hips && link.Holds.IsEmpty)
            link = link with { Holds = [PinChains.FootL, PinChains.FootR] };
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        do key = "m" + (next++).ToString(CultureInfo.InvariantCulture);
        while (!keys.Add(key));
        var added = new MotionLayer(key, MotionLayerKind.Link, name.Length > MaxName ? name[..MaxName] : name,
            0, Math.Max(TimelineDocument.MinLength, doc.Length), 0, 0, 1, PoseComponents.None, MotionInterpolation.Smooth, Link: link);
        return doc with { Motion = doc.Motion.Add(added), NextMotionKey = next };
    }

    /// <summary>
    /// Adds a link layer over the whole clip in which the prop's bone <paramref name="bone"/> follows its character's bone
    /// <paramref name="follows"/> (<see cref="MotionLink.Owner"/>), keeping its distance; its key is the document's own next one.
    /// Unchanged, with an empty key and an error, when the document has no room for another layer or already has that link.
    /// </summary>
    public static TimelineDocument AddOwnerLink(TimelineDocument doc, string bone, string follows, out string key, out string? error)
    {
        key = string.Empty;
        error = null;
        var link = new MotionLink(bone, null, follows, string.Empty, 0, Owner: true);
        if (doc.Motion.Length >= MotionEvaluator.MaxLayers)
            error = $"An animation can have at most {MotionEvaluator.MaxLayers} bone layers.";
        else if (MotionLinks.HasLink(doc.Motion, link))
            error = "This link already exists.";
        return error != null ? doc : AddLink(doc, link, KindName(MotionLayerKind.Link), out key);
    }

    /// <summary>
    /// Replaces the link of the link layer <paramref name="key"/> by <paramref name="link"/>, kept valid: a bend within a half turn,
    /// holds only on the hips, and no top on the hips. With <paramref name="skeleton"/>, a top that isn't above the bone there goes too.
    /// Unchanged for another kind or the same link.
    /// </summary>
    public static TimelineDocument SetLink(TimelineDocument doc, string key, MotionLink link, SkeletonDescription? skeleton = null)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Kind: MotionLayerKind.Link } layer)
            return doc;
        if (skeleton != null && link.Top != null && link.Bone != PinChains.Hips)
            try
            {
                if (!PinChains.TopChoices(skeleton, link.Bone).Contains(link.Top, StringComparer.Ordinal))
                    link = link with { Top = null };
            }
            catch (InvalidDataException)
            {
                // A bone the skeleton lacks: applying the layer reports it.
            }
        var next = Normalize(layer with { Link = link });
        return Same(layer, next) ? doc : doc with { Motion = doc.Motion.SetItem(index, next) };
    }

    /// <summary>
    /// Adds a penetration layer named <paramref name="name"/> over the whole clip after the others, at full pull, playing
    /// <paramref name="penetration"/>'s side with its partner; a giving follow holding nothing holds both feet. Its key is this document's own
    /// next one. Unchanged, with an empty key, on a face, when the document has no room for another layer, or when it already has a layer of
    /// that role, partner and opening (<see cref="MotionPenetrations.Has(IReadOnlyList{MotionLayer}, MotionPenetration)"/>).
    /// </summary>
    public static TimelineDocument AddPenetration(TimelineDocument doc, MotionPenetration penetration, string name, out string key)
    {
        key = string.Empty;
        if (doc.Motion.Length >= MotionEvaluator.MaxLayers || doc.Face != null || MotionPenetrations.Has(doc.Motion, penetration))
            return doc;
        if (penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow, Holds.IsEmpty: true })
            penetration = penetration with { Holds = [PinChains.FootL, PinChains.FootR] };
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        do key = "m" + (next++).ToString(CultureInfo.InvariantCulture);
        while (!keys.Add(key));
        var added = new MotionLayer(key, MotionLayerKind.Penetration, name.Length > MaxName ? name[..MaxName] : name,
            0, Math.Max(TimelineDocument.MinLength, doc.Length), 0, 0, 1, PoseComponents.None, MotionInterpolation.Smooth, Penetration: penetration);
        return doc with { Motion = doc.Motion.Add(Normalize(added)), NextMotionKey = next };
    }

    /// <summary>
    /// Replaces the record of the penetration layer <paramref name="key"/> by <paramref name="penetration"/>, kept valid: a spread in range
    /// and holds only on a giving follow; a layer switched to a giving follow holding nothing holds both feet, as a new one does. Unchanged
    /// for another kind or the same record.
    /// </summary>
    public static TimelineDocument SetPenetration(TimelineDocument doc, string key, MotionPenetration penetration)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Kind: MotionLayerKind.Penetration } layer)
            return doc;
        if (penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow, Holds.IsEmpty: true } &&
            layer.Penetration is not { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow })
            penetration = penetration with { Holds = [PinChains.FootL, PinChains.FootR] };
        var next = Normalize(layer with { Penetration = penetration });
        return Same(layer, next) ? doc : doc with { Motion = doc.Motion.SetItem(index, next) };
    }

    /// <summary>
    /// Adds an impact layer named <paramref name="name"/> over the whole clip after the others, at full strength, playing
    /// <paramref name="impact"/>. Its key is this document's own next one. Unchanged, with an empty key, on a face or when the document
    /// has no room for another layer.
    /// </summary>
    public static TimelineDocument AddImpact(TimelineDocument doc, MotionImpact impact, string name, out string key)
    {
        key = string.Empty;
        if (doc.Motion.Length >= MotionEvaluator.MaxLayers || doc.Face != null)
            return doc;
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        do key = "m" + (next++).ToString(CultureInfo.InvariantCulture);
        while (!keys.Add(key));
        var added = new MotionLayer(key, MotionLayerKind.Impact, name.Length > MaxName ? name[..MaxName] : name,
            0, Math.Max(TimelineDocument.MinLength, doc.Length), 0, 0, 1, PoseComponents.None, MotionInterpolation.Smooth, Impact: impact);
        return doc with { Motion = doc.Motion.Add(Normalize(added)), NextMotionKey = next };
    }

    /// <summary>Replaces the record of the impact layer <paramref name="key"/> by <paramref name="impact"/>, kept valid. Unchanged for another kind or the same record.</summary>
    public static TimelineDocument SetImpact(TimelineDocument doc, string key, MotionImpact impact)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Kind: MotionLayerKind.Impact } layer)
            return doc;
        var next = Normalize(layer with { Impact = impact });
        return Same(layer, next) ? doc : doc with { Motion = doc.Motion.SetItem(index, next) };
    }

    /// <summary>
    /// Adds a symmetry layer over the whole clip copying <paramref name="from"/> onto the other side for
    /// <paramref name="bones"/> and everything below them: what Make symmetrical adds. Unchanged with an
    /// error when no bone is given or the document has no room for another layer.
    /// </summary>
    public static TimelineDocument AddSymmetry(TimelineDocument doc, IEnumerable<string> bones, MotionSide from, out string key, out string? error)
    {
        key = string.Empty;
        ImmutableArray<string> picked = [.. bones.Where(bone => !string.IsNullOrEmpty(bone)).Distinct(StringComparer.Ordinal)];
        if (picked.IsEmpty)
        {
            error = "Select a bone with a twin on the other side.";
            return doc;
        }
        var added = Add(doc, MotionLayerKind.Symmetry, 0, Math.Max(TimelineDocument.MinLength, doc.Length), out key, out error);
        if (error != null)
            return doc;
        var index = IndexOf(added, key);
        var layer = added.Motion[index] with { Bones = picked, From = from, Name = MotionSymmetry.DefaultName(from) };
        return added with { Motion = added.Motion.SetItem(index, layer) };
    }

    /// <summary>
    /// Adds a pin layer over the whole clip named "Pin feet" that plants both feet, turn held: they stay
    /// where the motion has them down. Unchanged with an error when the document has no room for another layer.
    /// </summary>
    public static TimelineDocument AddPinFeet(TimelineDocument doc, out string key, out string? error)
    {
        var added = Add(doc, MotionLayerKind.Pin, 0, Math.Max(TimelineDocument.MinLength, doc.Length), out key, out error);
        if (error != null)
            return doc;
        var index = IndexOf(added, key);
        var layer = added.Motion[index] with { Name = "Pin feet", Pins = [new(PinChains.FootL, Planted: true), new(PinChains.FootR, Planted: true)] };
        return added with { Motion = added.Motion.SetItem(index, layer) };
    }

    /// <summary>The name of the layer whose keys mark the motion's key poses.</summary>
    public const string MotionKeysName = "Motion keys";

    /// <summary>The Motion keys layer: the first offset layer with key timing, null when the document has none.</summary>
    public static MotionLayer? MotionKeysLayer(TimelineDocument doc) => doc.Motion.FirstOrDefault(IsMotionKeys);

    /// <summary>Whether <paramref name="layer"/> is a Motion keys layer: an offset with key timing.</summary>
    public static bool IsMotionKeys(MotionLayer layer) => layer.Kind == MotionLayerKind.Offset && layer.Timing != null;

    /// <summary>
    /// Adds the Motion keys layer first in the stack, an offset over the whole clip at full strength with no fades, or
    /// returns the one already there, muted or not, with its key. Unchanged with an error on an expression's timeline,
    /// which has no bone motion, or when the document has no room for another layer.
    /// </summary>
    public static TimelineDocument AddMotionKeys(TimelineDocument doc, out string key, out string? error)
    {
        error = null;
        if (MotionKeysLayer(doc) is { } existing)
        {
            key = existing.Key;
            return doc;
        }
        if (doc.Expression || doc.Face != null)
        {
            key = string.Empty;
            error = doc.Face != null ? "A face has no motion keys." : "An expression's timeline has no motion keys.";
            return doc;
        }
        var added = Add(doc, MotionLayerKind.Offset, 0, Math.Max(TimelineDocument.MinLength, doc.Length), out key, out error);
        if (error != null)
            return doc;
        var layer = added.Motion[IndexOf(added, key)] with { Name = MotionKeysName, Timing = new MotionKeyTiming(), Interpolation = MotionInterpolation.Smooth };
        return added with { Motion = added.Motion.RemoveAt(IndexOf(added, key)).Insert(0, layer) };
    }

    /// <summary>
    /// Sets how closely the Motion keys layer <paramref name="key"/>'s markers follow the motion, its key moves kept.
    /// Unchanged when it is the same or the layer is not a Motion keys layer.
    /// </summary>
    public static TimelineDocument SetDetail(TimelineDocument doc, string key, MarkerDetail detail)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || !IsMotionKeys(doc.Motion[index]) || doc.Motion[index].Timing is not { } timing || timing.Detail == detail)
            return doc;
        return doc with { Motion = doc.Motion.SetItem(index, doc.Motion[index] with { Timing = timing with { Detail = detail } }) };
    }

    /// <summary>The frames a new Match startup to loop blends over.</summary>
    public const int DefaultFixLength = 8;

    /// <summary>
    /// Adds a fix layer holding <paramref name="fix"/>: a match named "Match loop" over the clip's last
    /// <see cref="DefaultFixLength"/> frames, or its game fade when that is longer (from frame 0 on a shorter clip), at
    /// full blend, a close loop named "Close loop" over <see cref="DefaultFixLength"/> frames anchored by its placement
    /// at full blend (over <paramref name="closeFrames"/> when given), a smooth named "Smooth jitter" over the whole clip at
    /// half strength, or a hand shape named "Hand shape" over the whole clip at full amount, rotation only, or a root reset
    /// named "Reset to root" the same way, or a Natural joints or a Fix clipping over the whole clip at full amount. Unchanged with
    /// an error when the document has no room for another layer.
    /// </summary>
    public static TimelineDocument AddFix(TimelineDocument doc, MotionFix fix, out string key, out string? error, int? closeFrames = null)
    {
        if (doc.Face != null && !TimelineFace.Allows(MotionLayerKind.Fix, fix.Kind))
        {
            key = string.Empty;
            error = "A face only supports the Smooth jitter fix.";
            return doc;
        }
        var length = Math.Max(TimelineDocument.MinLength, doc.Length);
        var match = fix.Kind == MotionFixKind.MatchLoop;
        var close = fix.Kind == MotionFixKind.CloseLoop;
        var blend = close && closeFrames is > 0 and var frames ? frames : Math.Max(DefaultFixLength, fix.Fade);
        var hand = fix.Kind == MotionFixKind.HandShape;
        var reset = fix.Kind == MotionFixKind.ResetRoot;
        var natural = fix.Kind == MotionFixKind.NaturalJoints;
        var clipping = fix.Kind == MotionFixKind.Clipping;
        var added = Add(doc, MotionLayerKind.Fix, match || close ? Math.Max(0, length - blend) : 0, length, out key, out error);
        if (error != null)
            return doc;
        var index = IndexOf(added, key);
        var layer = added.Motion[index] with
        {
            Name = match ? "Match loop" : close ? "Close loop" : hand ? "Hand shape" : reset ? "Reset to root" : natural ? "Natural joints" :
                clipping ? "Fix clipping" : "Smooth jitter",
            Amount = match || close || hand || reset || natural || clipping ? 1 : .5f, Fix = fix,
            Components = hand || reset ? PoseComponents.Rotation : added.Motion[index].Components,
        };
        return added with { Motion = added.Motion.SetItem(index, close ? Anchored(layer, length) : layer) };
    }

    /// <summary>
    /// Sets how many frames the anchored layer <paramref name="key"/> blends over (at least one): a match ends on the
    /// clip's last frame and starts that many before, or at frame 0, and a close loop does the same unless it is placed
    /// After, when it starts on frame 0 and ends that many after.
    /// </summary>
    public static TimelineDocument SetFixLength(TimelineDocument doc, string key, int frames)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { } layer || !IsAnchored(layer))
            return doc;
        var length = Math.Max(TimelineDocument.MinLength, doc.Length);
        var next = Anchored(layer with { Start = 0, End = Math.Max(1, frames) }, length);
        return layer.Start == next.Start && layer.End == next.End ? doc : doc with { Motion = doc.Motion.SetItem(index, Normalize(next)) };
    }

    /// <summary>
    /// Smooth seam: sets how many frames at the seam the close loop or match <paramref name="key"/> smooths, 0 to
    /// <see cref="MotionFix.MaxSeam"/>. The same document when unchanged, missing or another kind of layer.
    /// </summary>
    public static TimelineDocument SetFixSeam(TimelineDocument doc, string key, int frames)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Fix: { Kind: MotionFixKind.CloseLoop or MotionFixKind.MatchLoop } fix } layer)
            return doc;
        var seam = Math.Clamp(frames, 0, MotionFix.MaxSeam);
        return fix.Seam == seam ? doc : doc with { Motion = doc.Motion.SetItem(index, layer with { Fix = fix with { Seam = seam } }) };
    }

    /// <summary>
    /// Sets where the close loop <paramref name="key"/> blends: before the seam, after it or centered on it. It keeps its
    /// length and its stored frames follow the placement (<see cref="Anchored"/>).
    /// </summary>
    public static TimelineDocument SetFixPlacement(TimelineDocument doc, string key, JoinPlacement place)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Fix: { Kind: MotionFixKind.CloseLoop } fix } layer || fix.Placement == place)
            return doc;
        var length = Math.Max(TimelineDocument.MinLength, doc.Length);
        return doc with { Motion = doc.Motion.SetItem(index, Normalize(Anchored(layer with { Fix = fix with { Placement = place } }, length))) };
    }

    /// <summary>
    /// Replaces the loop pose the match layer <paramref name="key"/> lands on, and the game fade it was read for, by
    /// <paramref name="loopPose"/>'s. A blend shorter than the new fade grows to it, so it still spans the cross-fade.
    /// </summary>
    public static TimelineDocument SetLoopPose(TimelineDocument doc, string key, MotionFix loopPose)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Fix: { Kind: MotionFixKind.MatchLoop } fix } layer)
            return doc;
        var next = layer with { Fix = fix with { LoopFirst = loopPose.LoopFirst, LoopSecond = loopPose.LoopSecond, Fade = loopPose.Fade } };
        if (next.End - next.Start < loopPose.Fade)
        {
            var length = Math.Max(TimelineDocument.MinLength, doc.Length);
            next = Normalize(next with { Start = Math.Max(0, length - loopPose.Fade), End = length });
        }
        return Same(layer, next) ? doc : doc with { Motion = doc.Motion.SetItem(index, next) };
    }

    /// <summary>Pins <paramref name="bones"/> in the pin layer <paramref name="key"/>, each once, planted and holding its turn; bones already pinned stay as they are.</summary>
    public static TimelineDocument PinBones(TimelineDocument doc, string key, IEnumerable<string> bones)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Kind: MotionLayerKind.Pin } layer)
            return doc;
        var pins = layer.Pins.ToBuilder();
        foreach (var bone in bones)
            if (!string.IsNullOrEmpty(bone) && !pins.Any(pin => pin.Bone == bone))
                pins.Add(new MotionPin(bone, Planted: true));
        return pins.Count == layer.Pins.Length ? doc : doc with { Motion = doc.Motion.SetItem(index, layer with { Pins = pins.ToImmutable() }) };
    }

    /// <summary>Unpins <paramref name="bone"/> in the pin layer <paramref name="key"/>, taking its keys out too (keys left empty go).</summary>
    public static TimelineDocument RemovePin(TimelineDocument doc, string key, string bone)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || PinIndex(doc.Motion[index], bone) is not (var at and >= 0))
            return doc;
        var cleared = ClearBone(doc, key, bone);
        var layer = cleared.Motion[index];
        return cleared with { Motion = cleared.Motion.SetItem(index, layer with { Pins = layer.Pins.RemoveAt(at) }) };
    }

    /// <summary>
    /// Replaces the pin of <paramref name="pin"/>'s bone in the pin layer <paramref name="key"/> by
    /// <paramref name="pin"/>. A pin turned planted holds where the motion is down and has no keys, and a
    /// pin that rides with another bone would read its keyed spots in that bone's space, somewhere else:
    /// either way its keys go in the same change.
    /// </summary>
    public static TimelineDocument SetPin(TimelineDocument doc, string key, MotionPin pin)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || PinIndex(doc.Motion[index], pin.Bone) is not (var at and >= 0) || doc.Motion[index].Pins[at] == pin)
            return doc;
        var old = doc.Motion[index].Pins[at];
        var next = pin.Planted || pin.RelativeTo != old.RelativeTo || pin.Partner != old.Partner ? ClearBone(doc, key, pin.Bone) : doc;
        var layer = next.Motion[index];
        return next with { Motion = next.Motion.SetItem(index, layer with { Pins = layer.Pins.SetItem(at, pin) }) };
    }

    /// <summary>
    /// Sets which side a symmetry layer copies. A layer still named after its old direction is renamed
    /// after the new one; a name the user gave stays.
    /// </summary>
    public static TimelineDocument SetFrom(TimelineDocument doc, string key, MotionSide from)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Kind: MotionLayerKind.Symmetry } layer || layer.From == from)
            return doc;
        var name = layer.Name == MotionSymmetry.DefaultName(layer.From) ? MotionSymmetry.DefaultName(from) : layer.Name;
        return doc with { Motion = doc.Motion.SetItem(index, layer with { From = from, Name = name }) };
    }

    /// <summary>
    /// Adds an offset layer over the whole clip holding <paramref name="bones"/>' changes in one key, so
    /// they stay the same all the way through: what LivePose adjustments become. Named
    /// <paramref name="name"/>, cut to <see cref="MaxName"/>. Unchanged with an error when
    /// <paramref name="bones"/> is empty or the document has no room for another layer.
    /// </summary>
    public static TimelineDocument AddOffsets(TimelineDocument doc, string name, IReadOnlyDictionary<string, BoneTransform> bones,
        out string key, out string? error)
    {
        key = string.Empty;
        if (bones.Count == 0)
        {
            error = "There are no adjustments to add.";
            return doc;
        }
        var added = Add(doc, MotionLayerKind.Offset, 0, Math.Max(TimelineDocument.MinLength, doc.Length), out key, out error);
        if (error != null)
            return doc;
        var index = IndexOf(added, key);
        var values = ImmutableDictionary.CreateRange(StringComparer.Ordinal, bones);
        name = string.IsNullOrWhiteSpace(name) ? added.Motion[index].Name : name.Trim();
        var layer = added.Motion[index] with
        {
            Name = name.Length > MaxName ? name[..MaxName] : name,
            Interpolation = MotionInterpolation.Linear,
            Keys = [new MotionKey(0, values)],
        };
        return added with { Motion = added.Motion.SetItem(index, layer) };
    }

    /// <summary>
    /// Leaves <paramref name="bones"/> out of the saved animation, or with <paramref name="excluded"/> false
    /// puts them back. The excluded bones stay sorted, so the same set is always the same list.
    /// </summary>
    public static TimelineDocument SetExcluded(TimelineDocument doc, IEnumerable<string> bones, bool excluded)
    {
        var set = doc.ExcludedBones.ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var bone in bones)
            if (!string.IsNullOrEmpty(bone))
                changed |= excluded ? set.Add(bone) : set.Remove(bone);
        return changed ? doc with { ExcludedBones = [.. set.Order(StringComparer.Ordinal)] } : doc;
    }

    /// <summary>Leaves exactly <paramref name="bones"/> out of the saved animation, sorted.</summary>
    public static TimelineDocument ExcludeOnly(TimelineDocument doc, IEnumerable<string> bones)
    {
        ImmutableArray<string> sorted = [.. bones.Where(bone => !string.IsNullOrEmpty(bone)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return sorted.SequenceEqual(doc.ExcludedBones, StringComparer.Ordinal) ? doc : doc with { ExcludedBones = sorted };
    }

    /// <summary>
    /// The bones the layers that are on move, by name, whether the clip tracks them or not: the bones
    /// <see cref="MotionSymmetry.Animated"/> counts. <paramref name="tracks"/> are the clip's,
    /// which a symmetry's pairs depend on.
    /// </summary>
    public static HashSet<string> LayerMoved(SkeletonDescription skeleton, IReadOnlyCollection<short> tracks, ImmutableArray<MotionLayer> layers)
    {
        var bones = new HashSet<string>(StringComparer.Ordinal);
        if (layers.IsDefaultOrEmpty)
            return bones;
        var byLayers = new HashSet<int>();
        // Animated wants tracks: the root stands in for a clip that tracks nothing.
        MotionSymmetry.Animated(skeleton, tracks.Count > 0 ? tracks : new short[] { 0 }, layers, layers.Length, byLayers);
        bones.UnionWith(byLayers.Where(bone => bone >= 0 && bone < skeleton.Bones.Length).Select(bone => skeleton.Bones[bone].Name));
        return bones;
    }

    /// <summary>
    /// <paramref name="after"/> with the unticked bones its layers now move and <paramref name="before"/>'s didn't ticked again,
    /// so a key, or any layer, on a bone left out of the save brings it back. A bone unticked while a layer already moves it
    /// stays unticked. The same instance when nothing comes back. <paramref name="beforeMoved"/> gives what <paramref name="before"/>'s
    /// layers move, for a caller that keeps it (null works it out).
    /// </summary>
    public static TimelineDocument Retick(TimelineDocument before, TimelineDocument after, SkeletonDescription skeleton, IReadOnlyCollection<short> tracks,
        Func<ImmutableArray<MotionLayer>, HashSet<string>>? beforeMoved = null)
    {
        if (after.ExcludedBones.IsEmpty || after.Motion == before.Motion)
            return after;
        var now = LayerMoved(skeleton, tracks, after.Motion);
        if (!after.ExcludedBones.Any(now.Contains))
            return after;
        var was = beforeMoved?.Invoke(before.Motion) ?? LayerMoved(skeleton, tracks, before.Motion);
        ImmutableArray<string> kept = [.. after.ExcludedBones.Where(bone => !now.Contains(bone) || was.Contains(bone))];
        return kept.Length == after.ExcludedBones.Length ? after : after with { ExcludedBones = kept };
    }

    /// <summary>
    /// The bones anything moves once saved: <paramref name="clipMoved"/>, the ones the clip moves, and the ones the document's
    /// layers move (<see cref="LayerMoved"/>), less the unticked ones, which nothing in the save drives.
    /// </summary>
    public static HashSet<string> Moving(IEnumerable<string> clipMoved, SkeletonDescription skeleton, IReadOnlyCollection<short> tracks, TimelineDocument doc)
    {
        var bones = new HashSet<string>(clipMoved, StringComparer.Ordinal);
        bones.UnionWith(LayerMoved(skeleton, tracks, doc.Motion));
        bones.ExceptWith(doc.ExcludedBones);
        return bones;
    }

    public static TimelineDocument Remove(TimelineDocument doc, string key) =>
        IndexOf(doc, key) is var index and >= 0 ? doc with { Motion = doc.Motion.RemoveAt(index) } : doc;

    /// <summary>
    /// Replaces the layer with <paramref name="layer"/>'s key by <paramref name="layer"/>, kept valid: on the
    /// timeline, a frame long or more, fades that fit, an amount in its kind's range, a short name; on a face, a repeat's source
    /// starting no earlier than the face. The Motion keys layer keeps its start, fades, weight points and bones, and its end
    /// moves only to the clip's end: it covers the whole clip at full weight.
    /// </summary>
    public static TimelineDocument Replace(TimelineDocument doc, MotionLayer layer)
    {
        var index = IndexOf(doc, layer.Key);
        if (index < 0)
            return doc;
        var old = doc.Motion[index];
        if (IsMotionKeys(old))
            layer = layer with
            {
                Start = old.Start, End = layer.End == Math.Max(TimelineDocument.MinLength, doc.Length) ? layer.End : old.End,
                FadeIn = old.FadeIn, FadeOut = old.FadeOut, Weights = old.Weights, Bones = old.Bones,
            };
        var next = FaceRepeat(doc, Normalize(layer with { Kind = old.Kind, Name = string.IsNullOrWhiteSpace(layer.Name) ? old.Name : layer.Name }));
        return Same(old, next) ? doc : doc with { Motion = doc.Motion.SetItem(index, next) };
    }

    /// <summary>
    /// <paramref name="layer"/> with its repeat's source starting at the face's first frame or later on a face, which has no
    /// frames before it to play; the layer itself otherwise.
    /// </summary>
    private static MotionLayer FaceRepeat(TimelineDocument doc, MotionLayer layer) =>
        doc.Face is { Anchor: > 0 } face && layer.Repeat is { } repeat && repeat.From < face.Anchor
            ? layer with { Repeat = MotionRepeats.Fit(face.Anchor, repeat.To, repeat.Blend) }
            : layer;

    /// <summary>
    /// Whether <paramref name="layer"/> takes weight points: every layer but a match or a close loop, whose stored frames are only a
    /// length, and the Motion keys layer, which applies at full weight.
    /// </summary>
    public static bool TakesWeights(MotionLayer layer) => !IsAnchored(layer) && !IsMotionKeys(layer);

    /// <summary>The index of the layer's weight point at <paramref name="frame"/>, or -1.</summary>
    public static int WeightIndex(MotionLayer layer, int frame)
    {
        for (var index = 0; index < layer.Weights.Length; index++)
            if (layer.Weights[index].Frame == frame)
                return index;
        return -1;
    }

    /// <summary>
    /// Sets the layer's weight at <paramref name="frame"/> (kept inside the layer) to <paramref name="value"/> (kept within 0
    /// to 1), adding a point there or changing the one there. Unchanged for a layer that takes none, or a new point past
    /// <see cref="MotionEvaluator.MaxWeights"/>.
    /// </summary>
    public static TimelineDocument SetWeight(TimelineDocument doc, string key, int frame, float value)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || !float.IsFinite(value) || doc.Motion[index] is not { } layer || !TakesWeights(layer))
            return doc;
        frame = Math.Clamp(frame, layer.Start, layer.End);
        var point = new MotionWeight(frame, Math.Clamp(value, 0, 1));
        var at = WeightIndex(layer, frame);
        if (at >= 0 && layer.Weights[at] == point || at < 0 && layer.Weights.Length >= MotionEvaluator.MaxWeights)
            return doc;
        var weights = at >= 0 ? layer.Weights.SetItem(at, point) : MotionEvaluator.FitWeights(layer, layer.Weights.Add(point));
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Weights = weights }) };
    }

    /// <summary>
    /// Moves the layer's weight point at <paramref name="frame"/> by <paramref name="delta"/> frames, never onto or past its
    /// neighbours or out of the layer, and sets its value to <paramref name="value"/> when given. <paramref name="landed"/>
    /// is where it ends up (its frame when nothing moved).
    /// </summary>
    public static TimelineDocument MoveWeight(TimelineDocument doc, string key, int frame, int delta, float? value, out int landed)
    {
        landed = frame;
        var index = IndexOf(doc, key);
        if (index < 0 || WeightIndex(doc.Motion[index], frame) is not (var at and >= 0))
            return doc;
        var layer = doc.Motion[index];
        var points = layer.Weights;
        var low = at > 0 ? points[at - 1].Frame + 1 : layer.Start;
        var high = at < points.Length - 1 ? points[at + 1].Frame - 1 : layer.End;
        landed = Math.Clamp(frame + delta, low, Math.Max(low, high));
        var moved = new MotionWeight(landed, value is { } set && float.IsFinite(set) ? Math.Clamp(set, 0, 1) : points[at].Value);
        return moved == points[at] ? doc : doc with { Motion = doc.Motion.SetItem(index, layer with { Weights = points.SetItem(at, moved) }) };
    }

    /// <summary>Deletes the layer's weight point at <paramref name="frame"/>.</summary>
    public static TimelineDocument DeleteWeight(TimelineDocument doc, string key, int frame)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || WeightIndex(doc.Motion[index], frame) is not (var at and >= 0))
            return doc;
        var layer = doc.Motion[index];
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Weights = layer.Weights.RemoveAt(at) }) };
    }

    /// <summary>Deletes every weight point of the layer, so it applies at full weight again.</summary>
    public static TimelineDocument ClearWeights(TimelineDocument doc, string key)
    {
        var index = IndexOf(doc, key);
        return index < 0 || doc.Motion[index].Weights.IsEmpty ? doc : doc with { Motion = doc.Motion.SetItem(index, doc.Motion[index] with { Weights = [] }) };
    }

    /// <summary>The index of the mouth shapes layer's key at <paramref name="frame"/>, or -1 (also for a layer without mouth shapes).</summary>
    public static int MouthKeyIndex(MotionLayer layer, int frame)
    {
        if (layer.Mouth is not { } mouth)
            return -1;
        for (var index = 0; index < mouth.Keys.Length; index++)
            if (mouth.Keys[index].Frame == frame)
                return index;
        return -1;
    }

    /// <summary>
    /// Adds an A key at full Amount to the mouth shapes layer at <paramref name="frame"/> (<see cref="KeyFrame"/>, kept inside the layer). Unchanged for a layer
    /// without mouth shapes, when a key is on that frame already, or past <see cref="MotionMouths.MaxKeys"/>. <paramref name="landed"/>
    /// is the frame inside the layer the key was asked for (<paramref name="frame"/> for a layer without mouth shapes).
    /// </summary>
    public static TimelineDocument AddMouthKey(TimelineDocument doc, string key, int frame, out int landed)
    {
        landed = frame;
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Mouth: { } mouth } layer)
            return doc;
        landed = Math.Clamp(KeyFrame(doc, frame), layer.Start, layer.End);
        if (mouth.Keys.Length >= MotionMouths.MaxKeys || MouthKeyIndex(layer, landed) >= 0)
            return doc;
        return WithMouth(doc, index, mouth with { Keys = Inserted(mouth.Keys, new MouthKey(landed, MouthShape.A, 1)) });
    }

    /// <summary>
    /// Moves the mouth shapes layer's key at <paramref name="from"/> to <paramref name="to"/> (<see cref="KeyFrame"/>, kept inside the layer), past its neighbours
    /// if need be, the keys staying in frame order. Unchanged when no key is at <paramref name="from"/>, or another is at
    /// <paramref name="to"/>, which the move would drop. <paramref name="landed"/> is where the key ends up (<paramref name="from"/> when
    /// nothing moved).
    /// </summary>
    public static TimelineDocument MoveMouthKey(TimelineDocument doc, string key, int from, int to, out int landed)
    {
        landed = from;
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Mouth: { } mouth } layer || MouthKeyIndex(layer, from) is not (var at and >= 0))
            return doc;
        to = Math.Clamp(KeyFrame(doc, to), layer.Start, layer.End);
        if (to == from || MouthKeyIndex(layer, to) >= 0)
            return doc;
        landed = to;
        return WithMouth(doc, index, mouth with { Keys = Inserted(mouth.Keys.RemoveAt(at), mouth.Keys[at] with { Frame = to }) });
    }

    /// <summary>
    /// Sets the shape and the Amount (kept within 0 to <see cref="MotionMouths.MaxAmount"/>) of the mouth shapes layer's key at
    /// <paramref name="frame"/>; null keeps either. Unchanged when no key is there.
    /// </summary>
    public static TimelineDocument SetMouthKey(TimelineDocument doc, string key, int frame, MouthShape? shape, float? amount)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Mouth: { } mouth } layer || MouthKeyIndex(layer, frame) is not (var at and >= 0))
            return doc;
        var old = mouth.Keys[at];
        var set = old with
        {
            Shape = shape is { } picked && Enum.IsDefined(picked) ? picked : old.Shape,
            Amount = amount is { } value && float.IsFinite(value) ? Math.Clamp(value, 0, MotionMouths.MaxAmount) : old.Amount,
        };
        return set == old ? doc : WithMouth(doc, index, mouth with { Keys = mouth.Keys.SetItem(at, set) });
    }

    /// <summary>Deletes the mouth shapes layer's key at <paramref name="frame"/>.</summary>
    public static TimelineDocument DeleteMouthKey(TimelineDocument doc, string key, int frame)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion[index] is not { Mouth: { } mouth } layer || MouthKeyIndex(layer, frame) is not (var at and >= 0))
            return doc;
        return WithMouth(doc, index, mouth with { Keys = mouth.Keys.RemoveAt(at) });
    }

    /// <summary><paramref name="keys"/> with <paramref name="added"/> in its place by frame.</summary>
    private static ImmutableArray<MouthKey> Inserted(ImmutableArray<MouthKey> keys, MouthKey added)
    {
        var insert = 0;
        while (insert < keys.Length && keys[insert].Frame < added.Frame)
            insert++;
        return keys.Insert(insert, added);
    }

    private static TimelineDocument WithMouth(TimelineDocument doc, int index, MotionMouth mouth) =>
        doc with { Motion = doc.Motion.SetItem(index, doc.Motion[index] with { Mouth = mouth }) };

    /// <summary>
    /// Moves a layer, its keys, its mouth shapes keys and its weight points by <paramref name="delta"/> frames, as far as they all stay on the
    /// timeline and the layer's end stays within the clip (or where it already was past it). A match or a
    /// close loop stays where its anchor puts it, and the Motion keys layer on the whole clip.
    /// </summary>
    public static TimelineDocument Move(TimelineDocument doc, string key, int delta)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || delta == 0 || IsAnchored(doc.Motion[index]) || IsMotionKeys(doc.Motion[index]))
            return doc;
        var layer = doc.Motion[index];
        var low = -layer.Start;
        var high = Limit(doc, layer) - layer.End;
        foreach (var item in layer.Keys)
        {
            low = Math.Max(low, -item.Frame);
            high = Math.Min(high, TimelineDocument.MaxFrames - item.Frame);
        }
        foreach (var item in layer.Mouth?.Keys ?? [])
        {
            low = Math.Max(low, -item.Frame);
            high = Math.Min(high, TimelineDocument.MaxFrames - item.Frame);
        }
        delta = Math.Clamp(delta, Math.Min(0, low), Math.Max(0, high));
        if (delta == 0)
            return doc;
        var moved = layer with
        {
            Start = layer.Start + delta, End = layer.End + delta,
            Keys = [.. layer.Keys.Select(item => item with { Frame = item.Frame + delta })],
            Weights = [.. layer.Weights.Select(point => point with { Frame = point.Frame + delta })],
        };
        moved = MotionMouths.Fitted(moved, frame => frame + delta, out _);
        return doc with { Motion = doc.Motion.SetItem(index, moved) };
    }

    /// <summary>
    /// Drags one end of a layer by <paramref name="delta"/> frames; the other stays put, the layer stays
    /// a frame long or more and its fades shrink to fit. Keys stay where they are. A match's end stays on the
    /// clip's last frame, and its start, from where it is shown, sets its length (<see cref="SetFixLength"/>). A close
    /// loop's length is its stored one: the left edge sets it, or for After the right edge, and the other edge stays.
    /// Centered shows only the end's half, so its left edge changes the length twice as far, to follow the pointer. The Motion
    /// keys layer covers the whole clip: neither edge moves.
    /// </summary>
    public static TimelineDocument Resize(TimelineDocument doc, string key, bool leftEdge, int delta)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || delta == 0 || IsMotionKeys(doc.Motion[index]))
            return doc;
        var layer = doc.Motion[index];
        if (IsMatch(layer))
            return leftEdge && Shown(layer, doc.Length) is var shown ? SetFixLength(doc, key, shown.End - shown.Start - delta) : doc;
        if (IsAnchored(layer))
        {
            var place = layer.Fix!.Placement;
            var after = place == JoinPlacement.After;
            var grows = after ? delta : place == JoinPlacement.Centered ? -2 * delta : -delta;
            return leftEdge == after ? doc : SetFixLength(doc, key, layer.End - layer.Start + grows);
        }
        var resized = leftEdge
            ? layer with { Start = Math.Clamp(layer.Start + delta, 0, layer.End - 1) }
            : layer with { End = Math.Clamp(layer.End + delta, layer.Start + 1, Math.Max(layer.Start + 1, Limit(doc, layer))) };
        resized = Normalize(resized);
        return Same(layer, resized) ? doc : doc with { Motion = doc.Motion.SetItem(index, resized) };
    }

    /// <summary>
    /// Drags a fade's handle by <paramref name="delta"/> frames: the fade in's handle sits where the fade
    /// in ends, the fade out's where it begins. Together they never exceed the layer. A match, a close loop and the Motion
    /// keys layer have none.
    /// </summary>
    public static TimelineDocument Fade(TimelineDocument doc, string key, bool fadeIn, int delta)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || delta == 0 || IsAnchored(doc.Motion[index]) || IsMotionKeys(doc.Motion[index]))
            return doc;
        var layer = doc.Motion[index];
        var length = layer.End - layer.Start;
        var faded = fadeIn
            ? layer with { FadeIn = Math.Clamp(layer.FadeIn + delta, 0, length - layer.FadeOut) }
            : layer with { FadeOut = Math.Clamp(layer.FadeOut - delta, 0, length - layer.FadeIn) };
        return Same(layer, faded) ? doc : doc with { Motion = doc.Motion.SetItem(index, faded) };
    }

    /// <summary>
    /// Moves the key at <paramref name="frame"/> by <paramref name="delta"/> frames, never onto or past its
    /// neighbours. <paramref name="landed"/> is where it ends up (its frame when nothing moved).
    /// </summary>
    public static TimelineDocument MoveKey(TimelineDocument doc, string key, int frame, int delta, out int landed)
    {
        landed = frame;
        var index = IndexOf(doc, key);
        if (index < 0)
            return doc;
        var layer = doc.Motion[index];
        var at = KeyIndex(layer, frame);
        if (at < 0 || delta == 0)
            return doc;
        var low = at > 0 ? layer.Keys[at - 1].Frame + 1 : 0;
        var high = at < layer.Keys.Length - 1 ? layer.Keys[at + 1].Frame - 1 : TimelineDocument.MaxFrames;
        landed = Math.Clamp(frame + delta, low, Math.Max(low, high));
        if (landed == frame)
            return doc;
        var moved = layer with { Keys = layer.Keys.SetItem(at, layer.Keys[at] with { Frame = landed }) };
        return doc with { Motion = doc.Motion.SetItem(index, moved) };
    }

    /// <summary>
    /// Moves one bone's value out of the layer's key at <paramref name="frame"/> by <paramref name="delta"/>
    /// frames, never onto or past that bone's neighbouring keys. It joins the key it lands on, taking that
    /// key's ease, or starts a key there with its old key's ease. Its old key goes when it is left empty.
    /// <paramref name="landed"/> is where it ends up (its frame when nothing moved).
    /// </summary>
    public static TimelineDocument MoveBoneKey(TimelineDocument doc, string key, string bone, int frame, int delta, out int landed)
    {
        landed = frame;
        var index = IndexOf(doc, key);
        if (index < 0)
            return doc;
        var layer = doc.Motion[index];
        var at = KeyIndex(layer, frame);
        if (at < 0 || delta == 0 || !layer.Keys[at].Bones.TryGetValue(bone, out var value))
            return doc;
        int low = 0, high = TimelineDocument.MaxFrames;
        for (var before = at - 1; before >= 0; before--)
            if (layer.Keys[before].Bones.ContainsKey(bone))
            {
                low = layer.Keys[before].Frame + 1;
                break;
            }
        for (var after = at + 1; after < layer.Keys.Length; after++)
            if (layer.Keys[after].Bones.ContainsKey(bone))
            {
                high = layer.Keys[after].Frame - 1;
                break;
            }
        landed = Math.Clamp(frame + delta, low, Math.Max(low, high));
        if (landed == frame)
            return doc;
        var source = layer.Keys[at];
        var moved = source.Moved.Contains(bone);
        var left = source with { Bones = source.Bones.Remove(bone), Moved = source.Moved.Remove(bone) };
        var keys = left.Bones.IsEmpty ? layer.Keys.RemoveAt(at) : layer.Keys.SetItem(at, left);
        var target = -1;
        for (var item = 0; item < keys.Length; item++)
            if (keys[item].Frame == landed)
                target = item;
        if (target >= 0)
        {
            var joined = keys[target];
            keys = keys.SetItem(target, joined with
            {
                Bones = joined.Bones.SetItem(bone, value),
                Moved = moved && !joined.Moved.Contains(bone) ? joined.Moved.Add(bone) : joined.Moved,
            });
        }
        else
        {
            var started = new MotionKey(landed, ImmutableDictionary<string, BoneTransform>.Empty.WithComparers(StringComparer.Ordinal).Add(bone, value),
                moved ? [bone] : [], source.Ease, source.Curve);
            var insert = 0;
            while (insert < keys.Length && keys[insert].Frame < landed)
                insert++;
            keys = keys.Insert(insert, started);
        }
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = keys }) };
    }

    /// <summary>
    /// <paramref name="picks"/> that still name a key of the layer (and for a bone, its value there), once each, by frame
    /// then bone. A whole key's pick takes in picks of its bones.
    /// </summary>
    public static ImmutableArray<KeyPick> Picks(MotionLayer layer, IEnumerable<KeyPick> picks)
    {
        var all = picks.ToHashSet();
        // A box over a key on every frame picks thousands: one lookup per pick, not a scan of the keys.
        var keys = new Dictionary<int, int>();
        for (var index = 0; index < layer.Keys.Length; index++)
            keys.TryAdd(layer.Keys[index].Frame, index);
        var whole = all.Where(pick => pick.Bone == null && keys.ContainsKey(pick.Frame)).Select(pick => pick.Frame).ToHashSet();
        return [.. all.Where(pick => pick.Bone == null
                ? whole.Contains(pick.Frame)
                : !whole.Contains(pick.Frame) && keys.TryGetValue(pick.Frame, out var at) && layer.Keys[at].Bones.ContainsKey(pick.Bone))
            .OrderBy(pick => pick.Frame).ThenBy(pick => pick.Bone, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Moves the picked keys and bone values of the layer together by <paramref name="delta"/> frames, as far as none
    /// lands on or passes what stays behind: a whole key stops at any key left, a bone's value at that bone's next value.
    /// A bone's value joins a key it lands on. <paramref name="landed"/> is where the picks end up, by frame then bone,
    /// and <paramref name="applied"/> how far they moved.
    /// </summary>
    public static TimelineDocument MoveKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks, int delta,
        out ImmutableArray<KeyPick> landed, out int applied)
    {
        applied = 0;
        var index = IndexOf(doc, key);
        landed = index < 0 ? [] : Picks(doc.Motion[index], picks);
        if (landed.IsEmpty || delta == 0)
            return doc;
        var layer = doc.Motion[index];
        var left = LeftBehind(layer, landed);
        int low = int.MinValue, high = int.MaxValue;
        foreach (var pick in landed)
        {
            low = Math.Max(low, -pick.Frame);
            high = Math.Min(high, TimelineDocument.MaxFrames - pick.Frame);
            foreach (var (frame, bones) in left)
                if (pick.Bone == null ? bones.Count > 0 : bones.Contains(pick.Bone))
                {
                    if (frame < pick.Frame)
                        low = Math.Max(low, frame + 1 - pick.Frame);
                    else if (frame > pick.Frame)
                        high = Math.Min(high, frame - 1 - pick.Frame);
                }
        }
        var step = Math.Clamp(delta, Math.Min(0, low), Math.Max(0, high));
        if (step == 0 || Shift(doc, key, landed, frame => frame + step, out var moved) is not { } next)
            return doc;
        landed = moved;
        applied = step;
        return next;
    }

    /// <summary>
    /// Spreads the picked keys and bone values of the layer over <paramref name="frames"/> frames from the first, each
    /// keeping its share of the way (to the nearest frame): fewer frames play them faster, more slower. Unchanged with an
    /// <paramref name="error"/> when two would land on one frame or one would land on or pass what stays behind.
    /// <paramref name="landed"/> is where the picks end up, in the same order.
    /// </summary>
    public static TimelineDocument ScaleKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks, int frames,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        error = null;
        var index = IndexOf(doc, key);
        landed = index < 0 ? [] : Picks(doc.Motion[index], picks);
        if (landed.IsEmpty)
            return doc;
        var first = landed[0].Frame;
        var span = landed[^1].Frame - first;
        if (span == 0)
        {
            error = "Select keys on two or more frames to spread them.";
            return doc;
        }
        frames = Math.Clamp(frames, 0, TimelineDocument.MaxFrames - first);
        if (frames == span)
            return doc;
        int Target(int frame) => first + (int)Math.Round((frame - first) * (double)frames / span, MidpointRounding.AwayFromZero);
        var origins = landed.Select(pick => pick.Frame).Distinct().ToArray();
        if (origins.Select(Target).Distinct().Count() < origins.Length || Shift(doc, key, landed, Target, out var moved) is not { } next)
        {
            error = frames < span ? "Two keys would land on the same frame, or on an unselected key." : "A key would move past an unselected key.";
            return doc;
        }
        landed = moved;
        return next;
    }

    /// <summary>
    /// Scales the timing of the picked keys and bone values of the layer by <paramref name="percent"/> about
    /// <paramref name="pivot"/> (the playhead; <see cref="KeyTiming.Scaled"/>), as <see cref="Retime"/> moves them.
    /// </summary>
    public static TimelineDocument ScaleKeysAbout(TimelineDocument doc, string key, IEnumerable<KeyPick> picks, int pivot, int percent,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        percent = Math.Clamp(percent, KeyTiming.MinPercent, KeyTiming.MaxPercent);
        return Retime(doc, key, picks, frame => KeyTiming.Scaled(frame, pivot, percent), false, out landed, out error);
    }

    /// <summary>
    /// Reverses the timing of the picked keys and bone values of the layer: each goes as far before the last as it was
    /// after the first (<see cref="KeyTiming.Reversed"/>), as <see cref="Retime"/> moves them. A key keeps its values and ease.
    /// </summary>
    public static TimelineDocument ReverseKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        var picked = Find(doc, key) is { } layer ? Picks(layer, picks) : [];
        if (picked.IsEmpty)
        {
            landed = [];
            error = null;
            return doc;
        }
        var (first, last) = (picked[0].Frame, picked[^1].Frame);
        return Retime(doc, key, picked, frame => KeyTiming.Reversed(frame, first, last), false, out landed, out error);
    }

    /// <summary>
    /// Copies the picked keys and bone values of the layer to <paramref name="frame"/> on, keeping their spacing (the
    /// first lands on it), as <see cref="Retime"/> places them; <paramref name="landed"/> picks the copies.
    /// </summary>
    public static TimelineDocument DuplicateKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks, int frame,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        var picked = Find(doc, key) is { } layer ? Picks(layer, picks) : [];
        if (picked.IsEmpty)
        {
            landed = [];
            error = null;
            return doc;
        }
        var offset = frame - picked[0].Frame;
        return Retime(doc, key, picked, at => at + offset, true, out landed, out error);
    }

    /// <summary>
    /// Moves (or with <paramref name="copy"/>, copies) each picked key and bone value of the layer to <paramref name="target"/>
    /// of its frame, in one go, so keys may pass each other. A whole key goes with its values and ease; a bone's value joins a
    /// key without that bone it lands on, else starts one with its old key's ease. Unchanged with an <paramref name="error"/>
    /// when two would land on one frame, one on a key or bone value that stays, one off the clip, or one the layer covers
    /// outside it (dragging keys never grows a layer either). <paramref name="landed"/> is where the picks end up, in order.
    /// </summary>
    private static TimelineDocument Retime(TimelineDocument doc, string key, IEnumerable<KeyPick> picks, Func<int, int> target, bool copy,
        out ImmutableArray<KeyPick> landed, out string? error)
    {
        error = null;
        var index = IndexOf(doc, key);
        landed = index < 0 ? [] : Picks(doc.Motion[index], picks);
        if (landed.IsEmpty)
            return doc;
        var layer = doc.Motion[index];
        var picked = landed;
        // A still face has its keys on one frame.
        int To(int frame) => KeyFrame(doc, target(frame));
        var groups = picked.GroupBy(pick => pick.Frame).Select(group => (Frame: group.Key, To: To(group.Key),
            Bones: group.Any(pick => pick.Bone == null) ? null : group.Select(pick => pick.Bone!).ToHashSet(StringComparer.Ordinal))).ToList();
        if (!copy && groups.All(group => group.To == group.Frame))
            return doc;
        var end = Math.Min(TimelineDocument.MaxFrames, doc.Length);
        string? Refused()
        {
            if (groups.Select(group => group.To).Distinct().Count() < groups.Count)
                return "Two keys would land on the same frame.";
            var left = copy ? layer.Keys.ToDictionary(item => item.Frame, item => item.Bones.Keys.ToHashSet(StringComparer.Ordinal)) : LeftBehind(layer, picked);
            foreach (var group in groups)
            {
                if (group.To < 0 || group.To > end)
                    return "A key would move outside the clip.";
                if (group.Frame >= layer.Start && group.Frame <= layer.End && (group.To < layer.Start || group.To > layer.End))
                    return "A key would move outside the layer.";
                if (left.TryGetValue(group.To, out var there) && (group.Bones == null || group.Bones.Overlaps(there)))
                    return "Two keys would land on the same frame.";
            }
            return null;
        }
        if ((error = Refused()) != null)
            return doc;
        var sources = groups.ToDictionary(group => group.Frame, group => layer.Keys[KeyIndex(layer, group.Frame)]);
        var keys = new List<MotionKey>(layer.Keys.Length + groups.Count);
        foreach (var item in layer.Keys)
        {
            if (copy || !sources.ContainsKey(item.Frame))
                keys.Add(item);
            else if (groups.First(group => group.Frame == item.Frame).Bones is { } bones &&
                     item with { Bones = item.Bones.RemoveRange(bones), Moved = [.. item.Moved.Where(bone => !bones.Contains(bone))] } is { Bones.IsEmpty: false } rest)
                keys.Add(rest);
        }
        foreach (var group in groups)
        {
            var source = sources[group.Frame];
            if (group.Bones is not { } bones)
            {
                keys.Add(source with { Frame = group.To });
                continue;
            }
            var values = source.Bones.Where(bone => bones.Contains(bone.Key)).ToList();
            var at = keys.FindIndex(item => item.Frame == group.To);
            if (at < 0)
            {
                keys.Add(new MotionKey(group.To, ImmutableDictionary.CreateRange(StringComparer.Ordinal, values),
                    [.. source.Moved.Where(bones.Contains)], source.Ease, source.Curve));
                continue;
            }
            var joined = keys[at];
            keys[at] = joined with
            {
                Bones = joined.Bones.SetItems(values),
                Moved = [.. joined.Moved, .. source.Moved.Where(bone => bones.Contains(bone) && !joined.Moved.Contains(bone))],
            };
        }
        var targets = groups.ToDictionary(group => group.Frame, group => group.To);
        landed = [.. picked.Select(pick => pick with { Frame = targets[pick.Frame] })];
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = [.. keys.OrderBy(item => item.Frame)] }) };
    }

    /// <summary>Deletes the picked keys and bone values of the layer; keys left empty go.</summary>
    public static TimelineDocument DeleteKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks)
    {
        if (Find(doc, key) is not { } layer)
            return doc;
        foreach (var pick in Picks(layer, picks))
            doc = pick.Bone is { } bone ? SetKey(doc, key, pick.Frame, bone, null) : DeleteKey(doc, key, pick.Frame);
        return doc;
    }

    /// <summary>The picked keys and bone values of the layer for <see cref="PasteKeys"/>; null when none is left.</summary>
    public static KeyCopy? CopyKeys(TimelineDocument doc, string key, IEnumerable<KeyPick> picks)
    {
        if (Find(doc, key) is not { } layer || Picks(layer, picks) is not { IsEmpty: false } picked)
            return null;
        var first = picked[0].Frame;
        var keys = ImmutableArray.CreateBuilder<MotionKey>();
        foreach (var group in picked.GroupBy(pick => pick.Frame))
        {
            var source = layer.Keys[KeyIndex(layer, group.Key)];
            if (group.Any(pick => pick.Bone == null))
            {
                keys.Add(source with { Frame = group.Key - first });
                continue;
            }
            var bones = group.Select(pick => pick.Bone!).ToHashSet(StringComparer.Ordinal);
            keys.Add(new MotionKey(group.Key - first, source.Bones.Where(bone => bones.Contains(bone.Key)).ToImmutableDictionary(StringComparer.Ordinal),
                [.. source.Moved.Where(bones.Contains)]));
        }
        return new KeyCopy(layer.Kind, keys.ToImmutable());
    }

    /// <summary>
    /// Keys <paramref name="copy"/> from <paramref name="frame"/> on in a layer of the kind it was copied from: each bone's
    /// value goes into the key there, a key it starts takes a whole copied key's ease. <paramref name="pasted"/> picks what
    /// was keyed: a key the paste started whole, else the bones it set. A pin layer takes only its keyed pins' bones. Keys that would
    /// land off the clip, or outside a layer that covers <paramref name="frame"/>, are left out: <paramref name="left"/> of them.
    /// </summary>
    public static TimelineDocument PasteKeys(TimelineDocument doc, string key, int frame, KeyCopy copy, out ImmutableArray<KeyPick> pasted, out int left)
    {
        frame = KeyFrame(doc, frame);
        pasted = [];
        left = 0;
        if (Find(doc, key) is not { } layer || layer.Kind != copy.Kind)
            return doc;
        var end = Math.Min(TimelineDocument.MaxFrames, doc.Length);
        if (frame >= layer.Start && frame <= layer.End)
            end = Math.Min(end, layer.End);
        var picks = ImmutableArray.CreateBuilder<KeyPick>();
        foreach (var item in copy.Keys)
        {
            var at = frame + item.Frame;
            if (at < 0 || at > end)
            {
                left++;
                continue;
            }
            var started = KeyIndex(Find(doc, key)!, at) < 0;
            var set = new List<KeyPick>();
            foreach (var (bone, value) in item.Bones)
            {
                var next = SetKey(doc, key, at, bone, value, copy.Kind == MotionLayerKind.Pose ? item.Moved.Contains(bone) : null);
                if (!ReferenceEquals(next, doc))
                    set.Add(new KeyPick(at, bone));
                doc = next;
            }
            if (started && set.Count > 0)
            {
                doc = item.Ease is { } ease ? SetEase(doc, key, at, ease, item.Curve) : doc;
                picks.Add(new KeyPick(at));
            }
            else
                picks.AddRange(set);
        }
        pasted = picks.ToImmutable();
        return doc;
    }

    /// <summary>Each key's bones that <paramref name="picks"/> leave where they are, by frame; keys they take whole are left out.</summary>
    private static Dictionary<int, HashSet<string>> LeftBehind(MotionLayer layer, ImmutableArray<KeyPick> picks)
    {
        var whole = picks.Where(pick => pick.Bone == null).Select(pick => pick.Frame).ToHashSet();
        var left = new Dictionary<int, HashSet<string>>();
        foreach (var item in layer.Keys)
            left[item.Frame] = whole.Contains(item.Frame) ? [] : item.Bones.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var pick in picks)
            if (pick.Bone != null)
                left[pick.Frame].Remove(pick.Bone);
        foreach (var (frame, bones) in left)
            if (bones.Count == 0)
                left.Remove(frame);
        return left;
    }

    /// <summary>
    /// Moves each pick to <paramref name="target"/> of its frame with <see cref="MoveKey"/> or <see cref="MoveBoneKey"/>, the
    /// leading edge first so a pick never stops on one that hasn't moved yet; null when one can't land there.
    /// </summary>
    private static TimelineDocument? Shift(TimelineDocument doc, string key, ImmutableArray<KeyPick> picks, Func<int, int> target,
        out ImmutableArray<KeyPick> landed)
    {
        landed = picks;
        var forward = picks.Any(pick => target(pick.Frame) > pick.Frame);
        var order = forward ? picks.OrderByDescending(pick => pick.Frame) : picks.OrderBy(pick => pick.Frame);
        foreach (var pick in order)
        {
            var to = target(pick.Frame);
            int at;
            doc = pick.Bone is { } bone ? MoveBoneKey(doc, key, bone, pick.Frame, to - pick.Frame, out at) : MoveKey(doc, key, pick.Frame, to - pick.Frame, out at);
            if (at != to)
                return null;
        }
        landed = [.. picks.Select(pick => pick with { Frame = target(pick.Frame) })];
        return doc;
    }

    /// <summary>
    /// Sets how the bones go from the layer's key at <paramref name="frame"/> to their next keys: null
    /// for the layer's way, <see cref="MotionInterpolation.Custom"/> with <paramref name="curve"/>.
    /// </summary>
    public static TimelineDocument SetEase(TimelineDocument doc, string key, int frame, MotionInterpolation? ease, MotionCurve? curve = null)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || KeyIndex(doc.Motion[index], frame) is not (var at and >= 0))
            return doc;
        if (ease is { } mode && !Enum.IsDefined(mode))
            return doc;
        curve = ease == MotionInterpolation.Custom ? (curve ?? MotionCurve.Linear).Clamped() : null;
        var layer = doc.Motion[index];
        var old = layer.Keys[at];
        if (old.Ease == ease && Equals(old.Curve, curve))
            return doc;
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = layer.Keys.SetItem(at, old with { Ease = ease, Curve = curve }) }) };
    }

    /// <summary>
    /// <see cref="SetEase(TimelineDocument, string, int, MotionInterpolation?, MotionCurve?)"/> for the layer's keys at each of
    /// <paramref name="frames"/>; <see cref="MotionInterpolation.Custom"/> starts each key from the curve it goes by now.
    /// </summary>
    public static TimelineDocument SetEase(TimelineDocument doc, string key, IEnumerable<int> frames, MotionInterpolation? ease)
    {
        foreach (var frame in frames)
            if (Find(doc, key) is { } layer && KeyIndex(layer, frame) is var at and >= 0)
                doc = SetEase(doc, key, frame, ease, ease == MotionInterpolation.Custom ? MotionEvaluator.CurveOf(layer, layer.Keys[at]) : null);
        return doc;
    }

    /// <summary>
    /// The bones the layer's keys name, once each: in <paramref name="order"/> (the skeleton's, parents
    /// first) when known, bones it lacks last, then by name.
    /// </summary>
    public static ImmutableArray<string> KeyBones(MotionLayer layer, IReadOnlyDictionary<string, int>? order = null)
    {
        var bones = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in layer.Keys)
            bones.UnionWith(item.Bones.Keys);
        return [.. bones.OrderBy(bone => order != null && order.TryGetValue(bone, out var at) ? at : int.MaxValue).ThenBy(bone => bone, StringComparer.Ordinal)];
    }

    public static TimelineDocument DeleteKey(TimelineDocument doc, string key, int frame)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || KeyIndex(doc.Motion[index], frame) is not (var at and >= 0))
            return doc;
        var layer = doc.Motion[index];
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = layer.Keys.RemoveAt(at) }) };
    }

    /// <summary>The frame a key set at <paramref name="frame"/> goes on: a still face is one shape, so its keys go on its first frame.</summary>
    internal static int KeyFrame(TimelineDocument doc, int frame) => doc.Face is { Still: true } face ? face.Anchor : frame;

    /// <summary>
    /// <paramref name="doc"/>'s face lasting <paramref name="frames"/> frames (see <see cref="TimelineFace.WithFrames"/>). Bone
    /// layers that lasted to the face's end last to its new one, keys where they were, as a clip's length change keeps them;
    /// a kept face event playing it (<paramref name="motion"/>) loops or holds as its new length decides
    /// (<see cref="TimelineEdits.Keep"/>, with <paramref name="motionFrames"/> for the other faces).
    /// </summary>
    internal static TimelineDocument FaceLength(TimelineDocument doc, int frames, IReadOnlyDictionary<string, int>? motionFrames, string? motion)
    {
        var next = TimelineFace.WithFrames(doc, frames, TimelineFace.BaseLength(doc));
        if (ReferenceEquals(next, doc) || doc.Face is not { } face || next.Face is not { } now)
            return next;
        static int EndOf(TimelineFace f) => f.Anchor + Math.Max(TimelineDocument.MinLength, f.Frames);
        var (oldEnd, end) = (EndOf(face), EndOf(now));
        foreach (var layer in doc.Motion)
            if (layer.End != end && layer.Start < end && !IsAnchored(layer) && MotionEvaluator.ReachesEnd(layer, oldEnd))
            {
                var span = end - layer.Start;
                var fadeIn = Math.Min(layer.FadeIn, span);
                next = Replace(next, layer with { End = end, FadeIn = fadeIn, FadeOut = Math.Min(layer.FadeOut, span - fadeIn) });
            }
        if (motion == null || next.Events.IsDefault)
            return next;
        var lengths = new Dictionary<string, int>(motionFrames ?? ImmutableDictionary<string, int>.Empty) { [motion] = now.Frames };
        foreach (var ev in next.Events.Where(e => e.Path == motion && TimelineDocument.Kept(e)).ToArray())
            next = TimelineEdits.Keep(next, ev.Key, true, lengths);
        return next;
    }

    /// <summary>
    /// Sets <paramref name="bone"/>'s value in the layer's key at <paramref name="frame"/>, adding the key
    /// when there is none. Null <paramref name="value"/> takes the bone out of that key, and an empty key
    /// goes. <paramref name="moved"/> marks whether a pose key sets the bone's position too; null keeps it.
    /// </summary>
    public static TimelineDocument SetKey(TimelineDocument doc, string key, int frame, string bone, BoneTransform? value, bool? moved = null)
    {
        frame = KeyFrame(doc, frame);
        var index = IndexOf(doc, key);
        // Symmetry, fix, idle-motion, swing, smooth motion, noise, link, repeat, balance, copy motion, expression mix, penetration and mouth shapes
        // layers never hold bone keys; a pin layer keys only its keyed pins, a look only the head's spot, and none while it follows a bone.
        if (index < 0 || string.IsNullOrEmpty(bone) ||
            doc.Motion[index].Kind is MotionLayerKind.Symmetry or MotionLayerKind.Fix or MotionLayerKind.Idle or MotionLayerKind.Swing or MotionLayerKind.Smooth or
                MotionLayerKind.Noise or MotionLayerKind.Link or MotionLayerKind.Repeat or MotionLayerKind.Balance or MotionLayerKind.CopyMotion or
                MotionLayerKind.ExpressionMix or MotionLayerKind.Penetration or MotionLayerKind.MouthShapes or MotionLayerKind.Impact or MotionLayerKind.Jiggle or
                MotionLayerKind.Tail ||
            doc.Motion[index].Kind == MotionLayerKind.Pin && !doc.Motion[index].Pins.Any(pin => pin.Bone == bone && !pin.Planted) ||
            doc.Motion[index].Kind == MotionLayerKind.LookAt && (bone != MotionLooks.KeyBone || doc.Motion[index].Look?.Follow != null))
            return doc;
        frame = Math.Clamp(frame, 0, TimelineDocument.MaxFrames);
        var layer = doc.Motion[index];
        var at = KeyIndex(layer, frame);
        ImmutableArray<MotionKey> keys;
        if (value == null)
        {
            if (at < 0 || !layer.Keys[at].Bones.ContainsKey(bone))
                return doc;
            var left = layer.Keys[at] with { Bones = layer.Keys[at].Bones.Remove(bone), Moved = layer.Keys[at].Moved.Remove(bone) };
            keys = left.Bones.IsEmpty ? layer.Keys.RemoveAt(at) : layer.Keys.SetItem(at, left);
        }
        else if (at >= 0)
        {
            var old = layer.Keys[at];
            var marked = moved switch
            {
                true when !old.Moved.Contains(bone) => old.Moved.Add(bone),
                false => old.Moved.Remove(bone),
                _ => old.Moved,
            };
            if (old.Bones.TryGetValue(bone, out var had) && had == value && marked == old.Moved)
                return doc;
            keys = layer.Keys.SetItem(at, old with { Bones = old.Bones.SetItem(bone, value), Moved = marked });
        }
        else
        {
            var added = new MotionKey(frame, ImmutableDictionary<string, BoneTransform>.Empty.WithComparers(StringComparer.Ordinal).Add(bone, value),
                moved == true ? [bone] : []);
            var insert = 0;
            while (insert < layer.Keys.Length && layer.Keys[insert].Frame < frame)
                insert++;
            keys = layer.Keys.Insert(insert, added);
        }
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = keys }) };
    }

    /// <summary>Takes <paramref name="bone"/> out of every key of the layer; keys left empty go.</summary>
    public static TimelineDocument ClearBone(TimelineDocument doc, string key, string bone)
    {
        var index = IndexOf(doc, key);
        if (index < 0)
            return doc;
        var layer = doc.Motion[index];
        if (!layer.Keys.Any(item => item.Bones.ContainsKey(bone)))
            return doc;
        ImmutableArray<MotionKey> keys = [.. layer.Keys
            .Select(item => item with { Bones = item.Bones.Remove(bone), Moved = item.Moved.Remove(bone) })
            .Where(item => !item.Bones.IsEmpty)];
        return doc with { Motion = doc.Motion.SetItem(index, layer with { Keys = keys }) };
    }

    /// <summary>
    /// Limits the layer to <paramref name="bones"/> (distinct, in order); empty lifts the limit. A look takes only the head chain's
    /// bones; the Motion keys layer takes no limit.
    /// </summary>
    public static TimelineDocument SetBones(TimelineDocument doc, string key, IEnumerable<string> bones)
    {
        var index = IndexOf(doc, key);
        if (index < 0 || IsMotionKeys(doc.Motion[index]))
            return doc;
        var layer = doc.Motion[index];
        // A look turns only the head chain, and a balance, a penetration, an impact, a jiggle or a tail takes no bones (MotionEvaluator.Validate refuses them).
        ImmutableArray<string> limited = [.. bones.Where(bone => !string.IsNullOrEmpty(bone) &&
                layer.Kind is not (MotionLayerKind.Balance or MotionLayerKind.Penetration or MotionLayerKind.Impact or MotionLayerKind.Jiggle or MotionLayerKind.Tail) &&
                (layer.Kind != MotionLayerKind.LookAt || MotionLooks.Chain.Contains(bone)))
            .Distinct(StringComparer.Ordinal)];
        return layer.Bones.SequenceEqual(limited, StringComparer.Ordinal) ? doc : doc with { Motion = doc.Motion.SetItem(index, layer with { Bones = limited }) };
    }

    /// <summary>Keys a look's target at <paramref name="frame"/> on <paramref name="spot"/> in character space; unchanged while it follows a bone.</summary>
    public static TimelineDocument SetLookTarget(TimelineDocument doc, string key, int frame, Vector3 spot) =>
        SetKey(doc, key, frame, MotionLooks.KeyBone, new BoneTransform(spot, Quaternion.Identity, Vector3.One));

    public static TimelineDocument SetEnabled(TimelineDocument doc, string key, bool enabled)
    {
        var index = IndexOf(doc, key);
        return index < 0 || doc.Motion[index].Enabled == enabled ? doc
            : doc with { Motion = doc.Motion.SetItem(index, doc.Motion[index] with { Enabled = enabled }) };
    }

    /// <summary>Moves a layer <paramref name="delta"/> places in the stack; later layers apply on top of earlier ones.</summary>
    public static TimelineDocument Reorder(TimelineDocument doc, string key, int delta)
    {
        var index = IndexOf(doc, key);
        if (index < 0)
            return doc;
        var target = Math.Clamp(index + delta, 0, doc.Motion.Length - 1);
        if (target == index)
            return doc;
        var layer = doc.Motion[index];
        return doc with { Motion = doc.Motion.RemoveAt(index).Insert(target, layer) };
    }

    /// <summary>Copies a layer, keys and all, right after itself with a new key and "copy" in its name.</summary>
    public static TimelineDocument Duplicate(TimelineDocument doc, string key, out string created)
    {
        created = string.Empty;
        var index = IndexOf(doc, key);
        if (index < 0 || doc.Motion.Length >= MotionEvaluator.MaxLayers)
            return doc;
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        do created = "m" + (next++).ToString(CultureInfo.InvariantCulture);
        while (!keys.Add(created));
        var original = doc.Motion[index];
        var name = original.Name.EndsWith(" copy", StringComparison.Ordinal) ? original.Name : original.Name + " copy";
        var copy = original with { Key = created, Name = name.Length > MaxName ? name[..MaxName] : name, Timing = null, Sync = null };
        return doc with { Motion = doc.Motion.Insert(index + 1, copy), NextMotionKey = next };
    }

    /// <summary>
    /// Adds copies of <paramref name="layers"/>, copied from a clip <paramref name="sourceLength"/> frames long,
    /// after the others with new keys. A layer that covered that whole clip covers this one; the rest keep
    /// their frames, cut to this clip's length. Unchanged with an error when they would pass the layer limit. A face
    /// takes only the kinds it can bake (<see cref="TimelineFace.Allows"/>), a body clip no expression mix or mouth shapes; the others are left out.
    /// Without <paramref name="keepBodies"/> (a partner's workspace) a Fix clipping layer comes unmeasured: its body is yours.
    /// A prop's view takes only the layers a prop holds (<see cref="PropMotions.Takes"/>) naming bones it has (<paramref name="propBones"/>,
    /// its skeleton's index, when known); a body clip no link to a prop's owner.
    /// </summary>
    public static TimelineDocument Paste(TimelineDocument doc, IReadOnlyList<MotionLayer> layers, int sourceLength, out ImmutableArray<string> created, out string? error,
        bool keepBodies = true, IReadOnlyDictionary<string, int>? propBones = null)
    {
        created = [];
        error = null;
        if (layers.Count == 0)
            return doc;
        if (doc.Prop != null)
        {
            layers = [.. layers.Where(layer => PropMotions.Takes(layer) && (propBones == null || PropMotions.Named(layer).All(propBones.ContainsKey)))];
            if (layers.Count == 0)
            {
                error = "This prop can't use any of these layers.";
                return doc;
            }
        }
        else if (doc.Face != null)
        {
            // An expression mix plays this face's own expressions and mouth shapes its own bases: they are read for it again (FillMixes,
            // FillMouths).
            layers = [.. layers.Where(layer => TimelineFace.Allows(layer.Kind, layer.Fix?.Kind))
                .Select(layer => layer.Mix is { } mix ? layer with { Mix = MotionExpressionMixes.Unread(mix) }
                    : layer.Mouth is { } mouth ? layer with { Mouth = MotionMouths.Unread(mouth) } : layer)];
            if (layers.Count == 0)
            {
                error = "A face can't use any of these layers.";
                return doc;
            }
        }
        else
        {
            // An expression mix and mouth shapes play face bones only; a link to a prop's owner moves a prop's bone.
            var mixes = layers.All(layer => layer.Kind == MotionLayerKind.ExpressionMix);
            var mouths = layers.All(layer => layer.Kind == MotionLayerKind.MouthShapes);
            layers = [.. layers.Where(layer => layer.Kind is not (MotionLayerKind.ExpressionMix or MotionLayerKind.MouthShapes) && layer.Link is not { Owner: true })];
            if (layers.Count == 0)
            {
                error = mixes ? "A body clip can't use expression mix layers."
                    : mouths ? "A body clip can't use mouth shapes layers." : "A body clip can't use any of these layers.";
                return doc;
            }
        }
        if (doc.Motion.Length + layers.Count > MotionEvaluator.MaxLayers)
        {
            error = $"An animation can have at most {MotionEvaluator.MaxLayers} bone layers.";
            return doc;
        }
        var length = Math.Max(TimelineDocument.MinLength, doc.Length);
        var keys = doc.Motion.Select(layer => layer.Key).ToHashSet(StringComparer.Ordinal);
        var next = Math.Max(1, doc.NextMotionKey);
        var added = ImmutableArray.CreateBuilder<string>(layers.Count);
        var motion = doc.Motion.ToBuilder();
        foreach (var copied in layers)
        {
            var layer = keepBodies ? copied : Unmeasured(copied);
            string key;
            do key = "m" + (next++).ToString(CultureInfo.InvariantCulture);
            while (!keys.Add(key));
            motion.Add(Fit(layer, sourceLength, length) with { Key = key, Sync = null });
            added.Add(key);
        }
        created = added.ToImmutable();
        return doc with { Motion = motion.ToImmutable(), NextMotionKey = next };
    }

    /// <summary>
    /// <paramref name="layer"/> from a clip <paramref name="sourceLength"/> frames long on a clip <paramref name="length"/> frames long:
    /// a layer that covered that whole clip covers this one, an anchored one sits on this clip's ends, the rest keep their frames, cut
    /// to this clip's length.
    /// </summary>
    public static MotionLayer Fit(MotionLayer layer, int sourceLength, int length)
    {
        length = Math.Max(TimelineDocument.MinLength, length);
        if (IsAnchored(layer))
            return Normalize(Anchored(layer with { Timing = null }, length));
        var start = Math.Clamp(layer.Start, 0, length - 1);
        var end = layer.Start <= 0 && layer.End >= sourceLength ? length : Math.Clamp(layer.End, start + 1, length);
        return Normalize(layer with { Start = start, End = end, Timing = null });
    }

    /// <summary>
    /// <paramref name="doc"/> with its expression mixes' expressions that have no changes (pasted ones) taking those <paramref name="read"/>,
    /// the face's expressions as read for it, has (<see cref="MotionExpressionMixes.Fill"/>). The same instance when none changes.
    /// </summary>
    public static TimelineDocument FillMixes(TimelineDocument doc, IReadOnlyList<ExpressionFace> read)
    {
        var motion = doc.Motion;
        for (var i = 0; i < motion.Length; i++)
            if (motion[i].Mix is { } mix && MotionExpressionMixes.Fill(mix, read) is var filled && !ReferenceEquals(filled, mix))
                motion = motion.SetItem(i, motion[i] with { Mix = filled });
        return motion == doc.Motion ? doc : doc with { Motion = motion };
    }

    /// <summary>
    /// <paramref name="doc"/> with its mouth shapes layers that wait for their bases (pasted ones) taking <paramref name="read"/>, the bases
    /// read for its face (<see cref="MotionMouths.Fill"/>). The same instance when none changes.
    /// </summary>
    public static TimelineDocument FillMouths(TimelineDocument doc, MouthBases read)
    {
        var motion = doc.Motion;
        for (var i = 0; i < motion.Length; i++)
            if (motion[i].Mouth is { } mouth && MotionMouths.Fill(mouth, read) is var filled && !ReferenceEquals(filled, mouth))
                motion = motion.SetItem(i, motion[i] with { Mouth = filled });
        return motion == doc.Motion ? doc : doc with { Motion = motion };
    }

    /// <summary>The layer <paramref name="key"/> sharing <paramref name="sync"/> with its copies on other clips; null stops it.</summary>
    public static TimelineDocument SetSync(TimelineDocument doc, string key, string? sync) =>
        Find(doc, key) is { } layer && layer.Sync != sync ? Replace(doc, layer with { Sync = sync }) : doc;

    /// <summary><paramref name="layer"/> without the body a Fix clipping layer was measured on and its partner; any other layer as it is.</summary>
    public static MotionLayer Unmeasured(MotionLayer layer) => Measured(layer) ? layer with { Fix = layer.Fix! with { Body = null, Partner = null } } : layer;

    private static bool Measured(MotionLayer layer) => layer.Fix is { Kind: MotionFixKind.Clipping } fix && (fix.Body != null || fix.Partner != null);

    /// <summary>
    /// <paramref name="layer"/> as it lands on another actor's clip: an impact without the skin read from its own actor's body and the hit
    /// sound chosen for its clip; any other layer as it is.
    /// </summary>
    public static MotionLayer ForOtherActor(MotionLayer layer) =>
        layer.Impact is { } impact && (impact.Body != null || impact.Sound != null) ? layer with { Impact = impact with { Body = null, Sound = null } } : layer;

    /// <summary>
    /// <paramref name="doc"/> as it may land in a workspace: in your own (<paramref name="self"/>) as it is, in a partner's with every
    /// Fix clipping layer unmeasured, since a measured body is always yours. The same instance when nothing changes.
    /// </summary>
    public static TimelineDocument ForWorkspace(TimelineDocument doc, bool self) =>
        self || !doc.Motion.Any(Measured) ? doc
            : doc with { Motion = [.. doc.Motion.Select(Unmeasured)] };

    /// <summary>The frames layer drags stick to: every layer's start, end and keys, except <paramref name="except"/>'s.</summary>
    public static IEnumerable<int> SnapFrames(TimelineDocument doc, string? except)
    {
        foreach (var stored in doc.Motion)
        {
            if (stored.Key == except)
                continue;
            var layer = Shown(stored, doc.Length);
            yield return layer.Start;
            yield return layer.End;
            foreach (var item in layer.Keys)
                yield return item.Frame;
        }
    }

    /// <summary>The index of <paramref name="bone"/>'s pin in the layer, or -1.</summary>
    public static int PinIndex(MotionLayer layer, string bone)
    {
        for (var index = 0; index < layer.Pins.Length; index++)
            if (layer.Pins[index].Bone == bone)
                return index;
        return -1;
    }

    /// <summary>The index of the layer's key at <paramref name="frame"/>, or -1.</summary>
    public static int KeyIndex(MotionLayer layer, int frame)
    {
        for (var index = 0; index < layer.Keys.Length; index++)
            if (layer.Keys[index].Frame == frame)
                return index;
        return -1;
    }

    /// <summary>The last frame a layer may reach by dragging: the clip's end, or where it already reaches past it.</summary>
    private static int Limit(TimelineDocument doc, MotionLayer layer) =>
        Math.Min(TimelineDocument.MaxFrames, Math.Max(Math.Max(doc.Length, TimelineDocument.MinLength), layer.End));

    /// <summary>
    /// The layer kept valid: on the timeline, a frame long or more, fades that fit, an amount in range, a short name, only the
    /// weight points inside it, a look's limit in range, its keyed spots dropped once it follows a bone, a link's bend within a
    /// half turn, with holds and no top only on the hips, a repeat's source at least two frames long with a blend that fits it, a
    /// penetration's spread in range with holds, the feet only, on a giving follow alone, mouth shapes keys by frame, one per frame,
    /// with Amounts and a blend in range (<see cref="MotionMouths.Fitted"/>), a jiggle's parts and settle (<see cref="MotionJiggles.Fitted"/>), and a
    /// tail's trail and settle (<see cref="MotionTails.Fitted"/>).
    /// </summary>
    private static MotionLayer Normalize(MotionLayer layer)
    {
        layer = MotionRepeats.Moved(layer, (frame, _) => frame);
        if (layer.Penetration is { } penetration)
            layer = layer with
            {
                Penetration = penetration with
                {
                    Spread = float.IsFinite(penetration.Spread) ? Math.Clamp(penetration.Spread, 0, MotionPenetrations.MaxSpread) : MotionPenetrations.DefaultSpread,
                    // Only the feet, each once, in their own order: what MotionPenetrations.Validate takes.
                    Holds = penetration is { Role: PenetrationRole.Giving, Mode: PenetrationMode.Follow }
                        ? [.. new[] { PinChains.FootL, PinChains.FootR }.Where(foot => penetration.Holds.Contains(foot))]
                        : [],
                    Sound = penetration.Sound is { Path.Length: > 0 } sound
                        ? sound with { Entry = Math.Max(0, sound.Entry), Timing = Math.Clamp(sound.Timing, -PenetrationStrokes.MaxTiming, PenetrationStrokes.MaxTiming) }
                        : null,
                },
            };
        if (layer.Impact is { } impact)
        {
            static float Fit(float value, float min, float max, float fallback) => float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
            var partnered = MotionImpacts.HasPartner(impact);
            layer = layer with
            {
                Impact = impact with
                {
                    Areas = impact.Areas & ImpactAreas.All,
                    PartnerHits = impact.PartnerHits & ImpactHitters.All,
                    Partner = partnered ? impact.Partner : null,
                    PartnerClip = partnered ? impact.PartnerClip : null,
                    PartnerBinding = partnered ? Math.Max(0, impact.PartnerBinding) : 0,
                    Tilt = Fit(impact.Tilt, 0, MotionImpacts.MaxTilt, MotionImpacts.DefaultTilt),
                    Push = Fit(impact.Push, 0, MotionImpacts.MaxPush, MotionImpacts.DefaultPush),
                    Wobble = Fit(impact.Wobble, MotionImpacts.MinWobble, MotionImpacts.MaxWobble, MotionImpacts.DefaultWobble),
                    Settle = Fit(impact.Settle, MotionImpacts.MinSettle, MotionImpacts.MaxSettle, MotionImpacts.DefaultSettle),
                    Sound = impact.Sound is { Path.Length: > 0 } sound
                        ? sound with { Entry = Math.Max(0, sound.Entry), Timing = Math.Clamp(sound.Timing, -PenetrationStrokes.MaxTiming, PenetrationStrokes.MaxTiming) }
                        : null,
                },
            };
        }
        if (layer.Jiggle is { } jiggle)
            layer = layer with { Jiggle = MotionJiggles.Fitted(jiggle) };
        if (layer.Tail is { } tail)
            layer = layer with { Tail = MotionTails.Fitted(tail) };
        if (layer.Link is { } link)
        {
            var hips = link.Bone == PinChains.Hips;
            layer = layer with
            {
                Link = link with
                {
                    Bend = float.IsFinite(link.Bend) ? Math.Clamp(link.Bend, -180, 180) : 0,
                    Holds = hips ? link.Holds : [],
                    Top = hips ? null : link.Top,
                },
            };
        }
        if (layer.Look is { } look)
            layer = layer with
            {
                // A partner names whose bone is followed: with no bone it means nothing.
                Look = look with
                {
                    Limit = float.IsFinite(look.Limit) ? Math.Clamp(look.Limit, 0, MotionLooks.MaxLimit) : new MotionLook().Limit,
                    Partner = look.Follow != null ? look.Partner : null,
                },
                Keys = look.Follow != null ? [] : layer.Keys,
            };
        var start = Math.Clamp(layer.Start, 0, TimelineDocument.MaxFrames - 1);
        var end = Math.Clamp(layer.End, start + 1, TimelineDocument.MaxFrames);
        var length = end - start;
        var fadeIn = Math.Clamp(layer.FadeIn, 0, length);
        var fadeOut = Math.Clamp(layer.FadeOut, 0, length - fadeIn);
        var amount = float.IsFinite(layer.Amount) ? Math.Clamp(layer.Amount, 0, MaxAmount(layer.Kind)) : 1;
        var name = layer.Name.Trim();
        var normalized = layer with
        {
            Start = start, End = end, FadeIn = fadeIn, FadeOut = fadeOut, Amount = amount,
            Components = layer.Components & PoseComponents.All,
            Name = name.Length > MaxName ? name[..MaxName] : name,
        };
        // Mouth shapes keys by frame, one per frame; those outside it stay, as keys do.
        normalized = MotionMouths.Fitted(normalized, frame => frame, out _);
        // Points a change of start or end leaves outside go with it, in the same undo step.
        return normalized with { Weights = TakesWeights(normalized) ? MotionEvaluator.FitWeights(normalized, normalized.Weights) : [] };
    }

    /// <summary>
    /// Field-by-field equality, keys, bones, pins, weight points, the fix's loop pose, a link's or a penetration's holds, a mouth's keys and bases and the key timing's
    /// moves compared by content; a clipping fix's measured bodies by reference.
    /// </summary>
    public static bool Same(MotionLayer a, MotionLayer b) =>
        ReferenceEquals(a, b) ||
        a.Key == b.Key && a.Kind == b.Kind && a.Name == b.Name && a.Start == b.Start && a.End == b.End && a.FadeIn == b.FadeIn && SameLink(a.Link, b.Link) &&
        SamePenetration(a.Penetration, b.Penetration) && MotionImpacts.Same(a.Impact, b.Impact) && MotionJiggles.Same(a.Jiggle, b.Jiggle) &&
        MotionTails.Same(a.Tail, b.Tail) &&
        a.FadeOut == b.FadeOut && a.Amount.Equals(b.Amount) && a.Components == b.Components && a.Interpolation == b.Interpolation &&
        a.Enabled == b.Enabled && a.From == b.From && a.Sync == b.Sync && a.Bones.SequenceEqual(b.Bones, StringComparer.Ordinal) && a.Pins.SequenceEqual(b.Pins) &&
        a.Weights.SequenceEqual(b.Weights) &&
        (a.Fix == null ? b.Fix == null
            : b.Fix != null && a.Fix.Kind == b.Fix.Kind && a.Fix.Fade == b.Fix.Fade && a.Fix.Axes == b.Fix.Axes && a.Fix.Placement == b.Fix.Placement && a.Fix.Checks == b.Fix.Checks &&
              a.Fix.Seam == b.Fix.Seam && a.Fix.Clip == b.Fix.Clip && a.Fix.Gap.Equals(b.Fix.Gap) && ReferenceEquals(a.Fix.Body, b.Fix.Body) && SamePartner(a.Fix.Partner, b.Fix.Partner) && SameBones(a.Fix.LoopFirst, b.Fix.LoopFirst) && SameBones(a.Fix.LoopSecond, b.Fix.LoopSecond) && SameHand(a.Fix.Hand, b.Fix.Hand)) &&
        SameIdle(a.Idle, b.Idle) && SameCopy(a.Copy, b.Copy) && MotionExpressionMixes.Same(a.Mix, b.Mix) && MotionMouths.Same(a.Mouth, b.Mouth) && SameTiming(a.Timing, b.Timing) && Equals(a.Swing, b.Swing) && a.Window == b.Window && a.Reach == b.Reach && Equals(a.Noise, b.Noise) && Equals(a.Look, b.Look) &&
        Equals(a.Repeat, b.Repeat) && Equals(a.Balance, b.Balance) && a.Keys.Length == b.Keys.Length &&
        a.Keys.Zip(b.Keys).All(pair => pair.First.Frame == pair.Second.Frame && pair.First.Moved.SequenceEqual(pair.Second.Moved, StringComparer.Ordinal) &&
            pair.First.Ease == pair.Second.Ease && Equals(pair.First.Curve, pair.Second.Curve) && SameBones(pair.First.Bones, pair.Second.Bones));

    private static bool SamePartner(ClipPartner? a, ClipPartner? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Workspace == b.Workspace && a.Clip == b.Clip && a.Binding == b.Binding && ReferenceEquals(a.Body, b.Body);

    /// <summary>The links field by field, holds by sequence (a record compares the holds' arrays by reference).</summary>
    private static bool SameLink(MotionLink? a, MotionLink? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Bone == b.Bone && a.Partner == b.Partner && a.PartnerBone == b.PartnerBone && a.PartnerClip == b.PartnerClip &&
        a.PartnerBinding == b.PartnerBinding && a.HoldTurn == b.HoldTurn && a.Top == b.Top && a.Bend.Equals(b.Bend) &&
        a.Owner == b.Owner && a.KeepOffset == b.KeepOffset && a.Holds.SequenceEqual(b.Holds, StringComparer.Ordinal);

    /// <summary>The penetrations field by field, holds by sequence (a record compares the holds' arrays by reference).</summary>
    private static bool SamePenetration(MotionPenetration? a, MotionPenetration? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Role == b.Role && a.Target == b.Target && a.Partner == b.Partner && a.PartnerClip == b.PartnerClip &&
        a.PartnerBinding == b.PartnerBinding && a.Mode == b.Mode && a.Spread.Equals(b.Spread) && a.Holds.SequenceEqual(b.Holds, StringComparer.Ordinal) &&
        Equals(a.Sound, b.Sound);

    /// <summary>The key timings, moves by sequence (a record compares the moves' arrays by reference); unset moves are none.</summary>
    private static bool SameTiming(MotionKeyTiming? a, MotionKeyTiming? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Detail == b.Detail &&
        (a.Moves.IsDefault ? [] : a.Moves).SequenceEqual(b.Moves.IsDefault ? [] : b.Moves);

    private static bool SameHand(MotionHand? a, MotionHand? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Side == b.Side && a.Shape == b.Shape && a.Curl.Equals(b.Curl) && a.Spread.Equals(b.Spread) &&
        a.KeepMotion == b.KeepMotion && a.Tips == b.Tips &&
        (a.Turns == null ? b.Turns == null : b.Turns != null && a.Turns.Count == b.Turns.Count &&
            a.Turns.All(bone => b.Turns.TryGetValue(bone.Key, out var other) && other == bone.Value));

    private static bool SameIdle(MotionIdle? a, MotionIdle? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Donor == b.Donor && a.Duration.Equals(b.Duration) && a.Samples == b.Samples && a.Spine.Equals(b.Spine) &&
        a.Arms.Equals(b.Arms) && a.Balance.Equals(b.Balance) && a.Tail.Equals(b.Tail) && a.Slide.SequenceEqual(b.Slide) &&
        (ReferenceEquals(a.Turns, b.Turns) || a.Turns.Count == b.Turns.Count &&
            a.Turns.All(bone => b.Turns.TryGetValue(bone.Key, out var other) && other.SequenceEqual(bone.Value)));

    private static bool SameCopy(MotionCopy? a, MotionCopy? b) =>
        ReferenceEquals(a, b) ||
        a != null && b != null && a.Donor == b.Donor && a.Key == b.Key && a.Race == b.Race && a.Duration.Equals(b.Duration) && a.Samples == b.Samples &&
        a.From == b.From && a.To == b.To && a.Fit == b.Fit && SameTracks(a.Rotations, b.Rotations) && SameTracks(a.Positions, b.Positions) && SameTracks(a.Scales, b.Scales);

    private static bool SameTracks(ImmutableDictionary<string, ImmutableArray<float>> a, ImmutableDictionary<string, ImmutableArray<float>> b) =>
        ReferenceEquals(a, b) || a.Count == b.Count && a.All(bone => b.TryGetValue(bone.Key, out var other) && other.SequenceEqual(bone.Value));

    private static bool SameBones(IReadOnlyDictionary<string, BoneTransform>? a, IReadOnlyDictionary<string, BoneTransform>? b) =>
        a == null ? b == null : b != null && a.Count == b.Count && a.All(bone => b.TryGetValue(bone.Key, out var other) && other == bone.Value);
}
