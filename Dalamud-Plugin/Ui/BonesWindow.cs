using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace InstantEdit.Ui;

/// <summary>
/// The Bones window: the body's bone map and a list of every bone to pick bones on, and the panel
/// that turns, moves and scales them in the Timeline window's selected bone layer at its playhead.
/// It follows the Timeline window, which owns everything it shows and draws it.
/// </summary>
internal sealed class BonesWindow : LinkUi.ToolWindow
{
    private readonly TimelineWindow timeline;
    // The clip the title names, so the title is built again only when it changes.
    private string? titled;

    // The map and the rotation ball read the wheel themselves.
    internal BonesWindow(TimelineWindow timeline)
        : base("Bones###XIVInstantEditBones", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.timeline = timeline;
        Size = new Vector2(1200, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(620, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        AllowPinning = true;
        RespectCloseHotkey = true;
    }

    /// <summary> Before the window begins: the title names the open clip, "Bones · Sit idle 3", or reads "Bones" with none. </summary>
    protected override void OnPreDraw()
    {
        var clip = timeline.ClipTitle;
        if (clip == titled)
            return;
        titled = clip;
        WindowName = clip == null ? "Bones###XIVInstantEditBones" : $"Bones · {clip}###XIVInstantEditBones";
    }

    protected override void DrawContent() => timeline.DrawBones();
}
