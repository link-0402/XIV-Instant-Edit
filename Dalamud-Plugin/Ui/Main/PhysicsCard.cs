using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;

namespace InstantEdit.Ui.Main;

/// <summary> Quick Actions' physics editor: opens the physics builder window. The card key stays "body-physics". </summary>
internal sealed class PhysicsCard
{
    private Action? _openPhysics;

    public PhysicsCard()
    {
        Card = new QuickAction("body-physics", FontAwesomeIcon.Feather, "Physics editor",
            "Build a body physics preset with collisions fitted to your body and Customize+ " +
            "profile. Tune each area with sliders, preview it right away, then save it to a mod.",
            DrawPhysicsAction);
    }

    public QuickAction Card { get; }

    public void Attach(Action open) => _openPhysics = open;

    private void DrawPhysicsAction()
    {
        using (ImRaii.Disabled(_openPhysics is null))
        {
            if (ImGui.Button("Open physics editor##quick-physics"))
                _openPhysics?.Invoke();
        }
        if (_openPhysics is null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("The physics editor didn't start.");
    }
}
