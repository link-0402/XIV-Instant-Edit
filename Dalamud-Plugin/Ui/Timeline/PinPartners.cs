using System.Numerics;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The pin settings' Actor row and Attach popup, without ImGui (<see cref="PinPartnerFields"/> draws them): whose bones a pin may
/// ride, the track an attach reads, the key it sets and the change it makes. Pure.
/// </summary>
internal static class PinPartners
{
    /// <summary>
    /// The Actor row's choices: this actor first ("You" for the player, else its name), then each other workspace by name, and the one
    /// the pin rides, <paramref name="attached"/>, named <paramref name="attachedName"/>, even while its clip is closed.
    /// </summary>
    public static IEnumerable<(WorkspaceKey Key, string Name)> Actors(WorkspaceKey self, string ownName, IEnumerable<LinkCandidate> candidates,
        WorkspaceKey attached, string? attachedName)
    {
        var choices = candidates.Where(candidate => candidate.Key != self).Select(candidate => (Key: candidate.Key, Name: candidate.Name))
            .Prepend((Key: self, Name: self.IsSelf ? TimelineWindowViews.PinYou : ownName)).ToList();
        if (choices.All(choice => choice.Key != attached))
            choices.Add((attached, attachedName ?? TimelineWindowViews.PinSomePartner));
        return choices;
    }

    /// <summary>
    /// The track an attach to <paramref name="partnerBone"/> of <paramref name="partner"/>'s open clip reads, as the partner links build it
    /// for the pin (<see cref="LinkFollow.Pin"/>): from the partner's own edits, its Fix clipping layers with their tracks, at the partner's size over <paramref name="mine"/>. Throws
    /// <see cref="MotionEvaluator.Missing"/> for a bone the partner lacks.
    /// </summary>
    public static LinkTrack AttachTrack(LinkView partner, string partnerBone, float mine, CancellationToken token) =>
        MotionLinks.Track(partner.Played, MotionLooks.PartnerOwn(partner.Document.Motion), partnerBone, (partner.Size ?? 0) / mine, token, fixes: partner.Fixes);

    /// <summary>
    /// The key an attach sets on <paramref name="bone"/> at <paramref name="frame"/>: where <paramref name="beforeModel"/> has it on the
    /// partner bone <paramref name="track"/> follows, keeping the gap, or snapped onto it (<see cref="AttachKey"/>).
    /// </summary>
    public static MotionTransform AttachSpot(MotionTransform[] beforeModel, int bone, LinkTrack track, int frame, bool snap) =>
        AttachKey(PinSolver.PinSpace(beforeModel, bone, track.At(frame).After) with { Scale = Vector3.One }, snap);

    /// <summary>
    /// <paramref name="pin"/> of layer <paramref name="layer"/> attached to <paramref name="partnerBone"/> of <paramref name="partner"/> and
    /// keyed with <paramref name="key"/> at <paramref name="frame"/>, as one change: its old keys go.
    /// </summary>
    public static TimelineDocument Attach(TimelineDocument doc, string layer, MotionPin pin, LinkView partner, string partnerBone, int frame, MotionTransform key) =>
        MotionEdits.SetKey(MotionEdits.SetPin(doc, layer, Attached(pin, partner, partnerBone)), layer, frame, pin.Bone, key.ToBone());

    /// <summary>
    /// The key an attach sets, from the bone's <paramref name="spot"/> in the partner bone's space: that spot, keeping the gap, or with
    /// <paramref name="snap"/> its joint on the partner's joint, its turn kept.
    /// </summary>
    public static MotionTransform AttachKey(MotionTransform spot, bool snap) => snap ? spot with { Position = Vector3.Zero, Scale = Vector3.One } : spot;

    /// <summary>The frame an attach keys at: the playhead, kept inside the layer.</summary>
    public static int AttachFrame(MotionLayer layer, int playhead) => Math.Clamp(playhead, layer.Start, Math.Max(layer.Start, layer.End));

    /// <summary>
    /// <paramref name="pin"/> attached to <paramref name="partnerBone"/> of <paramref name="partner"/>'s open clip: keyed (the gap or the snap
    /// is its key) and off the floor, which only a pin held relative to the character has.
    /// </summary>
    public static MotionPin Attached(MotionPin pin, LinkView partner, string partnerBone) =>
        pin with { Partner = new(partner.Key.Preset, partner.GamePath, partner.Binding), RelativeTo = partnerBone, Planted = false, Floor = false };
}
