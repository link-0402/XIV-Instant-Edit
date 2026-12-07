using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Models;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The Penetration layer picker: this clip's role, a partner workspace's open clip, the opening, and whether the partner takes the other
/// side. A menu asks for it (<see cref="Request"/>) and it opens on the next draw at the own level of the window that asked, as the Link
/// picker does. Add adds the layer here as one undo step, and asks the host to add the other side to the partner's clip on the next
/// framework update, as one undo step there. It also gives the penetration panel (<see cref="PenetrationFields"/>) the partners and Link back.
/// </summary>
internal sealed class PenetrationPicker(TimelineSession session, ITimelineHost host, WorkspaceKey key)
{
    private const string Popup = "##penetration-picker";

    private bool requested;
    // Whether the Bones window asked, not the Timeline window: popups are per window, so only that one opens and draws it.
    private bool inBones;
    private PenetrationRole role;
    private PenetrationTarget target;
    private WorkspaceKey? partner;
    private bool linkBack;
    private string? error;

    /// <summary>This workspace's key: whose layers these are.</summary>
    public WorkspaceKey Key => key;

    /// <summary>Whether another workspace has an editable body clip to pair with; reads no motion.</summary>
    public bool Available => host.HasLinkPartner(key);

    /// <summary>The other workspaces' ready views. Asking keeps their motion read for a couple of seconds, so ask only where it is shown.</summary>
    public IReadOnlyList<LinkView> Partners() => host.LinkPartners(key);

    /// <summary>The ready view of the workspace <paramref name="preset"/> names (null for You), without asking for it: what the layer reads anyway.</summary>
    public LinkView? Linked(Guid? preset) => host.LinkView(new WorkspaceKey(preset));

    /// <summary>
    /// Why the Add menus' item is greyed: no other workspace has a clip open, this skeleton isn't known yet, or it has none of the bones
    /// either role needs. Null when the picker may open.
    /// </summary>
    public static string? MenuRefused(SkeletonDescription? skeleton, bool hasPartner) =>
        !hasPartner ? TimelineWindowViews.LinkNoPartner
        : skeleton == null ? TimelineWindowViews.SkeletonUnknown
        : Start(skeleton) == null ? TimelineWindowViews.PenetrationNoBones
        : null;

    /// <summary>Why <paramref name="skeleton"/> can't play <paramref name="role"/> into <paramref name="target"/>: it lacks the bones. Null when it can.</summary>
    public static string? RoleRefused(SkeletonDescription skeleton, PenetrationRole role, PenetrationTarget target) =>
        MotionPenetrations.Has(skeleton, role, target) ? null : TimelineWindowViews.PenetrationNoBones;

    /// <summary>Why the layer panel greys <paramref name="target"/> for a <paramref name="role"/> layer on <paramref name="skeleton"/>: as the picker refuses it. Null when it can take it.</summary>
    public static string? TargetRefused(SkeletonDescription skeleton, PenetrationRole role, PenetrationTarget target) => RoleRefused(skeleton, role, target);

    /// <summary>
    /// Whether picking <paramref name="view"/> in the layer panel's Partner combo changes <paramref name="penetration"/>: another partner,
    /// or the same one with another clip open than the layer names.
    /// </summary>
    public static bool Repoints(MotionPenetration penetration, LinkView view) =>
        view.Key.Preset != penetration.Partner || !string.Equals(view.GamePath, penetration.PartnerClip, StringComparison.OrdinalIgnoreCase) ||
        view.Binding != penetration.PartnerBinding;

    /// <summary>
    /// The role and opening the picker starts on: giving when <paramref name="skeleton"/> can give, else receiving, into the first opening
    /// that role can take. Null when it can take none.
    /// </summary>
    public static (PenetrationRole Role, PenetrationTarget Target)? Start(SkeletonDescription skeleton)
    {
        foreach (var role in Enum.GetValues<PenetrationRole>())
            foreach (var target in Enum.GetValues<PenetrationTarget>())
                if (MotionPenetrations.Has(skeleton, role, target))
                    return (role, target);
        return null;
    }

    /// <summary>
    /// Why Add can't add <paramref name="penetration"/> to a clip of <paramref name="skeleton"/> with <paramref name="motion"/>: the skeleton
    /// lacks the role's bones, or the clip already has a layer of that role, partner and opening. Null when it can.
    /// </summary>
    public static string? AddRefused(IReadOnlyList<MotionLayer> motion, SkeletonDescription skeleton, MotionPenetration penetration) =>
        RoleRefused(skeleton, penetration.Role, penetration.Target) ??
        (MotionPenetrations.Has(motion, penetration) ? TimelineWindowViews.PenetrationAlreadyThere : null);

    /// <summary>
    /// Why the partner of <paramref name="view"/> can't take the other side of <paramref name="penetration"/>, pointing at this workspace's
    /// <paramref name="self"/> preset and clip <paramref name="path"/> at <paramref name="binding"/>: its clip is read-only, it already has
    /// that side here (<see cref="MotionPenetrations.Counterpart"/>), on or off, or its skeleton lacks the bones. Null when it can.
    /// </summary>
    public static string? BackRefused(LinkView view, MotionPenetration penetration, Guid? self, string path, int binding)
    {
        if (view.ReadOnly)
            return TimelineWindowViews.LinkReadOnly(view.Name);
        if (MotionPenetrations.Counterpart(view.Document.Motion, penetration, self) != null)
            return TimelineWindowViews.PenetrationAlreadyBack(view.Name);
        var back = MotionPenetrations.Back(penetration, self, path, binding);
        return MotionPenetrations.Has(view.Played.Skeleton, back.Role, back.Target) ? null : TimelineWindowViews.PenetrationNoBonesFor(view.Name);
    }

    /// <summary><see cref="BackRefused(LinkView, MotionPenetration, Guid?, string, int)"/> for this clip; null without an open clip.</summary>
    public string? BackRefused(LinkView view, MotionPenetration penetration) =>
        session.Source is { } source ? BackRefused(view, penetration, key.Preset, source.Clip.GamePath, source.Clip.BindingIndex) : null;

    /// <summary>The picker's Link back hover: why it is <paramref name="refused"/>, else which layer it adds on <paramref name="view"/>'s actor.</summary>
    public static string BackHover(LinkView view, MotionPenetration penetration, string? refused) =>
        refused ?? TimelineWindowViews.PenetrationBackAdds(view.Name,
            penetration.Role == PenetrationRole.Giving ? PenetrationRole.Receiving : PenetrationRole.Giving);

    /// <summary>
    /// Asks <paramref name="view"/>'s workspace to add the other side of <paramref name="penetration"/>, pointing at this clip, on the next
    /// framework update, if its clip is still the one the view shows. Nothing without an open clip here.
    /// </summary>
    public void AddBack(LinkView view, MotionPenetration penetration)
    {
        if (session.Source is not { } source)
            return;
        host.AddPenetrationBack(view.Key, MotionPenetrations.Back(penetration, key.Preset, source.Clip.GamePath, source.Clip.BindingIndex),
            TimelineWindowViews.PenetrationName(session.ActorName()), view.GamePath, view.Binding);
    }

    /// <summary>
    /// The Add menus' Penetration layer item, <paramref name="label"/> with <paramref name="hint"/> as its hover: opens the picker, in the
    /// Bones window with <paramref name="bones"/>; greyed, saying why (<see cref="MenuRefused"/>), or while the session is busy.
    /// </summary>
    public void DrawAddItem(string label, bool readOnly, string hint, bool bones = false)
    {
        var refused = MenuRefused(session.EditingSkeleton(), Available);
        if (ImGui.MenuItem(label, "", false, !readOnly && refused == null))
            Request(bones);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(readOnly ? TimelineToolbar.Busy : refused ?? hint);
    }

    /// <summary>
    /// Opens the picker on the next draw of the window that asks (the Bones window with <paramref name="bones"/>), on the role and opening
    /// this skeleton can take (<see cref="Start"/>), Link back ticked, and starts reading the partners' motion.
    /// </summary>
    public void Request(bool bones = false)
    {
        requested = true;
        inBones = bones;
        var start = session.EditingSkeleton() is { } skeleton ? Start(skeleton) : null;
        role = start?.Role ?? PenetrationRole.Giving;
        target = start?.Target ?? PenetrationTarget.Vagina;
        partner = null;
        linkBack = true;
        error = null;
        Partners();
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
        ImGui.TextColored(Theme.Label, "Penetration layer");
        ImGui.Separator();
        var views = Partners();
        if (views.Count == 0)
        {
            if (Available)
            {
                // A partner whose motion couldn't be read never gets a view: say so instead of waiting for it.
                var reading = false;
                foreach (var candidate in host.LinkCandidates(key))
                {
                    if (candidate.ReadFailed)
                        ImGui.TextColored(Theme.Warning, TimelineWindowViews.LinkUnreadable(candidate.Name));
                    else
                        reading = true;
                }
                if (reading)
                {
                    Lu.Spinner();
                    ImGui.SameLine(0, Theme.Gap);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Theme.Muted, LinkPicker.Waiting);
                }
            }
            else
                ImGui.TextColored(Theme.Hint, TimelineWindowViews.LinkNoPartner);
            return;
        }
        if (session.Source is not { } source || session.EditingSkeleton(source) is not { } skeleton)
        {
            ImGui.TextColored(Theme.Hint, TimelineWindowViews.SkeletonUnknown);
            return;
        }

        var view = views.FirstOrDefault(known => known.Key == partner) ?? views[0];
        partner = view.Key;
        using (var table = ImRaii.Table("##penetration-picker-fields", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch, Theme.Scaled(220));
                TimelineUi.Fact("Role");
                var first = true;
                foreach (var option in Enum.GetValues<PenetrationRole>())
                {
                    if (!first)
                        ImGui.SameLine(0, Theme.Gap);
                    first = false;
                    var refused = RoleRefused(skeleton, option, target);
                    using (ImRaii.Disabled(refused != null))
                    {
                        if (ImGui.RadioButton($"{TimelineWindowViews.PenetrationRoleName(option)}##penetration-pick-role-{(int)option}", role == option))
                            role = option;
                    }
                    if (refused != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(refused);
                }

                TimelineUi.Fact("Partner");
                ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
                using (var combo = ImRaii.Combo("##penetration-pick-partner", view.Name))
                {
                    if (combo.Success)
                    {
                        foreach (var other in views)
                            if (ImGui.Selectable($"{other.Name}##{other.Key.Id}", other.Key == view.Key))
                                partner = other.Key;
                    }
                    else if (LinkUi.ComboWheel.Scroll(views, view, out var next))
                        partner = next.Key;
                }

                TimelineUi.Fact("Target");
                var targets = Enum.GetValues<PenetrationTarget>();
                ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(140), ImGui.GetContentRegionAvail().X));
                using (var combo = ImRaii.Combo("##penetration-pick-target", AnimationPresentation.BoneName(MotionPenetrations.Opening(target))))
                {
                    if (combo.Success)
                    {
                        foreach (var option in targets)
                            if (ImGui.Selectable($"{AnimationPresentation.BoneName(MotionPenetrations.Opening(option))}##{(int)option}", option == target))
                                target = option;
                    }
                    else if (LinkUi.ComboWheel.Scroll(targets, target, out var next))
                        target = next;
                }
            }
        }

        var penetration = new MotionPenetration(role, target, view.Key.Preset, view.GamePath, view.Binding);
        var backRefused = BackRefused(view, penetration, key.Preset, source.Clip.GamePath, source.Clip.BindingIndex);
        using (ImRaii.Disabled(backRefused != null))
        {
            var back = linkBack && backRefused == null;
            if (ImGui.Checkbox("Link back##penetration-pick-back", ref back))
                linkBack = back;
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(BackHover(view, penetration, backRefused));

        ImGui.Spacing();
        var addRefused = AddRefused(current.Document.Motion, skeleton, penetration);
        using (ImRaii.Disabled(session.ReadOnly || addRefused != null))
        {
            if (ImGui.Button("Add##penetration-pick-add") && !session.ReadOnly && addRefused == null)
            {
                var next = MotionEdits.AddPenetration(current.Document, penetration, TimelineWindowViews.PenetrationName(view.Name), out var added);
                if (added.Length == 0)
                    error = $"An animation can have at most {MotionEvaluator.MaxLayers} bone layers.";
                else if (current.Commit(next))
                {
                    current.SelectLayer(added);
                    if (linkBack && backRefused == null)
                        AddBack(view, penetration);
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
