using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>The build window's Modpacks menu: saves the modpack under a name, and opens or deletes a saved one.</summary>
internal sealed class SavedPacksMenu(PortSession session, SavedPacks saved)
{
    private const string MenuId   = "##StudioSavedPacks";
    private const string SaveId   = "Save modpack##StudioSavePack";
    private const string OpenId   = "Open modpack?##StudioOpenPack";
    private const string DeleteId = "Delete modpack?##StudioDeletePack";

    private List<SavedPack> _packs = [];
    private int _unreadable;
    private string? _popup;
    private string _name = string.Empty;
    private SavedPack? _picked;

    /// <summary>Opens the menu, with the saved modpacks read again.</summary>
    public void Open()
    {
        try
        {
            _packs = saved.List(out _unreadable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _packs = [];
            session.Notify($"Could not read the saved modpacks: {e.Message}", Severity.Error);
        }
        _popup = MenuId;
    }

    public void DrawPopups()
    {
        if (_popup != null)
        {
            ImGui.OpenPopup(_popup);
            _popup = null;
        }
        DrawMenu();
        DrawSave();
        Confirm.Modal(OpenId, () =>
        {
            ImGui.TextUnformatted($"Open {_picked?.Name} in place of this modpack?");
            ImGui.TextColored(Theme.Muted, "This modpack isn't saved. Undo brings it back.");
        }, "Open", () => session.Open(_picked!));
        Confirm.Modal(DeleteId, () =>
        {
            ImGui.TextUnformatted($"Delete the saved modpack {_picked?.Name}?");
            ImGui.TextColored(Theme.Muted, "Its files and any built mod stay.");
        }, "Delete", () => Try(() => saved.Delete(_picked!.Name), "delete"), danger: true);
    }

    private void DrawMenu()
    {
        if (!ImGui.BeginPopup(MenuId))
            return;
        if (ImGui.MenuItem("Save this modpack", string.Empty, false, !session.IsBlank))
        {
            _name = string.IsNullOrWhiteSpace(session.ModName) ? session.DefaultModName() : session.ModName.Trim();
            _popup = SaveId;
        }
        ImGui.Separator();
        ImGui.TextColored(Theme.Muted, _packs.Count > 0 ? "Open" : "No saved modpacks yet.");
        float width = Theme.S(300);
        if (_packs.Count > 0 && ImGui.BeginChild("##packs", new Vector2(width + ImGui.GetFrameHeight() * 2, Math.Min(_packs.Count, 12) * ImGui.GetFrameHeightWithSpacing())))
        {
            foreach (var pack in _packs)
            {
                ImGui.PushID(pack.Name);
                if (ImGui.Selectable($"{ResourceStyle.Fit(pack.Name, width)}##open", false, ImGuiSelectableFlags.None, new Vector2(width, ImGui.GetFrameHeight())))
                {
                    _picked = pack;
                    if (session.IsUnsaved(_packs))
                        _popup = OpenId;
                    else
                        session.Open(pack);
                    ImGui.CloseCurrentPopup();
                }
                Lu.Tooltip($"{pack.Name}\n{pack.Items} item(s), saved {pack.Saved.ToLocalTime():g}");
                ImGui.SameLine();
                if (Lu.GhostIconButton("delete", FontAwesomeIcon.Trash, "Delete"))
                {
                    _picked = pack;
                    _popup = DeleteId;
                    ImGui.CloseCurrentPopup();
                }
                ImGui.PopID();
            }
        }
        if (_packs.Count > 0)
            ImGui.EndChild();
        if (_unreadable > 0)
            ImGui.TextColored(Theme.Warn, $"{_unreadable} saved modpack(s) could not be read.");
        ImGui.EndPopup();
    }

    private void DrawSave()
    {
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(SaveId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys();
        Lu.Label("Name");
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(Theme.S(280));
        ImGui.InputText("##name", ref _name, 100);
        bool named = _name.Trim().Length > 0;
        ImGui.TextColored(named && saved.Has(_name) ? Theme.Warn : Theme.Muted,
            named && saved.Has(_name) ? "Replaces the one saved under this name." : "Keeps the set-up. Your files stay where they are.");
        ImGui.Spacing();
        if ((Lu.PrimaryButton("Save", enabled: named, width: Theme.S(120)) || key == DialogKey.Confirm) && named)
        {
            if (Try(() => saved.Save(session.SaveAs(_name)), "save"))
                session.Notify($"Saved {_name.Trim()}.", Severity.Info);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private bool Try(Action change, string verb)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            session.Notify($"Could not {verb} the modpack: {e.Message}", Severity.Error);
            return false;
        }
    }
}
