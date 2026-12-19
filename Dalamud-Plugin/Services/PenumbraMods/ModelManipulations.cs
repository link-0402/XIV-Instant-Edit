using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using InstantEdit.Studio.Models;
using static InstantEdit.Services.PenumbraMods.ModJson;

namespace InstantEdit.Services.PenumbraMods;

/// <summary>
/// Which of a mod's meta manipulations are about one model: its own EQP, EQDP, IMC, EST and attribute
/// entries, for every race and gender. Numbers are read as JSON numbers or digit strings and names in any
/// case, as Penumbra reads them; an entry missing a field it needs is about no model.
/// </summary>
internal static class ModelManipulations
{
    internal static bool TargetsModel(JsonObject manipulation, ModelPathInfo model)
    {
        if (manipulation["Manipulation"] is not JsonObject body)
            return false;
        return JsonString(manipulation["Type"])?.ToLowerInvariant() switch
        {
            "eqp" => model.Kind is GameModelKind.Equipment && IsGearEntry(body, "Slot", model),
            "eqdp" => model.IsGear && IsGearEntry(body, "Slot", model),
            "imc" => TargetsImc(body, model),
            "est" => TargetsEst(body, model),
            "atr" => TargetsAtr(body, model),
            _ => false,
        };
    }

    private static bool IsGearEntry(JsonObject body, string slotField, ModelPathInfo model)
        => model.Slot is { } slot && Is(body["SetId"], model.PrimaryId) &&
           Named(body[slotField], SlotInfo.LabelMap[slot]);

    private static bool TargetsImc(JsonObject body, ModelPathInfo model)
    {
        var objectType = model.Kind switch
        {
            GameModelKind.Equipment => "Equipment",
            GameModelKind.Accessory => "Accessory",
            GameModelKind.Weapon => "Weapon",
            GameModelKind.Monster => "Monster",
            GameModelKind.Demihuman => "DemiHuman",
            _ => null,
        };
        if (objectType is null || !Named(body["ObjectType"], objectType) || !Is(body["PrimaryId"], model.PrimaryId))
            return false;
        return model.Kind switch
        {
            GameModelKind.Equipment or GameModelKind.Accessory => Named(body["EquipSlot"], SlotInfo.LabelMap[model.Slot!.Value]),
            GameModelKind.Demihuman => Is(body["SecondaryId"], model.SecondaryId) &&
                                       Named(body["EquipSlot"], SlotInfo.LabelMap[model.Slot!.Value]),
            _ => Is(body["SecondaryId"], model.SecondaryId),
        };
    }

    // EST entries exist for hair, faces, tops (Body) and hats (Head) only.
    private static bool TargetsEst(JsonObject body, ModelPathInfo model)
    {
        var slot = model.Kind switch
        {
            GameModelKind.Hair => "Hair",
            GameModelKind.Face => "Face",
            GameModelKind.Equipment when model.Slot == EquipSlot.Body => "Body",
            GameModelKind.Equipment when model.Slot == EquipSlot.Head => "Head",
            _ => null,
        };
        return slot is not null && Named(body["Slot"], slot) && Is(body["SetId"], model.PrimaryId);
    }

    // Attributes on Penumbra's HumanSlot of the model with its id; one without a slot or id is about the
    // whole character. Hair and face exports before 2.0.0 wrote the Unknown slot (see AttributeGroupService).
    private static bool TargetsAtr(JsonObject body, ModelPathInfo model)
    {
        var slot = model.Kind switch
        {
            GameModelKind.Equipment or GameModelKind.Accessory => SlotInfo.LabelMap[model.Slot!.Value],
            GameModelKind.Hair => "Hair",
            GameModelKind.Face => "Face",
            GameModelKind.Ear => "Ear",
            _ => null,
        };
        if (slot is null || !Is(body["Id"], model.PrimaryId))
            return false;
        return Named(body["Slot"], slot) ||
               (model.Kind is GameModelKind.Hair or GameModelKind.Face && Named(body["Slot"], "Unknown"));
    }

    private static bool Named(JsonNode? node, string name)
        => string.Equals(JsonString(node), name, StringComparison.OrdinalIgnoreCase);

    private static bool Is(JsonNode? node, int expected)
        => TryNumber(node, out var value) && value == expected;

    /// <summary>A whole JSON number or a string of digits.</summary>
    private static bool TryNumber(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue json)
            return false;
        return json.GetValueKind() switch
        {
            JsonValueKind.Number => long.TryParse(json.ToJsonString(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out value),
            JsonValueKind.String => JsonString(json) is { Length: > 0 and <= 10 } digits && digits.All(char.IsAsciiDigit) &&
                                    long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }
}
