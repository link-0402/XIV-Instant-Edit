using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Impact layer picker: the areas that jiggle and what hits them. A menu asks for it (<see cref="Request"/>) and it opens on the next
/// draw at the own level of the window that asked, as the Penetration picker does. Add adds the layer as one undo step and starts reading
/// the actor's skin, which lands in the layer when it is done (<see cref="ImpactMeasure"/>). It also gives the impact panel
/// (<see cref="ImpactFields"/>) the partners.
/// </summary>
internal sealed class ImpactPicker(TimelineSession session, ITimelineHost host, WorkspaceKey key)
{
    private const string Popup = "##impact-picker";

    private bool requested;
    // Whether the Bones window asked, not the Timeline window: popups are per window, so only that one opens and draws it.
    private bool inBones;
    private ImpactAreas areas;
    private bool ownHands;
    // The partner whose parts hit too, null for none, and those parts.
    private WorkspaceKey? partner;
    private ImpactHitters hits;
    private string? error;

    /// <summary>Whether another workspace has an editable body clip to be hit by; reads no motion.</summary>
    public bool Available => host.HasLinkPartner(key);

    /// <summary>The other workspaces' ready views. Asking keeps their motion read for a couple of seconds, so ask only where it is shown.</summary>
    public IReadOnlyList<LinkView> Partners() => host.LinkPartners(key);

    /// <summary>
    /// Whether picking <paramref name="view"/> in the layer panel's Partner combo changes <paramref name="impact"/>: no partner yet,
    /// another partner, or the same one with another clip open.
    /// </summary>
    public static bool Repoints(MotionImpact impact, LinkView view) =>
        !MotionImpacts.HasPartner(impact) || view.Key.Preset != impact.Partner ||
        !string.Equals(view.GamePath, impact.PartnerClip, StringComparison.OrdinalIgnoreCase) || view.Binding != impact.PartnerBinding;

    /// <summary><paramref name="impact"/> hit by <paramref name="view"/>'s open clip, or by no partner without one.</summary>
    public static MotionImpact Retarget(MotionImpact impact, LinkView? view) => view == null
        ? impact with { Partner = null, PartnerClip = null, PartnerBinding = 0 }
        : impact with { Partner = view.Key.Preset, PartnerClip = view.GamePath, PartnerBinding = view.Binding };

    /// <summary>
    /// The impact a Partner pick makes: pointed at <paramref name="view"/>'s open clip (also the partner it names, which may have opened
    /// another), or at no partner for null; null when the pick changes nothing.
    /// </summary>
    public static MotionImpact? Picked(MotionImpact impact, LinkView? view) =>
        view == null ? MotionImpacts.HasPartner(impact) ? Retarget(impact, null) : null
        : Repoints(impact, view) ? Retarget(impact, view) : null;

    /// <summary>Why the Add menus' item is greyed: this skeleton isn't known yet, or it has none of the areas' bones; null when it may open.</summary>
    public static string? MenuRefused(SkeletonDescription? skeleton) =>
        skeleton == null ? TimelineWindowViews.SkeletonUnknown
        : MotionImpacts.Present(skeleton) == ImpactAreas.None ? TimelineWindowViews.ImpactNoBones
        : null;

    /// <summary>Why <paramref name="area"/>'s tick is greyed: the skeleton has none of its bones; null when it has.</summary>
    public static string? AreaRefused(SkeletonDescription skeleton, JiggleArea area) =>
        BodyJiggleBones.Has(skeleton, area) ? null : TimelineWindowViews.ImpactAreaMissing(area);

    /// <summary>Why Add is greyed: no area the skeleton has is ticked, or nothing hits; null when it may add.</summary>
    public static string? AddRefused(SkeletonDescription skeleton, MotionImpact impact) =>
        (impact.Areas & MotionImpacts.Present(skeleton)) == ImpactAreas.None ||
        !impact.OwnHands && !(MotionImpacts.HasPartner(impact) && impact.PartnerHits != ImpactHitters.None)
            ? TimelineWindowViews.ImpactNothing
            : null;

    /// <summary>What the picker starts on: every area the skeleton has, hit by its own hands.</summary>
    public static MotionImpact Start(SkeletonDescription skeleton) => new(MotionImpacts.Present(skeleton));

    /// <summary>A new impact layer's name: "Impact 1", then "Impact 2" and on, counting the clip's impact layers.</summary>
    public static string Name(IReadOnlyList<MotionLayer> motion) =>
        $"{MotionEdits.KindName(MotionLayerKind.Impact)} {motion.Count(layer => layer.Kind == MotionLayerKind.Impact) + 1}";

    /// <summary>
    /// The Add menus' Impact layer item, <paramref name="label"/> with <paramref name="hint"/> as its hover: opens the picker, in the Bones
    /// window with <paramref name="bones"/>; greyed, saying why (<see cref="MenuRefused"/>), or while the session is busy.
    /// </summary>
    public void DrawAddItem(string label, bool readOnly, string hint, bool bones = false)
    {
        var refused = MenuRefused(session.EditingSkeleton());
        if (ImGui.MenuItem(label, "", false, !readOnly && refused == null))
            Request(bones);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(readOnly ? TimelineToolbar.Busy : refused ?? hint);
    }

    /// <summary>Opens the picker on the next draw of the window that asks (the Bones window with <paramref name="bones"/>), on <see cref="Start"/>.</summary>
    public void Request(bool bones = false)
    {
        requested = true;
        inBones = bones;
        var start = session.EditingSkeleton() is { } skeleton ? Start(skeleton) : new MotionImpact(ImpactAreas.All);
        areas = start.Areas;
        ownHands = start.OwnHands;
        partner = null;
        hits = ImpactHitters.All;
        error = null;
    }

    /// <summary>
    /// The picker, while it is open; drawn at the window's own level by the window that asked for it: the Bones window with
    /// <paramref name="bones"/>, else the Timeline window.
    /// </summary>
    public void Draw(TimelineEditor current, bool bones)
    {
        if (bones != inBones)
            return;
        if (requested)
        {
            ImGui.OpenPopup(Popup);
            requested = false;
        }
        using var popup = ImRaii.Popup(Popup);
        if (!popup.Success)
            return;
        using var wrap = ImRaii.TextWrapPos(Theme.Scaled(360));
        ImGui.TextColored(Theme.Label, "Impact layer");
        ImGui.Separator();
        if (session.Source is not { } source || session.EditingSkeleton(source) is not { } skeleton)
        {
            ImGui.TextColored(Theme.Hint, TimelineWindowViews.SkeletonUnknown);
            return;
        }

        using (var table = ImRaii.Table("##impact-picker-fields", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch, Theme.Scaled(220));
                areas = ImpactFields.DrawAreas("##impact-pick-area", areas, skeleton);
                TimelineUi.Fact("Hit by");
                ImGui.Checkbox("Own hands##impact-pick-hands", ref ownHands);
                // A partner whose view went (its clip closed) is none.
                var views = Partners();
                var view = partner is { } picked ? views.FirstOrDefault(known => known.Key == picked) : null;
                partner = view?.Key;
                if (ImpactFields.DrawPartner("##impact-pick-partner", view?.Name ?? TimelineWindowViews.ImpactNoPartner, this,
                        other => other?.Key == partner, out var next))
                    partner = next?.Key;
                if (partner != null)
                    hits = ImpactFields.DrawHitters("##impact-pick-hits", hits);
            }
        }

        ImGui.Spacing();
        var chosen = partner is { } chosenKey ? Partners().FirstOrDefault(known => known.Key == chosenKey) : null;
        var impact = Retarget(new MotionImpact(areas & MotionImpacts.Present(skeleton), ownHands, PartnerHits: hits), chosen);
        var addRefused = AddRefused(skeleton, impact);
        using (ImRaii.Disabled(session.ReadOnly || addRefused != null))
        {
            if (ImGui.Button("Add##impact-pick-add") && !session.ReadOnly && addRefused == null)
            {
                var next = MotionEdits.AddImpact(current.Document, impact, Name(current.Document.Motion), out var added);
                if (added.Length == 0)
                    error = $"An animation can have at most {MotionEvaluator.MaxLayers} bone layers.";
                else if (current.Commit(next))
                {
                    current.SelectLayer(added);
                    // The skin lands in the layer once read: folded into this add while it is still the latest step.
                    session.ImpactMeasure.Start(TimelineSession.ClipKey(source), added, current.Document, session.ImpactRead());
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        if (addRefused != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(addRefused);
        if (error != null)
            ImGui.TextColored(Theme.Error, error);
    }
}
