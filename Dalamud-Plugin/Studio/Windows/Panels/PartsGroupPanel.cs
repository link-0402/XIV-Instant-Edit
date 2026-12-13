using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// What a window does with the Parts group panel's edits. <see cref="SetAdded"/> ticks or unticks Add this group;
/// <see cref="SetName"/> and <see cref="SetPartName"/> are false when another group or part has the name, and
/// <see cref="Refused"/> then says so; <see cref="MoveToDefault"/> puts the items holding the group back into the default
/// files (none where a window can't). <see cref="InMod"/>: the mod has the group (a mod window), so one that can't be made
/// is still there, as it was last written, and can be removed.
/// </summary>
internal sealed record PartsGroupEdits(Action<bool> SetAdded, Func<string, bool> SetName, Func<char, string, bool> SetPartName,
    Action<char, bool> SetPartOn, Action<string> Refused, Action? MoveToDefault, bool InMod = false);

/// <summary>
/// A Parts group (see <see cref="PartsGroupView"/>) in the centre and the inspector, for the build window and the mod
/// windows: whether it goes into the mod, its name, and its parts' names and whether each starts on.
/// </summary>
internal static class PartsGroupPanel
{
    // The name box being typed in (its ImGui id, which tells two windows' panels of one group apart) and what it holds: a name
    // is taken when the box is left, not per keystroke.
    private static uint? _editing;
    private static string _typed = string.Empty;

    // The group whose name box takes the keyboard the next time its panel is drawn (a Rename asked for elsewhere).
    private static Guid? _focusName;

    /// <summary>The next draw of the group's panel puts the keyboard in its name box.</summary>
    public static void FocusName(string groupId) => _focusName = Guid.TryParse(groupId, out var id) ? id : null;

    /// <summary>The build window's edits: on every item of the modpack of the model, against its groups' names, then marked dirty.</summary>
    public static PartsGroupEdits DraftEdits(PortSession session, PartsGroupView view)
    {
        var items = session.PartsItems(view);
        return new PartsGroupEdits(
            added =>
            {
                PartsGroupViews.SetLeftOut(items, view, !added);
                session.MarkDirty();
            },
            name => Marked(session, PartsGroupViews.SetName(items, view, name, session.Groups.Select(g => g.Name), session.PartsGroups())),
            (letter, name) => Marked(session, PartsGroupViews.SetPartName(items, view, letter, name)),
            (letter, on) =>
            {
                PartsGroupViews.SetPartOn(items, view, letter, on);
                session.MarkDirty();
            },
            text => session.Notify(text, Severity.Warning),
            () => session.MoveToDefault(view));
    }

    private static bool Marked(PortSession session, bool done)
    {
        if (done)
            session.MarkDirty();
        return done;
    }

    /// <param name="inMod">The mod has the group (see <see cref="PartsGroupEdits.InMod"/>).</param>
    public static void DrawCanvas(PartsGroupView view, bool inMod = false)
    {
        using (LinkUi.Fonts.Heading())
            ImGui.TextUnformatted(view.Name);
        ImGui.TextColored(Theme.Muted, $"pick any · {view.Parts.Count} part(s)");
        ImGui.Spacing();
        if (view.LeftOut)
            Lu.Hint("Left out of the mod");
        else if (view.Problem != PartsProblem.None)
            ImGui.TextColored(Theme.Warn, inMod ? "Not updated in the mod" : "Not added to the mod");
        else
            Lu.Hint($"{view.Parts.Count} part option(s), no files");
    }

    /// <param name="selectedPart">The part picked on the left, highlighted; -1 for none.</param>
    public static void DrawInspector(PartsGroupView view, int selectedPart, PartsGroupEdits edits)
    {
        ImGui.PushID(view.Id.ToString());
        Lu.SectionHeader(view.Name);
        Wrapped($"Shows or hides tagged parts of {view.ItemName}.", Theme.Muted);

        bool refused = !view.LeftOut && view.Problem != PartsProblem.None;
        if (refused)
        {
            // In the mod, the group stays as it was last written: a save can't update it.
            var verb = edits.InMod ? "Not updated" : "Not added";
            ImGui.Spacing();
            Wrapped(view.Problem switch
            {
                PartsProblem.InOption       => $"{verb}: the item is in an option.",
                PartsProblem.VariantsDiffer => $"{verb}: its variants differ in decals, effects or sounds.",
                _                           => $"{verb}: the game has no IMC file for this item.",
            }, Theme.Warn);
            if (view.Problem == PartsProblem.InOption && edits.MoveToDefault is { } move
                && Lu.IconTextButton(FontAwesomeIcon.CheckCircle, "Move item to Default files"))
                move();
        }
        if (!refused || edits.InMod)
        {
            bool add = !view.LeftOut;
            if (ImGui.Checkbox("Add this group to the mod##partsadd", ref add))
                edits.SetAdded(add);
        }

        ImGui.Spacing();
        using (Lu.Disabled(refused || view.LeftOut))
        {
            var key = ImGui.GetID("##partsname");
            string name = Typed(key, view.Name);
            if (_focusName == view.Id)
            {
                _focusName = null;
                if (!refused && !view.LeftOut)
                    ImGui.SetKeyboardFocusHere();   // the box: its label takes no focus
            }
            Lu.LabeledInput("Name", "##partsname", ref name, 128);
            if (Left(key, name, view.Name) is { } typed && !edits.SetName(typed))
                edits.Refused("Another group has this name.");

            ImGui.Spacing();
            Lu.SectionHeader("Parts");
            DrawParts(view, selectedPart, edits);
        }

        ImGui.Spacing();
        Wrapped("From the part tags on the model. On: shown until the player unticks it.", Theme.Muted);
        ImGui.PopID();
    }

    private static void DrawParts(PartsGroupView view, int selectedPart, PartsGroupEdits edits)
    {
        if (!ImGui.BeginTable("##parts", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
            return;
        ImGui.TableSetupColumn("Tag",  ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("On",   ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();

        for (int i = 0; i < view.Parts.Count; i++)
        {
            var part = view.Parts[i];
            ImGui.TableNextRow();
            if (i == selectedPart)
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(Theme.TileSelected));
            ImGui.PushID((int)part.Letter);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, part.Tag);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            var key = ImGui.GetID("##partname");
            string name = Typed(key, part.Name);
            ImGui.InputText("##partname", ref name, 128);
            if (Left(key, name, part.Name) is { } typed && !edits.SetPartName(part.Letter, typed))
                edits.Refused("Another part has this name.");

            ImGui.TableNextColumn();
            bool on = part.On;
            if (ImGui.Checkbox("##parton", ref on))
                edits.SetPartOn(part.Letter, on);
            Lu.Tooltip("On by default");

            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    /// <summary>What a name box shows: what is typed in it while it is being typed in, else <paramref name="current"/>.</summary>
    private static string Typed(uint key, string current) => _editing == key ? _typed : current;

    /// <summary>
    /// After a name box: keeps what is typed while it is active, and once it is left after an edit gives the name to
    /// take; null while typing, when nothing was typed, or for the name it already has.
    /// </summary>
    private static string? Left(uint key, string text, string current)
    {
        if (ImGui.IsItemActive())
        {
            _editing = key;
            _typed = text;
            return null;
        }
        if (_editing != key)
            return null;
        _editing = null;
        // Left this frame: what the box holds now, which is the name before when Escape took the typing back.
        var typed = text.Trim();
        return ImGui.IsItemDeactivatedAfterEdit() && typed.Length > 0 && typed != current ? typed : null;
    }

    /// <summary>A wrapped line in <paramref name="colour"/>.</summary>
    private static void Wrapped(string text, System.Numerics.Vector4 colour)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, colour);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }
}
