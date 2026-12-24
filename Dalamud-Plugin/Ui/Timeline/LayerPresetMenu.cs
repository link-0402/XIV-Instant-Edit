using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Layer presets in the Timeline's menus: Save layers as preset, Load preset and Delete preset on the bone lane, Save layer as preset on
/// a layer. A menu item only asks; the name popup and the delete question open on the canvas (<see cref="DrawPopups"/>), as the layer's
/// menu is also drawn in the Edit menu.
/// </summary>
internal sealed class LayerPresetMenu(TimelineSession session)
{
    private const string SavePopup = "##layer-preset-save";
    private const string DeletePopup = "##layer-preset-delete";

    // What a menu asked for, opened on the canvas: the name popup, for one layer's key or all (null), and the preset to delete.
    private bool askSave;
    private string? saveLayer;
    private string? askDelete;
    private string? deleting;
    private string saveName = string.Empty;
    private string? saveError;

    private LayerPresetLibrary? Library => session.Animations?.LayerPresets;

    /// <summary>The bone lane's items: Save layers as preset, Load preset, Apply preset to a mod and Delete preset.</summary>
    public void DrawLaneItems(TimelineEditor current, bool readOnly)
    {
        if (Library is not { } library)
            return;
        if (ImGui.MenuItem("Save layers as preset", "", false, current.Document.Motion.Any(LayerShare.Shareable)))
            AskSave(null, string.Empty);
        TimelineUi.Tip("Save these bone layers to add to any animation.");
        DrawLoadMenu(current, library, readOnly);
        if (session.ApplyPresetToMod is { } apply)
        {
            if (ImGui.MenuItem("Apply preset to a mod"))
                apply();
            TimelineUi.Tip("Add a preset's layers to several animations of a mod at once.");
        }
        ImGui.Separator();
        DrawDeleteMenu(library);
    }

    /// <summary>A layer's item: Save layer as preset.</summary>
    public void DrawLayerItem(MotionLayer layer)
    {
        if (Library == null)
            return;
        var shareable = LayerShare.Shareable(layer);
        if (ImGui.MenuItem("Save layer as preset", "", false, shareable))
            AskSave(layer.Key, layer.Name);
        if (!shareable)
            TimelineUi.Tip("This layer stays with its clip.");
    }

    private void AskSave(string? key, string name)
    {
        askSave = true;
        saveLayer = key;
        saveName = name;
        saveError = null;
    }

    private static void DrawLoadMenu(TimelineEditor current, LayerPresetLibrary library, bool readOnly)
    {
        using var menu = ImRaii.Menu("Load preset", !readOnly);
        TimelineUi.Tip("Add a preset's layers, stretched to this animation.");
        if (!menu.Success)
            return;
        var presets = library.List;
        if (presets.Count == 0)
            ImGui.MenuItem("No presets saved", "", false, false);
        for (var i = 0; i < presets.Count; i++)
            if (ImGui.MenuItem($"{presets[i].Name}###load-{i}", LayerCount(presets[i].Layers)) && library.Get(presets[i].Name) is { } preset)
                current.LoadPreset(preset);
    }

    private void DrawDeleteMenu(LayerPresetLibrary library)
    {
        using var menu = ImRaii.Menu("Delete preset");
        if (!menu.Success)
            return;
        var presets = library.List;
        if (presets.Count == 0)
            ImGui.MenuItem("No presets saved", "", false, false);
        for (var i = 0; i < presets.Count; i++)
            if (ImGui.MenuItem($"{presets[i].Name}###delete-{i}"))
                askDelete = presets[i].Name;
    }

    private static string LayerCount(int layers) => layers == 1 ? "1 layer" : $"{layers} layers";

    /// <summary>Opens what a menu asked for and draws the name popup and the delete question; the canvas calls it each frame.</summary>
    public void DrawPopups(TimelineEditor current)
    {
        if (askSave)
        {
            askSave = false;
            ImGui.OpenPopup(SavePopup);
        }
        if (askDelete != null)
        {
            deleting = askDelete;
            askDelete = null;
            ImGui.OpenPopup(DeletePopup);
        }
        DrawSave(current);
        DrawDelete(current);
    }

    private void DrawSave(TimelineEditor current)
    {
        using var popup = ImRaii.Popup(SavePopup);
        if (!popup.Success || Library is not { } library)
            return;
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(Theme.Scaled(200));
        var entered = ImGui.InputTextWithHint("##layer-preset-name", "Name", ref saveName, LayerPresetLibrary.MaxName, ImGuiInputTextFlags.EnterReturnsTrue);
        var name = saveName.Trim();
        var exists = name.Length > 0 && library.Contains(name);
        // Enter never replaces a preset: that takes the Replace button.
        var go = entered && !exists;
        ImGui.SameLine(0, Theme.Gap);
        using (ImRaii.Disabled(name.Length == 0))
            go |= ImGui.Button(exists ? "Replace###layer-preset-go" : "Save###layer-preset-go");
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button("Cancel##layer-preset-cancel"))
            ImGui.CloseCurrentPopup();
        if (exists)
            Lu.HintWrapped("A preset with this name exists.");
        if (saveError != null)
            Lu.HintWrapped(saveError);
        if (!go || name.Length == 0)
            return;
        if (current.PresetOf(name, saveLayer) is not { } preset)
            saveError = current.LastError;
        else if (!library.Save(preset, true, out var error))
            saveError = error;
        else
            ImGui.CloseCurrentPopup();
    }

    private void DrawDelete(TimelineEditor current)
    {
        using var popup = ImRaii.Popup(DeletePopup);
        if (!popup.Success || deleting is not { } name)
            return;
        ImGui.TextUnformatted($"Delete {name}?");
        if (ImGui.Button("Yes##layer-preset-delete-yes"))
        {
            if (Library?.Delete(name) == false)
                current.Refuse("Could not delete the preset.");
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine(0, Theme.Gap);
        if (ImGui.Button("No##layer-preset-delete-no"))
            ImGui.CloseCurrentPopup();
    }
}
