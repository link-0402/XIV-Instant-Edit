using System;
using Dalamud.Bindings.ImGui;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>The settings of an option group and its options that the build window's and a mod window's inspectors share.</summary>
internal static class GroupSettings
{
    public const string DefaultHelp        = "On when the mod is first enabled.";
    public const string GroupPriorityHelp  = "When two groups change the same file, the higher number wins.";
    public const string OptionPriorityHelp = "When two options change the same file, the higher number wins.";
    public const string PageHelp           = "The page Penumbra lists this group on.";

    // The number being typed or stepped, and the field it is in: saved when the field is left.
    private static uint _field;
    private static int _typed;

    /// <summary>A whole number, saved when the field is left: true then, with what it holds now, when it changed.</summary>
    public static bool Number(string id, int value, out int typed, int min = int.MinValue)
    {
        uint field = ImGui.GetID(id);
        int shown = _field == field ? _typed : value;
        ImGui.SetNextItemWidth(Theme.S(120));
        if (ImGui.InputInt(id, ref shown, 1))
        {
            _field = field;
            _typed = shown;
        }
        typed = Math.Max(min, _typed);
        if (_field != field || ImGui.IsItemActive())
            return false;
        _field = 0;
        return typed != value;
    }

    /// <summary>Whether an option is on by default: a round button where one option is picked, a tick box where any number is. True when clicked.</summary>
    public static bool DefaultPick(string id, bool multi, bool on)
        => multi ? Lu.Checkbox(id, ref on) : ImGui.RadioButton(id, on);
}
