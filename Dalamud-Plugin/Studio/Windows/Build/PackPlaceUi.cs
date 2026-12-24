using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>The pickers Build mode uses to say where something goes in the mod: a place, or the group a slot of variants fills.</summary>
internal static class PackPlaceUi
{
    /// <summary>
    /// A combo of every place a file can go — the default files, then each group's options — and,
    /// when <paramref name="inherited"/> is given, going with what it belongs to (null). A place
    /// <paramref name="whyNot"/> refuses is greyed, with the reason as its tooltip. Returns the new
    /// choice when one was made.
    /// </summary>
    public static bool Combo(string id, PortSession session, string? place, string? inherited, out string? picked, float width = -1,
        Func<string?, string?>? whyNot = null)
    {
        picked = place;
        bool changed = false;
        var preview = place == null && inherited != null ? inherited : session.Label(place);
        ImGui.SetNextItemWidth(width);
        if (!ImGui.BeginCombo(id, preview, ImGuiComboFlags.HeightLarge))
        {
            if (LinkUi.ComboWheel.Steps() is not (var steps and not 0))
                return false;
            // As listed: going with what it belongs to (null), the default files, then every group's options.
            List<string?> places = inherited != null ? [null] : [];
            places.Add(PackPlace.Default);
            foreach (var group in session.Groups)
                foreach (var option in group.Options)
                    places.Add(PackPlace.Of(group.Id, option.Id));
            places.RemoveAll(p => p != place && whyNot?.Invoke(p) != null);
            picked = LinkUi.ComboWheel.Pick(places, place, steps);
            return picked != place;
        }

        if (inherited != null && Entry(inherited, null, place == null))
        {
            picked = null;
            changed = true;
        }
        if (Entry("Default files", PackPlace.Default, place == string.Empty))
        {
            picked = PackPlace.Default;
            changed = true;
        }
        foreach (var group in session.Groups)
        {
            if (group.Options.Count == 0)
                continue;
            ImGui.TextColored(Theme.Muted, group.Name);
            foreach (var option in group.Options)
            {
                var value = PackPlace.Of(group.Id, option.Id);
                if (Entry($"    {option.Name}##{value}", value, place == value))
                {
                    picked = value;
                    changed = true;
                }
            }
        }
        if (session.Groups.Count == 0)
            ImGui.TextColored(Theme.Faint, "No option groups yet. Create one in the left pane (By option).");
        ImGui.EndCombo();
        return changed;

        // One place to pick, greyed with its reason when it is refused.
        bool Entry(string label, string? value, bool selected)
        {
            var why = selected ? null : whyNot?.Invoke(value);
            bool clicked;
            using (Lu.Disabled(why != null))
                clicked = ImGui.Selectable(label, selected);
            if (why != null)
                Lu.Tooltip(why);
            return clicked && why == null;
        }
    }

    /// <summary>
    /// The "Goes into" entry of an item's menu: a submenu of every place, the one it is in ticked, one <paramref name="whyNot"/> refuses
    /// greyed with the reason. Returns the place picked, or null. <paramref name="newGroup"/> opens the box that makes a group.
    /// </summary>
    public static string? Menu(PortSession session, string? place, Func<string, string?> whyNot, Action newGroup)
    {
        if (!ImGui.BeginMenu("Goes into"))
            return null;
        var picked = Places(session, place, whyNot);
        ImGui.Separator();
        if (ImGui.MenuItem("New group"))
            newGroup();
        ImGui.EndMenu();
        return picked;
    }

    /// <summary>The entries of an open menu or popup for every place, as <see cref="Menu"/> lists them.</summary>
    public static string? Places(PortSession session, string? place, Func<string, string?> whyNot)
    {
        string? picked = null;
        Entry("Default files", PackPlace.Default);
        foreach (var group in session.Groups.Where(g => g.Options.Count > 0))
        {
            if (!ImGui.BeginMenu($"{group.Name}##{group.Id}"))
                continue;
            foreach (var option in group.Options)
                Entry($"{option.Name}##{option.Id}", PackPlace.Of(group.Id, option.Id));
            ImGui.EndMenu();
        }
        return picked;

        void Entry(string label, string value)
        {
            var why = place == value ? null : whyNot(value);
            if (ImGui.MenuItem(label, string.Empty, place == value, why == null) && place != value)
                picked = value;
            if (why != null)
                Lu.Tooltip(why);
        }
    }

    /// <summary>A labelled place picker on one line of an inspector. <paramref name="whyNot"/>: see <see cref="Combo"/>.</summary>
    public static void Row(PortSession session, string id, string? place, string? inherited, Action<string?> set, string help,
        Func<string?, string?>? whyNot = null)
    {
        Lu.Label("Goes into", help);
        if (Combo(id, session, place, inherited, out var picked, whyNot: whyNot))
            set(picked);
    }

    /// <summary>The group a slot of variants fills: one of the pack's groups, or one of its own (made for it).</summary>
    public static void VariantGroupRow(PortSession session, string id, PackGroup? current, Action<Guid?> set)
    {
        Lu.Label("Option group", "Each variant file becomes an option named after it. Multiple slots can share a group.");
        ImGui.SetNextItemWidth(-1);
        // The pick is applied after the combo: setting it can make groups (session.Groups changes),
        // which must not happen while that list is being drawn.
        bool picked = false;
        Guid? pick = null;
        if (ImGui.BeginCombo(id, current != null ? $"{current.Name}  ({current.Options.Count} options)" : "Its own group"))
        {
            if (ImGui.Selectable("Its own group (created automatically)", false))
                (picked, pick) = (true, null);
            foreach (var group in session.Groups.Where(g => !g.HasChoices))   // its combinations aren't named after files
                if (ImGui.Selectable($"{group.Name}  ({group.Options.Count} options)##{group.Id}", group == current))
                    (picked, pick) = (true, group.Id);
            ImGui.EndCombo();
        }
        else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
        {
            // "A group of its own" (null), then the pack's groups.
            Guid?[] groups = [null, .. session.Groups.Where(g => !g.HasChoices).Select(group => (Guid?)group.Id)];
            pick = LinkUi.ComboWheel.Pick(groups, current?.Id, steps);
            picked = pick != current?.Id;
        }
        if (picked)
            set(pick);
        if (current != null)
        {
            Lu.Label(string.Empty);
            if (ImGui.SmallButton($"Open {current.Name}##{id}open"))
                session.Focus(Target.ForPackGroup(current.Id));
            Lu.Tooltip("Rename the group and its options, change how they are picked, or reorder them.");
        }
    }

    /// <summary>A badge for a tile placed somewhere other than what it belongs to (or anywhere but the default files, for an item).</summary>
    public static Badge? PlaceBadge(PortSession session, string place, string parentPlace)
        => place == parentPlace ? null : new Badge(session.Find(place)?.Option.Name ?? "default files", Theme.Accent, $"Goes into {session.Label(place)}.");

    public static List<Badge> With(this List<Badge> badges, Badge? badge)
    {
        if (badge is { } b)
            badges.Add(b);
        return badges;
    }
}
