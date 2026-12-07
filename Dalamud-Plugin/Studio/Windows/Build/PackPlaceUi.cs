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
    /// when <paramref name="inherited"/> is given, going with what it belongs to (null). Returns the
    /// new choice when one was made.
    /// </summary>
    public static bool Combo(string id, PortSession session, string? place, string? inherited, out string? picked, float width = -1)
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
            picked = LinkUi.ComboWheel.Pick(places, place, steps);
            return picked != place;
        }

        if (inherited != null && ImGui.Selectable(inherited, place == null))
        {
            picked = null;
            changed = true;
        }
        if (ImGui.Selectable("Default files", place == string.Empty))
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
                if (ImGui.Selectable($"    {option.Name}##{value}", place == value))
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
    }

    /// <summary>A labelled place picker on one line of an inspector.</summary>
    public static void Row(PortSession session, string id, string? place, string? inherited, Action<string?> set, string help)
    {
        Lu.Label("Goes into", help);
        if (Combo(id, session, place, inherited, out var picked))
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
            foreach (var group in session.Groups)
                if (ImGui.Selectable($"{group.Name}  ({group.Options.Count} options)##{group.Id}", group == current))
                    (picked, pick) = (true, group.Id);
            ImGui.EndCombo();
        }
        else if (LinkUi.ComboWheel.Steps() is var steps and not 0)
        {
            // "A group of its own" (null), then the pack's groups.
            Guid?[] groups = [null, .. session.Groups.Select(group => (Guid?)group.Id)];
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
