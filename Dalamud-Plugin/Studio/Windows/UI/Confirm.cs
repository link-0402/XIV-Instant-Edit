using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>What the keyboard asks of an open dialog this frame.</summary>
internal enum DialogKey
{
    None,
    /// <summary>Escape: the same as its Cancel.</summary>
    Cancel,
    /// <summary>Enter: the same as its main button. A dialog that removes something takes no notice of it.</summary>
    Confirm,
}

/// <summary>A yes/no modal: drawn every frame at the window root, opened elsewhere with <c>ImGui.OpenPopup(id)</c>.</summary>
internal static class Confirm
{
    // The last frame a dropdown or menu of a dialog was open.
    private static int _nestedFrame = -2;

    /// <summary>The last frame a dialog read its keys: the window under it leaves Escape alone then.</summary>
    public static int KeysFrame { get; private set; } = -2;

    /// <summary>
    /// The key pressed for the dialog being drawn; call it each frame right after its popup began. Escape that closes a
    /// dropdown closes only that: ImGui may shut it before this frame's drawing, so one open the frame before counts too.
    /// With <paramref name="fieldFirst"/> (a dialog with many fields) a key pressed in a field only leaves the field.
    /// </summary>
    public static DialogKey Keys(bool fieldFirst = false)
    {
        int frame = KeysFrame = ImGui.GetFrameCount();
        if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
            _nestedFrame = frame;
        if (_nestedFrame >= frame - 1 || ImGui.IsWindowAppearing() || !ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows)
            || fieldFirst && ImGui.IsAnyItemActive())
            return DialogKey.None;
        // Not ShortcutKeys: a key it was asked about once is taken from the game whenever a window has the keyboard, and
        // Dalamud reads Escape there to close the window.
        return ImGui.IsKeyPressed(ImGuiKey.Escape, false) ? DialogKey.Cancel
             : ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false) ? DialogKey.Confirm
             : DialogKey.None;
    }

    /// <summary>
    /// Draws the modal while it is open: <paramref name="body"/>, then the confirm button and Cancel. Escape cancels, and
    /// Enter confirms unless it is a <paramref name="danger"/>.
    /// </summary>
    public static void Modal(string id, Action body, string confirmLabel, Action onConfirm, bool danger = false)
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(id, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        var key = Keys();
        body();
        ImGui.Spacing();
        if (danger)
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        bool confirmed = ImGui.Button(confirmLabel, new Vector2(Theme.S(110), 0)) || key == DialogKey.Confirm && !danger;
        if (danger)
            ImGui.PopStyleColor();
        if (confirmed)
        {
            onConfirm();
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(110), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }
}
