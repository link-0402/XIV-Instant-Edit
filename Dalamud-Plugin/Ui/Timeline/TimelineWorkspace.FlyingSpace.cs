using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Space from the game: while the free camera flies or in GPose, with the game holding the keyboard and no bones on the character,
/// it plays or pauses the Timeline wherever the mouse is, and is taken from the game so the character doesn't jump. While the UI is
/// hidden it does so from the framework update, bones or not.
/// </summary>
internal sealed partial class TimelineWorkspace
{
    // The only key Space from the game takes.
    private static readonly VirtualKey[] GameSpaceKeys = [VirtualKey.SPACE];

    // The ImGui frame this workspace took Space from the game in: the bones on the character leave Space alone in it.
    private int gameSpaceFrame = -1;

    /// <summary>
    /// Whether Space plays the Timeline from the game: while the free camera flies or in GPose (<paramref name="flyingOrGPose"/>), not
    /// while the bones show on the character (<paramref name="overlayWanted"/>, where Space is theirs) unless the UI is hidden
    /// (<paramref name="uiHidden"/>, where they don't draw), only with something to play (<paramref name="canPlay"/>) and while the game
    /// has the keyboard (<paramref name="gameHasKeyboard"/>).
    /// </summary>
    internal static bool GameSpacePlays(bool flyingOrGPose, bool uiHidden, bool overlayWanted, bool canPlay, bool gameHasKeyboard) =>
        flyingOrGPose && (uiHidden || !overlayWanted) && canPlay && gameHasKeyboard;

    /// <summary>
    /// Every frame the Timeline window draws: while <see cref="GameSpacePlays"/>, Space is taken from the game at the next game frame and
    /// plays or pauses through the play bar. In GPose without the free camera, only while no window has the focus. Whether it took Space
    /// this frame, which the free camera then leaves alone.
    /// </summary>
    internal bool HandleGameSpace()
    {
        var flying = host.FreeCamera.On;
        // Nothing is read outside GPose while the free camera is off: Space jumps there.
        if (!flying && !GameMain.IsInGPose())
            return false;
        var io = ImGui.GetIO();
        var gameHasKeyboard = !io.WantCaptureKeyboard && !io.WantTextInput && !ShortcutKeys.GameTyping() && !ImGui.IsAnyItemActive() &&
                              !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) && !keys.Ctrl && !keys.Alt &&
                              (flying || !ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow));
        if (!GameSpacePlays(true, false, OverlayWanted, playBar.CanPlay, gameHasKeyboard))
            return false;
        keys.ClaimOnly(GameSpaceKeys);
        gameSpaceFrame = ImGui.GetFrameCount();
        if (keys.Pressed(ImGuiKey.Space, VirtualKey.SPACE, ctrl: false))
            playBar.PlayKey();
        return true;
    }

    /// <summary>
    /// On the framework update while nothing draws (the UI hidden), before the free camera's: as <see cref="HandleGameSpace"/>, bones on
    /// the character or not, Space is taken from the game's key state and a new press plays or pauses. Whether Space is the Timeline's
    /// this update.
    /// </summary>
    internal bool HandleHiddenSpace(bool gposing)
    {
        var gameHasKeyboard = !ShortcutKeys.GameTyping() && !ShortcutKeys.Down(VirtualKey.CONTROL) && !ShortcutKeys.Down(VirtualKey.MENU);
        if (!GameSpacePlays(host.FreeCamera.On || gposing, true, OverlayWanted, playBar.CanPlay, gameHasKeyboard))
            return false;
        if (keys.TakeFromGame(VirtualKey.SPACE))
            playBar.PlayKey();
        return true;
    }
}
