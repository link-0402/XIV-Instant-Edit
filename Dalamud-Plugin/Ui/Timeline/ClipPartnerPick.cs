using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>The partner a Fix clipping layer keeps hands out of: what a new layer starts with, what a pick makes, and its line. No ImGui.</summary>
internal static class ClipPartnerPick
{
    /// <summary>
    /// The partner a new layer of <paramref name="doc"/> starts with among <paramref name="others"/>, the other actors with a clip open:
    /// the first one a layer of the clip already follows, else the first one standing <paramref name="onYourSpot"/> in the scene; null for
    /// none. One standing anywhere else has nothing to do with this clip as far as anyone can tell: it is only picked by hand. Not measured yet.
    /// </summary>
    public static ClipPartner? Start(TimelineDocument doc, IReadOnlyList<LinkCandidate> others, Func<WorkspaceKey, bool> onYourSpot)
    {
        var partner = others.FirstOrDefault(other => doc.Motion.Any(layer => Follows(layer, other.Key))) ?? others.FirstOrDefault(other => onYourSpot(other.Key));
        return partner == null ? null : new ClipPartner(partner.Key.Preset, partner.GamePath, partner.Binding);
    }

    /// <summary>Whether <paramref name="layer"/> follows <paramref name="key"/>'s clip, a Fix clipping layer with it as its partner too.</summary>
    private static bool Follows(MotionLayer layer, WorkspaceKey key) =>
        LayerShare.PointsAt(layer, key) || layer.Fix?.Partner is { } partner && new WorkspaceKey(partner.Workspace) == key;

    /// <summary>Whether <paramref name="view"/> (null for None) is the combo's entry for <paramref name="partner"/>.</summary>
    public static bool Current(ClipPartner? partner, LinkView? view) =>
        view == null ? partner == null : partner != null && view.Key.Preset == partner.Workspace;

    /// <summary>
    /// What picking <paramref name="view"/> (null for None) makes of <paramref name="partner"/>: another partner comes unmeasured, the same
    /// one with another clip open keeps its body. False when the pick changes nothing.
    /// </summary>
    public static bool Picked(ClipPartner? partner, LinkView? view, out ClipPartner? next)
    {
        next = view == null ? null
            : new ClipPartner(view.Key.Preset, view.GamePath, view.Binding, partner?.Workspace == view.Key.Preset ? partner?.Body : null);
        return view == null ? partner != null
            : !Current(partner, view) || !string.Equals(view.GamePath, partner!.Clip, StringComparison.OrdinalIgnoreCase) || view.Binding != partner.Binding;
    }

    /// <summary>
    /// The line under the Partner combo: how <paramref name="partner"/>, called <paramref name="name"/>, was measured, that it is being
    /// measured (<paramref name="measuring"/>) or couldn't be (<paramref name="problem"/>), or that only your body counts, because it isn't
    /// measured or its clip can't be followed now (<paramref name="off"/> says why). Null without a partner.
    /// </summary>
    public static ClipBodyLine? Line(ClipPartner? partner, string name, bool measuring, string? problem, string? off, bool face = true) =>
        partner == null ? null
        : measuring ? new ClipBodyLine($"Measuring {name}", ClipLineTone.Busy, false)
        : problem != null ? new ClipBodyLine(problem, ClipLineTone.Error, false)
        : partner.Body == null ? new ClipBodyLine($"Not measured{OwnOnly}", ClipLineTone.Muted, false)
        : off != null ? new ClipBodyLine(off.TrimEnd('.') + OwnOnly, ClipLineTone.Muted, false)
        : new ClipBodyLine(face ? "Measured with their outfit" : "Measured without their face", ClipLineTone.Muted, false);

    /// <summary>
    /// The line under that one for a <paramref name="partner"/> that counts now (<paramref name="off"/> is null) while it stands
    /// <paramref name="elsewhere"/> in the scene: the layer takes both actors to share one spot, as links, looks and pins do
    /// (<see cref="MotionLooks"/>), so their clips fit each other wherever the actors are put. Null otherwise.
    /// </summary>
    public static ClipBodyLine? SpotLine(ClipPartner? partner, string name, string? off, bool elsewhere) =>
        partner?.Body != null && off == null && elsewhere ? new ClipBodyLine($"{name} counts as on your spot, as for links and pins.", ClipLineTone.Muted, false) : null;

    private const string OwnOnly = ", so only your body counts.";
}
