using System.Collections.Immutable;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// Pins attached to a partner's bone (<see cref="MotionPin.Partner"/>). Each has its own partner track, keyed
/// <see cref="TrackKey"/>, built as a look's is (<see cref="MotionLooks.PartnerOwn"/>). Pure.
/// </summary>
internal static class MotionPins
{
    /// <summary>Whether <paramref name="pin"/> rides a partner's bone.</summary>
    public static bool FollowsPartner(MotionPin pin) => pin.Partner != null;

    /// <summary>Whether <paramref name="layer"/> is a pin layer with a pin on a partner's bone.</summary>
    public static bool FollowsPartner(MotionLayer layer) => layer.Kind == MotionLayerKind.Pin && layer.Pins.Any(FollowsPartner);

    /// <summary>
    /// Whether a pin layer's pins on a partner's bone may change the motion once their tracks are there: on, with some weight and a pull,
    /// and one of them acting (<see cref="PinChains.Acting"/>). What code that has no tracks asks, as <see cref="MotionLinks.MayChange"/>.
    /// </summary>
    public static bool MayChange(MotionLayer layer) =>
        FollowsPartner(layer) && layer.Amount > 0 && MotionEvaluator.Weighted(layer) && PinChains.Acting(layer).Any(FollowsPartner);

    /// <summary>The key of the partner track of the pin on <paramref name="bone"/> in the layer keyed <paramref name="layerKey"/>.</summary>
    public static string TrackKey(string layerKey, string bone) => layerKey + "/" + bone;

    /// <summary>The link a partner pin builds its track as: from the pinned bone to the partner's bone. Throws for a pin without a partner.</summary>
    public static MotionLink AsLink(MotionPin pin) =>
        pin is { Partner: { } partner, RelativeTo: { } bone }
            ? new MotionLink(pin.Bone, partner.Workspace, bone, partner.Clip, partner.Binding)
            : throw new ArgumentException("The pin doesn't follow a partner.", nameof(pin));

    /// <summary>The bone of this skeleton <paramref name="pin"/> rides, if any: none for a pin on a partner's bone.</summary>
    public static string? OwnRelativeTo(MotionPin pin) => pin.Partner == null ? pin.RelativeTo : null;

    /// <summary>The partner tracks an active pin layer follows: one per pin on a partner's bone, by <see cref="TrackKey"/>.</summary>
    public static IEnumerable<(string Key, MotionLink Link)> Followed(MotionLayer layer)
    {
        if (layer.Kind != MotionLayerKind.Pin || !(layer.Amount > 0) || !MotionEvaluator.Weighted(layer))
            yield break;
        foreach (var pin in layer.Pins)
            if (pin is { Partner: not null, RelativeTo: not null })
                yield return (TrackKey(layer.Key, pin.Bone), AsLink(pin));
    }

    /// <summary>
    /// <paramref name="layers"/> with every pin on a partner's bone left out, with its keys: what a partner's own edits hold, so two clips
    /// pinned to each other never read each other's result.
    /// </summary>
    public static ImmutableArray<MotionLayer> WithoutPartnerPins(IEnumerable<MotionLayer> layers) =>
    [
        .. layers.Select(layer =>
        {
            if (!FollowsPartner(layer))
                return layer;
            var gone = layer.Pins.Where(FollowsPartner).Select(pin => pin.Bone).ToArray();
            return layer with
            {
                Pins = [.. layer.Pins.Where(pin => !FollowsPartner(pin))],
                Keys = [.. layer.Keys.Select(key => key with { Bones = key.Bones.RemoveRange(gone) }).Where(key => !key.Bones.IsEmpty)],
            };
        }),
    ];
}
