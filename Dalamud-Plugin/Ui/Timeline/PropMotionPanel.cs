using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The side panel of a prop's view while its Motion band is the selection: what the prop's motion starts from (it follows its
/// actor, starts still, or starts from its motion in the mod when the mod has one), each with a line on what it does, then its
/// bones, its length and when it plays. A pick is one undo step on the clip's editor.
/// </summary>
internal sealed class PropMotionPanel(TimelineSession session)
{
    public void Draw()
    {
        if (session.Prop is not { Owner: { } owner, Set: { } set, Data: { } data } view)
            return;
        var partner = view.Partner;
        var shown = view.ShownBase;
        Lu.Icon(FontAwesomeIcon.Tools, TimelineWindowViews.LaneColour(TimelineLane.Motion));
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, TimelineWindowViews.LaneName(TimelineLane.Motion));
        ImGui.Spacing();
        foreach (var kind in PropRows.Bases(view.AsSavedOffered))
        {
            using (ImRaii.Disabled(session.ReadOnly))
            {
                if (ImGui.RadioButton($"{PropRows.BaseName(kind, partner)}##prop-base-{(int)kind}", shown == kind) && shown != kind)
                    owner.Commit(PropMotions.SetBase(owner.Document, set, kind));
            }
            Lu.HintWrapped(PropRows.BaseHint(kind, partner));
        }
        ImGui.Spacing();
        Lu.HintWrapped(PropRows.LayersAdd);
        using (var facts = ImRaii.Table("##prop-motion-facts", 2, ImGuiTableFlags.SizingFixedFit))
        {
            if (facts.Success)
            {
                ImGui.TableSetupColumn("##fact", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
                TimelineUi.Fact("Bones");
                ImGui.TextUnformatted(data.Skeleton.Bones.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                TimelineUi.Fact("Length");
                ImGui.TextUnformatted(TimelineWindowViews.LengthText(owner.Document));
            }
        }
        Lu.HintWrapped(PropRows.PlaysWith(partner));
        Lu.HintWrapped(PropRows.ShowsInPreview);
    }
}
