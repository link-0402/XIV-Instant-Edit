using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Services.Animations;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The loader's animation list inside an open combo popup, to pick an animation without playing it: a search over every
/// animation, a group, and the rows. Faces, movement and expressions are left out (<see cref="CopyMotionViews.Offered"/>).
/// The game's list is read once, on a task.
/// </summary>
internal sealed class AnimationPicker(TimelineSession session)
{
    private Task<ImmutableArray<AnimationLibraryItem>>? reading;
    private ImmutableArray<AnimationLibraryItem> library = [];
    private AnimationLibraryGroup[] groups = [];
    private string? error;
    private string search = string.Empty;
    private AnimationLibraryGroup group = AnimationLibraryGroup.Idles;
    private (ImmutableArray<AnimationLibraryItem> Library, AnimationLibraryGroup Group, string Search, AnimationLibraryItem[] Rows)? rows;

    /// <summary>Draws the picker in the open popup; the animation clicked this frame, else null.</summary>
    public AnimationLibraryItem? Draw()
    {
        if (reading == null && library.IsEmpty && error == null)
            reading = Task.Run(() => AnimationLibrary.Read(session.Data));
        if (reading is { IsCompleted: true } task)
        {
            reading = null;
            if (task.IsCompletedSuccessfully)
            {
                library = [.. task.Result.Where(CopyMotionViews.Offered)];
                groups = [.. Enum.GetValues<AnimationLibraryGroup>().Where(g => library.Any(item => item.Group == g))];
                if (groups.Length > 0 && !groups.Contains(group))
                    group = groups[0];
            }
            else
                error = TimelineSession.ErrorText(task.Exception);
        }
        if (reading != null)
        {
            Lu.Spinner();
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Muted, "Loading game animations");
            return null;
        }
        if (error != null)
        {
            Lu.HintWrapped("Could not load the animation list: " + error);
            return null;
        }

        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##copy-search", "Search all animations", ref search, 128);
        var text = search.Trim();
        ImGui.SetNextItemWidth(-1);
        using (ImRaii.Disabled(text.Length > 0))
        {
            using (var combo = ImRaii.Combo("##copy-group", AnimationLibrary.GroupName(group), ImGuiComboFlags.HeightLarge))
            {
                if (combo.Success)
                {
                    foreach (var each in groups)
                        if (ImGui.Selectable(AnimationLibrary.GroupName(each), each == group))
                            group = each;
                }
                else if (LinkUi.ComboWheel.Scroll(groups, group, out var picked))
                    group = picked;
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && text.Length > 0)
                ImGui.SetTooltip("Search includes all groups.");
        }

        var shown = Rows(text);
        using var list = ImRaii.Child("##copy-list", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 14), true);
        if (!list.Success)
            return null;
        if (shown.Length == 0)
        {
            ImGui.TextDisabled(text.Length > 0 ? "No matching animations." : "No animations.");
            return null;
        }
        AnimationLibraryItem? chosen = null;
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(shown.Length, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    var item = shown[index];
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(item.Name))
                        chosen = item;
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip($"{AnimationLibrary.GroupName(item.Group)} · {item.Key}");
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
        if (chosen != null)
            ImGui.CloseCurrentPopup();
        return chosen;
    }

    private AnimationLibraryItem[] Rows(string text)
    {
        if (rows is { } cached && cached.Library == library && cached.Group == group && cached.Search == text)
            return cached.Rows;
        AnimationLibraryItem[] found = text.Length > 0
            ? [.. library.Where(item => AnimationLibrary.Matches(item, text))]
            : [.. library.Where(item => item.Group == group)];
        rows = (library, group, text, found);
        return found;
    }
}
