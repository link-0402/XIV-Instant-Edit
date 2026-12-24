using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// The fields of one metadata entry (see <see cref="MetaEntryForm"/>), with an item picker and the game's own value: for
/// the metadata box of an option and the item of an IMC group.
/// </summary>
internal sealed class MetaEntryEditor(GameDataService gameData)
{
    private const int MostItems = 50;

    private bool _valueTouched;
    private string? _gameFor;
    private JToken? _gameValue;
    private float _fieldsHeight;
    private string _itemSearch = string.Empty;

    private bool _changed;

    /// <summary>The entry being edited: the editor's own copy.</summary>
    public JObject Json { get; private set; } = new();

    /// <summary>Starts on a new entry, which follows the game's value until its own is changed, or on a copy of one there is.</summary>
    public void Start(JObject entry, bool isNew)
    {
        Json = (JObject)entry.DeepClone();
        _valueTouched = !isNew;
        _gameFor = null;
        _itemSearch = string.Empty;
    }

    /// <summary>Draws the fields; true when one was changed.</summary>
    public bool Draw()
    {
        _changed = false;
        // As tall as its fields were last frame, up to most of the screen: gloves and tops have many flags.
        float height = Math.Clamp(_fieldsHeight, Theme.S(60), ImGui.GetMainViewport().Size.Y * 0.6f);
        if (ImGui.BeginChild("##fields", new Vector2(Theme.S(520), height)))
        {
            DrawItemPicker();
            foreach (var field in MetaEntryForm.Fields(Json))
                DrawField(field);
            DrawGameValue();
            _fieldsHeight = ImGui.GetCursorPosY() + ImGui.GetStyle().WindowPadding.Y;
        }
        ImGui.EndChild();
        return _changed;
    }

    private void DrawField(MetaField field)
    {
        var value = MetaEntryForm.Get(Json, field);
        var id = $"##{field.Path}";
        bool isValue = field.Path.StartsWith("Entry", StringComparison.Ordinal);
        Lu.Label(field.Label, field.Help);
        if (field.Kind == MetaFieldKind.Flags)
        {
            DrawFlags(field);
            return;
        }

        string? typed = null;
        ImGui.SetNextItemWidth(Theme.S(320));
        switch (field.Kind)
        {
            case MetaFieldKind.Choice:
                if (ImGui.BeginCombo(id, field.Choices.FirstOrDefault(c => c.Value == value)?.Label ?? value))
                {
                    foreach (var choice in field.Choices)
                        if (ImGui.Selectable(choice.Label, choice.Value == value))
                            typed = choice.Value;
                    ImGui.EndCombo();
                }
                if (LinkUi.ComboWheel.Scroll(field.Choices.Select(c => c.Value).ToList(), value, out var turned))
                    typed = turned;
                break;
            case MetaFieldKind.Tick:
                bool on = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                if (Lu.Checkbox(id, ref on))
                    typed = on.ToString();
                break;
            case MetaFieldKind.Whole:
                int whole = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
                if (ImGui.InputInt(id, ref whole))
                    typed = whole.ToString(CultureInfo.InvariantCulture);
                break;
            case MetaFieldKind.Decimal:
                double real = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double was) ? was : 0;
                if (ImGui.InputDouble(id, ref real, 0.01, 0.1, "%.4f"))
                    typed = real.ToString("R", CultureInfo.InvariantCulture);
                break;
            default:
                if (ImGui.InputText(id, ref value, (int)field.Max + 1))
                    typed = value;
                break;
        }
        if (typed == null)
            return;
        MetaEntryForm.Set(Json, field, typed);
        _valueTouched |= isValue;
        if (typed != value && MetaEntryForm.ValueGoesWith(Json, field))
            _valueTouched = false;   // DrawGameValue fills in the game's for the new one, as for a new entry
        _changed = true;
    }

    private void DrawFlags(MetaField field)
    {
        ulong bits = MetaEntryForm.Bits(Json, field);
        ImGui.BeginGroup();
        // Two columns: some slots have over twenty.
        float column = Theme.S(190);
        for (int i = 0; i < field.Flags.Count; i++)
        {
            var flag = field.Flags[i];
            if (i % 2 == 1)
                ImGui.SameLine(column);
            bool on = (bits & flag.Bit) != 0;
            if (Lu.Checkbox($"{flag.Label}##{field.Path}{i}", ref on))
            {
                MetaEntryForm.SetBits(Json, field, on ? bits | flag.Bit : bits & ~flag.Bit);
                _valueTouched = _changed = true;
            }
            Lu.Tooltip(flag.Help);
        }
        ImGui.EndGroup();
    }

    /// <summary>Picks the gear an entry is about by name, which fills in its number.</summary>
    private void DrawItemPicker()
    {
        if (MetaEntryForm.ItemSlot(Json) is not { } slot || !gameData.IsItemCacheReady)
            return;
        var items = gameData.GetAllItemsForSlot(slot);
        int set = MetaEntryForm.ItemSet(Json);
        var current = items.Find(i => i.ModelId == set);
        Lu.Label("Item", "Fills in the set number.");
        ImGui.SetNextItemWidth(Theme.S(320));
        if (ImGui.BeginCombo("##item", current?.Name ?? "Pick an item", ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##itemsearch", "Search by name", ref _itemSearch, 128);
            var found = items.Where(i => i.Name.Contains(_itemSearch.Trim(), StringComparison.OrdinalIgnoreCase)).Take(MostItems + 1).ToList();
            foreach (var item in found.Take(MostItems))
            {
                if (ImGui.Selectable($"{item.Name}##{item.RowId}", item == current))
                    Pick(item);
                Lu.Tooltip(item.ModelIdDisplay);
            }
            if (found.Count > MostItems)
                Lu.Hint("Search to find more.");
            else if (found.Count == 0)
                Lu.Hint("No matches.");
            ImGui.EndCombo();
        }
        if (LinkUi.ComboWheel.Steps() is not 0 and var steps && items.Count > 0)
            Pick(LinkUi.ComboWheel.Pick(items, i => i == current, steps));

        void Pick(GameDataService.GameItem item)
        {
            MetaEntryForm.SetItem(Json, item.ModelId, item.Variant);
            _changed = true;
        }
    }

    /// <summary>
    /// A new entry holds the game's own value until its value is changed, so what isn't touched stays as in the game; the button puts it back.
    /// </summary>
    private void DrawGameValue()
    {
        var about = PenumbraModMeta.IdentityOf(Json);
        if (_gameFor != about)
        {
            _gameFor   = about;
            _gameValue = GameMetaValues.Of(gameData, Json);
            // Without one it starts plain, not on the value of what was picked before.
            if (!_valueTouched && (_gameValue ?? MetaEntryForm.ValueOf(MetaEntryForm.New(MetaEntryForm.TypeOf(Json)))) is { } start)
                MetaEntryForm.SetValue(Json, start.DeepClone());
        }
        if (_gameValue is not { } value)
            return;
        bool same = JToken.DeepEquals(MetaEntryForm.ValueOf(Json), value);
        Lu.Label(string.Empty);
        if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Use the game's value", enabled: !same))
        {
            MetaEntryForm.SetValue(Json, value);
            _valueTouched = false;
            _changed = true;
        }
    }
}
