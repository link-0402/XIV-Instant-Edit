using Dalamud.Bindings.ImGui;
using InstantEdit.Services.History;

namespace InstantEdit.Ui;

/// <summary>Draws the question an undo flow is waiting on as a modal: its title, the question, one muted line, and the answer buttons. Draws only for the flow's owner.</summary>
internal static class HistoryPrompt
{
    /// <summary>Draw every frame, from the window that owns the undo button; <paramref name="id"/> keeps its popup apart from another window's.</summary>
    public static void Draw(HistoryUndoFlow flow, string id)
    {
        // Only the window that started the undo draws its question, and saying so each frame keeps the question alive.
        if (!flow.Observe(id))
            return;
        var asking = flow.Asking;
        if (asking == HistoryAsk.None)
            return;
        var name = $"{flow.Title}###history-undo-{id}";
        if (!ImGui.IsPopupOpen(name))
            ImGui.OpenPopup(name);
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(360, 0), Theme.Scaled(560, 400));
        if (!ImGui.BeginPopupModal(name, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            ImGui.PushTextWrapPos(Theme.Scaled(520));
            ImGui.TextWrapped(flow.Question);
            ImGui.TextDisabled(asking == HistoryAsk.Chain ? "Undoes the newest first." : "A copy of the current file will be kept.");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            var yes = ImGui.Button(asking == HistoryAsk.Chain ? "Undo both" : "Overwrite");
            ImGui.SameLine();
            var no = ImGui.Button("Cancel");
            if (yes || no)
            {
                flow.Answer(yes);
                // A yes to the chain can lead to the changed-file question: the modal stays for it.
                if (flow.Asking == HistoryAsk.None)
                    ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            ImGui.EndPopup();
        }
    }
}
