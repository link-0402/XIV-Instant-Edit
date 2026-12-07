using System.Numerics;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using InstantEdit.Models;
using InstantEdit.Services.Materials;
using InstantEdit.Ui.Main;
using InstantEdit.Ui.Timeline;

namespace InstantEdit.Ui.Material;

/// <summary>
/// Pick mode: the toolbar's eyedropper waits for a click on the character, and the row the spot shows goes into the
/// row clipboard, as a row's Copy button puts it there. While waiting, ImGui takes the mouse over the game, so the
/// click doesn't reach it; Escape or a right click cancels.
/// </summary>
internal sealed partial class MaterialWindow
{
    private const string PickHint = "Click a spot on the character. Right-click or Esc cancels.";
    private static readonly string PickGlyph = FontAwesomeIcon.EyeDropper.ToIconString();
    private static readonly VirtualKey[] PickKeys = [VirtualKey.ESCAPE];

    private readonly LookPicker picker;
    private readonly UiNotifications notifications;
    private readonly Configuration config;
    private readonly ShortcutKeys keys;
    private readonly MaterialPickMode pick = new();
    private string lastPick = string.Empty;

    /// <summary>Puts a row and its dye row into the row clipboard, as copied on a character.shpk material.</summary>
    internal static void SetRowClipboard(DtColorRow row, DtDyeRow? dye) => rowClipboard = (row, dye, false);

    /// <summary>The toolbar's pick button: active while waiting, a click on it while waiting cancels.</summary>
    private void DrawPickButton(MaterialSession current)
    {
        if (pick.Waiting)
        {
            var min = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddRectFilled(min, min + new Vector2(ImGui.GetFrameHeight()), ImGui.GetColorU32(Theme.Selection), ImGui.GetStyle().FrameRounding);
        }
        var clicked = pick.Waiting
            ? Lu.GhostIconButton("##material-pick", FontAwesomeIcon.EyeDropper, null, !pick.Running)
            : Lu.IconButton("##material-pick", FontAwesomeIcon.EyeDropper, null, !pick.Running);
        Tip("Pick a row from the character");
        if (clicked)
            pick.Toggle(current);
    }

    /// <summary>The hint under the toolbar, and while waiting the mouse over the game: an eyedropper beside it, and its click picks.</summary>
    private void DrawPick(MaterialSession current)
    {
        pick.Follow(current);
        if (pick.Waiting)
        {
            Lu.Banner("##material-pick-hint", LinkUi.Severity.Info, PickHint);
            // Every frame, not only once over the game: it applies a frame late, so a quick move off the window and a
            // click would reach the game. ImGui windows still get their clicks (the pick button cancels as before).
            ImGui.SetNextFrameWantCaptureMouse(true);
            if (keys.Pressed(ImGuiKey.Escape, VirtualKey.ESCAPE))
                pick.Cancel(escape: true);
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                pick.Cancel(mouse: true);
            else if (MouseOnGame())
            {
                DrawPickCursor();
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    var viewport = ImGui.GetMainViewport();
                    pick.Start(picker.PickAsync(current.Source.ObjectIndex, ImGui.GetMousePos(), viewport.Pos, viewport.Size));
                }
            }
        }
        pick.Release(ImGui.IsAnyMouseDown(), ShortcutKeys.Down(VirtualKey.ESCAPE));
        // The click that ended the mode is let go over the game too.
        if (pick.HoldsMouse)
            ImGui.SetNextFrameWantCaptureMouse(true);
        // Escape cancels the pick; it must not also close the window or reach the game (its menu, closing its windows,
        // leaving GPose), also once the mode has ended on that press: the next game frame takes it from the game's keys.
        if (pick.HoldsEscape)
            keys.ClaimOnly(PickKeys);
        RespectCloseHotkey = !pick.HoldsEscape;
    }

    /// <summary>The mouse is over the game: no window or popup has it and no control is held.</summary>
    private static bool MouseOnGame()
        => !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsAnyItemActive()
           && !ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

    private static void DrawPickCursor()
    {
        var drawList = ImGui.GetForegroundDrawList(ImGui.GetMainViewport());
        using (LinkUi.Fonts.Icons())
        {
            // The glyph's tip is its lower left corner: it sits just above and right of the mouse.
            var size = ImGui.CalcTextSize(PickGlyph);
            var at = ImGui.GetMousePos() + new Vector2(Theme.Scaled(6), -size.Y - Theme.Scaled(2));
            drawList.AddText(at + new Vector2(1, 1), ImGui.GetColorU32(new Vector4(0, 0, 0, .8f)), PickGlyph);
            drawList.AddText(at, ImGui.GetColorU32(Theme.Text), PickGlyph);
        }
    }

    /// <summary>A finished pick: its row goes into the clipboard, and a toast (or, with toasts off, the message line) says so.</summary>
    private void PollPick()
    {
        if (pick.Poll() is not { } outcome)
            return;
        if (outcome.Error != null)
            log.Warning(outcome.Error, "The row pick failed.");
        if (outcome.Copied)
            SetRowClipboard(outcome.Result.Row, outcome.Result.Dye);
        lastPick = outcome.Text;
        if (config.ShowNotifications)
            notifications.ShowNotification(outcome.Text, outcome.Copied ? NotificationType.Success : NotificationType.Warning);
        else
            Say(outcome.Copied ? FeedbackSeverity.Success : FeedbackSeverity.Warning, outcome.Text);
    }

    /// <summary>Pick mode for the XIV Bridge test tool <c>material</c>.</summary>
    private JsonObject PickTestState() => new()
    {
        ["waiting"] = pick.Waiting,
        ["running"] = pick.Running,
        ["last"] = lastPick,
        // The hash tells one copied row from another within a session, so a test sees whether the clipboard changed.
        ["clipboard"] = rowClipboard is { } clip
            ? new JsonObject { ["legacy"] = clip.Legacy, ["dye"] = clip.Dye != null, ["hash"] = HashCode.Combine(clip.Row, clip.Dye) }
            : null,
    };
}
