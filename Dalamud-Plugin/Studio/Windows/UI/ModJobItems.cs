using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>What can be done to a whole mod, in a mod window, the library's menus and a build's report (see <see cref="Services.Project.ModJobs"/>).</summary>
internal static class ModJobItems
{
    /// <summary>The menu entries: Enabled, Duplicate, Export and Delete. True when Delete was picked: the caller opens <see cref="DeletePopup"/>.</summary>
    public static bool Draw(StudioHost host, string folder, string name, bool enabled)
    {
        var whyTurn = host.Jobs.WhyNotTurn(folder);
        if (ImGui.MenuItem("Enabled", string.Empty, enabled, whyTurn == null))
            host.Jobs.SetOn(folder, !enabled);
        Lu.Tooltip(whyTurn ?? EnabledHelp(host));

        var whyCopy = host.Jobs.WhyNotDuplicate(folder);
        if (ImGui.MenuItem("Duplicate mod", string.Empty, false, whyCopy == null))
            host.Jobs.Duplicate(folder);
        Lu.Tooltip(whyCopy ?? "Copies the mod to \"Name (copy)\", adds it to Penumbra and opens the copy.");

        var whyExport = host.Jobs.WhyNotRead(folder);
        if (ImGui.MenuItem("Export as .pmp", string.Empty, false, whyExport == null))
            host.Jobs.AskExport(folder, name);
        Lu.Tooltip(whyExport ?? "Saves the mod as one file to share.");

        var whyDelete = host.Jobs.WhyNotDelete(folder);
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
        bool delete = ImGui.MenuItem("Delete mod", string.Empty, false, whyDelete == null);
        ImGui.PopStyleColor();
        Lu.Tooltip(whyDelete ?? "Moves the mod to the Recycle Bin.");
        return delete;
    }

    /// <summary>The question before a mod is deleted, drawn every frame at the window root and opened with <paramref name="id"/>.</summary>
    public static void DeletePopup(StudioHost host, string id, string folder, string name)
        => Confirm.Modal(id, () =>
        {
            ImGui.TextUnformatted($"Delete {name}?");
            Lu.HintWrapped("Its folder goes to the Recycle Bin. Penumbra forgets the mod and its settings in every collection.");
        }, "Delete", () => host.Jobs.Delete(folder), danger: true);

    /// <summary>Beside the line of a running copy or export: stops it. Nothing while there is none to stop.</summary>
    public static void CancelButton(StudioHost host)
    {
        if (!host.Jobs.CanCancel)
            return;
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Times, "Cancel", "Stop the copy or export."))
            host.Jobs.Cancel();
    }

    /// <summary>A checkbox that turns the mod on or off, as Penumbra's own does.</summary>
    public static void EnabledBox(StudioHost host, string folder, bool enabled)
    {
        var why = host.Jobs.WhyNotTurn(folder);
        using (Lu.Disabled(why != null))
            if (Lu.Checkbox("Enabled", ref enabled))
                host.Jobs.SetOn(folder, enabled);
        Lu.Tooltip(why ?? EnabledHelp(host));
    }

    private static string EnabledHelp(StudioHost host) => $"Turns the mod on in {host.Library.PlayerCollection()?.Name}, your character's collection.";
}
