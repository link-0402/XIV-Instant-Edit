using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Physics;

namespace InstantEdit.Ui;

/// <summary> Popup for creating a new collision capsule or sphere on a skeleton bone. </summary>
internal sealed partial class PhysicsWindow
{
    private const string NewShapePopup = "##physics-new-shape";

    private string newShapeName = string.Empty;
    private string newShapeStart = string.Empty;
    private string newShapeEnd = string.Empty;
    private float newShapeSize = 4f;
    private bool newShapeSphere;
    private string boneFilter = string.Empty;

    private void DrawNewShapePopup(PhysicsDocument current)
    {
        if (openNewShape)
        {
            openNewShape = false;
            ImGui.OpenPopup(NewShapePopup);
        }
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(520, 420));
        using var popup = ImRaii.Popup(NewShapePopup);
        if (!popup.Success)
            return;

        ImGui.TextColored(Theme.Label, "Create collision shape");
        Lu.HintWrapped("Areas and points can bump into this shape once added.");
        ImGui.Spacing();

        if (target is not { } found)
        {
            Lu.Hint("Couldn't find your character yet.");
            if (ImGui.Button("Close##new-shape-close"))
                ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Kind");
        ImGui.SameLine(LabelWidth);
        if (ImGui.RadioButton("Capsule##ns-cap", !newShapeSphere))
            newShapeSphere = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Sphere##ns-sph", newShapeSphere))
            newShapeSphere = true;

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Name");
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##shape-name", "such as forearm_l", ref newShapeName, PhybName.MaxLength);

        BonePicker(found.Character.Skeleton, newShapeSphere ? "On bone" : "From bone", ref newShapeStart);
        if (!newShapeSphere)
            BonePicker(found.Character.Skeleton, "To bone", ref newShapeEnd);

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, "Radius");
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Theme.Scaled(150));
        ImGui.DragFloat("##shape-size", ref newShapeSize, 0.05f, 0.1f, 100, "%.1f cm");

        var name = newShapeName.Trim();
        var problem = !PhybName.IsValid(name) || name.Length == 0 ? "Give it a name of letters, digits or symbols."
            : current.File.Collision.Names.Any(existing => existing.Text == name) ? "That name is taken."
            : !found.Character.Skeleton.HasBody(newShapeStart) ? "Pick the bone it sits on."
            : !newShapeSphere && !found.Character.Skeleton.HasBody(newShapeEnd) ? "Pick the bone it reaches to."
            : null;

        ImGui.Spacing();
        if (problem != null)
            Lu.HintWrapped(problem);

        using (ImRaii.Disabled(problem != null))
        {
            if (Lu.PrimaryButton("Create shape##add-shape-yes", enabled: problem == null))
            {
                var created = name;
                Change(current, () =>
                {
                    if (newShapeSphere)
                        current.File.Collision.Spheres.Add(new PhybSphere
                        {
                            Name = PhybName.From(created), Bone = PhybName.From(newShapeStart), Thickness = newShapeSize / 100,
                        });
                    else
                        current.File.Collision.Capsules.Add(new PhybCapsule
                        {
                            Name = PhybName.From(created), StartBone = PhybName.From(newShapeStart), EndBone = PhybName.From(newShapeEnd),
                            Radius = newShapeSize / 100,
                        });
                    if (current.File.DataType == 2)
                        current.File.DataType = 3;
                    newShapeName = string.Empty;
                    SetFocus(PhysicsFocus.ForShape(created), scrollOutline: true);
                }, $"Add shape {created}");
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##add-shape-no"))
            ImGui.CloseCurrentPopup();
    }

    private void BonePicker(PhysicsSkeleton skeleton, string label, ref string bone)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Label, label);
        ImGui.SameLine(LabelWidth);
        ImGui.SetNextItemWidth(Theme.Scaled(220));
        using var combo = ImRaii.Combo($"##{label}", bone.Length == 0 ? "Pick a bone" : AnimationPresentation.BoneName(bone), ImGuiComboFlags.HeightLarge);
        if (!combo.Success)
        {
            var current = bone;
            if (LinkUi.ComboWheel.Steps() is var steps and not 0 && skeleton.Body.Length > 0)
                bone = LinkUi.ComboWheel.Pick(skeleton.Body, candidate => candidate.Name == current, steps).Name;
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##filter", "Search", ref boneFilter, 64);
        foreach (var candidate in skeleton.Body)
        {
            var name = AnimationPresentation.BoneName(candidate.Name);
            if (boneFilter.Length > 0 && !name.Contains(boneFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ImGui.Selectable(name, candidate.Name == bone))
                bone = candidate.Name;
        }
    }
}
