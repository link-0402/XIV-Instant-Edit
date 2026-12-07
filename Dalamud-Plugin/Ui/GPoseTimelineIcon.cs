using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

namespace InstantEdit.Ui;

/// <summary>
/// A small Instant Edit icon at the top left of the screen in GPose that opens the Timeline window. It hides while the
/// Timeline is open and comes back once it closes. Settings > Interface turns it off.
/// </summary>
internal sealed class GPoseTimelineIcon : Window
{
    private const ImGuiWindowFlags Still = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.AlwaysAutoResize;

    private const string Resource = "InstantEdit.GPoseIcon.png";

    private readonly Configuration config;
    private readonly IClientState clientState;
    private readonly ITextureProvider textures;
    private readonly TimelineWindow timeline;

    internal GPoseTimelineIcon(Configuration config, IClientState clientState, ITextureProvider textures, TimelineWindow timeline)
        : base("##XIVInstantEditGPoseTimelineIcon", Still, true)
    {
        this.config = config;
        this.clientState = clientState;
        this.textures = textures;
        this.timeline = timeline;
        // Always open; whether it draws is decided every frame.
        IsOpen = true;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        AllowBackgroundBlur = false;
        DisableWindowSounds = true;
        DisableFadeInFadeOut = true;
    }

    public override bool DrawConditions() => config.ShowGPoseTimelineIcon && clientState.IsGPosing && !timeline.IsOpen;

    public override void PreDraw()
    {
        var margin = Theme.Scaled(12);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + new Vector2(margin));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        var size = new Vector2(Theme.Scaled(32));
        var min = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton("##open-timeline", size);
        var hovered = ImGui.IsItemHovered();
        var image = textures.GetFromManifestResource(typeof(GPoseTimelineIcon).Assembly, Resource).GetWrapOrEmpty();
        ImGui.GetWindowDrawList().AddImage(image.Handle, min, min + size, Vector2.Zero, Vector2.One,
            ImGui.GetColorU32(new Vector4(1, 1, 1, hovered ? 1f : 0.8f)));
        if (hovered)
            ImGui.SetTooltip("Open the Timeline");
        if (clicked)
            timeline.Show();
    }
}
