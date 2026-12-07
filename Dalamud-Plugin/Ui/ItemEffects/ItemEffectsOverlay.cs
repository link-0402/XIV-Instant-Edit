using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace InstantEdit.Ui.ItemEffects;

/// <summary>
/// The Item effects gizmo: a window over the whole game screen, kept behind every other window, where the Item effects window draws
/// the gizmo on the effect's spot. It takes no input itself; only while the gizmo is held or under the mouse does it take the mouse,
/// so the game's camera stays put.
/// </summary>
internal sealed class ItemEffectsOverlay : Window
{
    private const ImGuiWindowFlags Still = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoInputs;

    private readonly ItemEffectsWindow window;

    internal ItemEffectsOverlay(ItemEffectsWindow window)
        : base("##XIVInstantEditItemEffectsOverlay", Still, true)
    {
        this.window = window;
        // Always open; whether it draws is the Item effects window's call.
        IsOpen = true;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        AllowBackgroundBlur = false;
        DisableWindowSounds = true;
        DisableFadeInFadeOut = true;
        InhibitAtkCollision = false;
    }

    public override bool DrawConditions()
    {
        if (window.OverlayWanted)
            return true;
        // A drag the overlay no longer draws ends here.
        window.EndGizmo();
        return false;
    }

    public override void PreDraw()
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        Flags = window.OverlayDragging ? Still & ~ImGuiWindowFlags.NoInputs : Still;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        ImGuiP.BringWindowToDisplayBack(ImGuiP.GetCurrentWindow());
        window.DrawOverlay();
    }
}
