using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace InstantEdit.Ui.ModelParts;

/// <summary> The part outlines: a window over the whole game screen, behind every other window, that takes no input. </summary>
internal sealed class ModelPartsOverlay : Window
{
    private readonly ModelPartsWindow window;

    internal ModelPartsOverlay(ModelPartsWindow window)
        : base("##XIVInstantEditModelPartsOverlay", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoInputs, true)
    {
        this.window = window;
        // Always open; whether it draws is the Model parts window's call.
        IsOpen = true;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        AllowBackgroundBlur = false;
        DisableWindowSounds = true;
        DisableFadeInFadeOut = true;
        InhibitAtkCollision = false;
    }

    public override bool DrawConditions() => window.OverlayWanted;

    public override void PreDraw()
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        ImGuiP.BringWindowToDisplayBack(ImGuiP.GetCurrentWindow());
        window.DrawOutlines();
    }
}
