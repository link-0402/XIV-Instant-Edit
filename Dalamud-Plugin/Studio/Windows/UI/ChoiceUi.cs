using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>The item of an IMC group and the parts its options switch, in a group's inspector (the build window's and a mod window's).</summary>
internal sealed class ImcItemPanel(GameDataService gameData)
{
    private const string ItemBoxId = "Item##StudioImcItem";

    private readonly MetaEntryEditor _item = new(gameData);
    private bool _openItem;

    /// <param name="imc">The item as an IMC manipulation, null for a group that names none.</param>
    public void Draw(JObject? imc, bool allVariants, bool onlyAttributes, Action<JObject> setItem, Action<bool> setAllVariants, Action<bool> setOnlyAttributes)
    {
        Lu.SectionHeader("Item");
        if (imc == null)
            Lu.HintWrapped("This group names no item.");
        else
        {
            ImGui.TextUnformatted(MetaEntryForm.Title(imc));
            ImGui.TextColored(Theme.Muted, MetaEntryForm.Value(imc));
        }
        if (Lu.IconTextButton(FontAwesomeIcon.Pen, "Change item"))
        {
            _item.Start(imc ?? MetaEntryForm.New(MetaType.Imc), isNew: false);
            _openItem = true;
        }
        if (Lu.Checkbox("Every variant", ref allVariants))
            setAllVariants(allVariants);
        Lu.Tooltip("Changes every variant of the item, not only the one picked.");
        if (Lu.Checkbox("Parts only", ref onlyAttributes))
            setOnlyAttributes(onlyAttributes);
        Lu.Tooltip("Keeps each variant's own material and effects.");
        ImGui.Spacing();

        if (_openItem)
        {
            _openItem = false;
            ImGui.OpenPopup(ItemBoxId);
        }
        Lu.CenterNextPopup();
        if (!ImGui.BeginPopupModal(ItemBoxId, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        var key = Confirm.Keys(fieldFirst: true);
        _item.Draw();
        var problem = MetaEntryForm.Problem(_item.Json);
        if (problem != null)
            ImGui.TextColored(Theme.Warn, problem);
        ImGui.Spacing();
        if ((Lu.PrimaryButton("Save", enabled: problem == null, width: Theme.S(120)) || key == DialogKey.Confirm) && problem == null)
        {
            setItem(_item.Json);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(Theme.S(100), 0)) || key == DialogKey.Cancel)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>The ten parts an option can switch; one another option has is greyed.</summary>
    public static void Parts(int parts, int others, Action<int> set)
    {
        for (int part = 0; part < 10; part++)
        {
            if (part % 5 != 0)
                ImGui.SameLine();
            bool on = (parts >> part & 1) != 0, taken = (others >> part & 1) != 0;
            using (Lu.Disabled(taken))
                if (Lu.Checkbox($"{(char)('A' + part)}##part{part}", ref on))
                    set(parts ^ 1 << part);
            Lu.Tooltip(taken ? "Another option switches this part." : "Shows this part, or hides it when the item shows it already.");
        }
    }
}

/// <summary>The button that opens an option's description in a small box, saved when the box closes unless Escape closed it. One serves every row of a list.</summary>
internal sealed class DescriptionButton
{
    private const string BoxId = "##description";

    private object? _open;
    private string _text = string.Empty;

    /// <summary>Draws the button of the row <paramref name="key"/> is; true with the new text once its box closed on a change.</summary>
    public bool Draw(object key, string current, out string text)
    {
        text = current;
        if (Lu.GhostIconButton("description", FontAwesomeIcon.AlignLeft, current.Length > 0 ? $"Description\n{current}" : "Add a description"))
        {
            _open = key;
            _text = current;
            ImGui.OpenPopup(BoxId);
        }
        if (ImGui.BeginPopup(BoxId))
        {
            var pressed = Confirm.Keys(fieldFirst: true);
            ImGui.TextColored(Theme.Muted, "Shown in Penumbra when hovering over this option.");
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            ImGui.InputTextMultiline("##text", ref _text, 4096, new Vector2(Theme.S(320), ImGui.GetTextLineHeight() * 4 + ImGui.GetStyle().FramePadding.Y * 2));
            if (pressed != DialogKey.None)
                ImGui.CloseCurrentPopup();
            if (pressed == DialogKey.Cancel)
                _open = null;   // nothing is saved
            ImGui.EndPopup();
            return false;
        }
        if (!Equals(_open, key))
            return false;
        _open = null;
        text = _text;
        return text != current;
    }
}
