using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using InstantEdit.Models;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>
/// The partner a Fix clipping layer keeps hands and forearms out of: its workspace's preset (null for You), its clip's game path and
/// binding, and its body as measured, null until it is.
/// </summary>
internal sealed record ClipPartner(Guid? Workspace, string Clip, int Binding, ClipBody? Body = null);

/// <summary>What a Fix clipping layer does with its partner. Pure.</summary>
internal static class ClipPartners
{
    /// <summary>
    /// Whether <paramref name="layer"/> is a Fix clipping layer that keeps out of a partner's body, on or off: it follows the partner's
    /// body track (<see cref="Track"/>), under its own key. Not while the partner isn't measured.
    /// </summary>
    public static bool FollowsPartner(MotionLayer layer) =>
        layer.Fix is { Kind: MotionFixKind.Clipping, Partner.Body.Bones.IsEmpty: false } fix && (fix.Clip & (ClipChecks.Hands | ClipChecks.Forearms)) != 0;

    /// <summary>Whether the partner's track may change what <paramref name="layer"/> does: it follows one and is on itself. What code that has no tracks asks.</summary>
    public static bool MayChange(MotionLayer layer) =>
        FollowsPartner(layer) && layer.Fix!.Body != null && layer.Amount > 0 && MotionEvaluator.Weighted(layer);

    /// <summary>
    /// The tracks in <paramref name="links"/> that the Fix clipping layers among <paramref name="layers"/> follow, for a motion made of the clip's
    /// own layers: a correction is one of them, while a link, a look or a pin on a partner stays off without its track.
    /// </summary>
    public static MotionLinkSet Tracks(IReadOnlyList<MotionLayer> layers, MotionLinkSet links) =>
        new(links.Tracks.RemoveRange(links.Tracks.Keys.Except(layers.Where(FollowsPartner).Select(layer => layer.Key), StringComparer.Ordinal)));

    /// <summary>Fix clipping layer <paramref name="layer"/>'s partner as the link its track plans as: hips to hips.</summary>
    public static MotionLink AsLink(MotionLayer layer) => layer.Fix?.Partner is { } partner
        ? new MotionLink("j_kosi", partner.Workspace, "j_kosi", partner.Clip, partner.Binding)
        : throw new ArgumentException("The layer has no partner.", nameof(layer));

    /// <summary>
    /// The partner's measured <paramref name="body"/> as its clip moves it: at each sample every one of the body's bones in model space,
    /// with the partner's <paramref name="own"/> edits, Customize+ profile and bust, places and scales times <paramref name="ratio"/>
    /// (partner size over this character's). A bone the partner's skeleton lacks has no scale. Leaves <paramref name="played"/> as it was;
    /// <paramref name="buffer"/> as for <see cref="MotionLinks.Track"/>. No partner track goes in, its own Fix clipping layers' neither: what
    /// follows your corrected hands may read this layer's track, so this one must not depend on them.
    /// </summary>
    public static LinkTrack Track(MotionClip played, IReadOnlyList<MotionLayer> own, ClipBody body, float ratio, CancellationToken token,
        StrongBox<MotionClip?>? buffer = null)
    {
        if (!float.IsFinite(ratio) || ratio <= 0)
            throw new ArgumentOutOfRangeException(nameof(ratio), "The partners' size ratio is invalid.");
        var edited = played.CloneInto(buffer?.Value);
        if (buffer != null)
            buffer.Value = edited;
        MotionEvaluator.Apply(edited, own, token);
        var skeleton = edited.Skeleton;
        var index = MotionEvaluator.Index(skeleton);
        var bones = body.Bones.Select(bone => index.GetValueOrDefault(bone.Name, -1)).ToArray();
        var rig = ClipRig.On(skeleton, body);
        var absent = new MotionTransform(Vector3.Zero, Quaternion.Identity, Vector3.Zero);
        var local = new MotionTransform[edited.Bones];
        var shaped = new MotionTransform[edited.Bones];
        var samples = ImmutableArray.CreateBuilder<MotionTransform>(edited.Samples * bones.Length);
        for (var i = 0; i < edited.Samples; i++)
        {
            if ((i & 63) == 0)
                token.ThrowIfCancellationRequested();
            for (var b = 0; b < local.Length; b++)
                local[b] = edited.Get(i, b);
            rig.Shape(local, shaped);
            var model = MotionEvaluator.ModelSpace(skeleton, shaped);
            foreach (var bone in bones)
                samples.Add(bone < 0 ? absent : model[bone] with { Position = model[bone].Position * ratio, Scale = model[bone].Scale * ratio });
        }
        var all = samples.MoveToImmutable();
        return new LinkTrack(all, all, edited.Duration, bones.Length);
    }
}

/// <summary>A partner's measured body along its track, for <see cref="ClipFix"/>: all of it one surface, posed at a timeline frame.</summary>
internal sealed class ClipPartnerBody
{
    private readonly LinkTrack track;
    private readonly ClipRig rig;
    // Of each bone the partner has: its place in the body's bones, which the track's samples hold.
    private readonly int[] parts;

    private ClipPartnerBody(LinkTrack track, ClipRig rig, SkeletonDescription skeleton, int[] parts) =>
        (this.track, this.rig, Skeleton, this.parts) = (track, rig, skeleton, parts);

    /// <summary>The bones the partner has, each on its own: what the surface's points ride.</summary>
    public SkeletonDescription Skeleton { get; }

    public int Count => rig.Count(ClipPart.Body);

    /// <summary><paramref name="body"/> along <paramref name="track"/>, or null when the track is of another body or holds none of its bones.</summary>
    public static ClipPartnerBody? For(ClipBody body, LinkTrack track)
    {
        if (track.Width != body.Bones.Length)
            return null;
        var parts = Enumerable.Range(0, body.Bones.Length).Where(part => track.At(0, part).After.Scale != Vector3.Zero).ToArray();
        if (parts.Length == 0)
            return null;
        var flat = new SkeletonDescription("partner", "", [.. parts.Select(part =>
            new SkeletonBone(body.Bones[part].Name, -1, 0, new BoneTransform(Vector3.Zero, Quaternion.Identity, Vector3.One)))], [], [], []);
        // The track's bones are shaped already, and the partner's arms are in the way as the rest of it is.
        var whole = body with { Plus = null, Bust = Vector3.One, Points = ClipBody.Pack([.. ClipBodies.Points(body).Select(point => point with { Part = ClipPart.Body })]) };
        return new ClipPartnerBody(track, ClipRig.On(flat, whole), flat, parts);
    }

    /// <summary>The partner's bones at timeline <paramref name="frame"/>, in this character's model space.</summary>
    public MotionTransform[] At(float frame) => [.. parts.Select(part => track.At(frame, part).After)];

    /// <summary>Whether a ball comes near the body posed by <paramref name="bones"/> (<see cref="ClipRig.Near"/>).</summary>
    public bool Near(MotionTransform[] bones, Vector3 centre, float radius) => rig.Near(bones, centre, radius);

    public void Pose(MotionTransform[] bones, Span<Vector3> positions, Span<Vector3> normals) => rig.Pose(bones, ClipPart.Body, positions, normals);

    /// <summary>The bone of <see cref="Skeleton"/> a point rides most, -1 for none.</summary>
    public int Owner(int point) => rig.Owner(ClipPart.Body, point);
}
