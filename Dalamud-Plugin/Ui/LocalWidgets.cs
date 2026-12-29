using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Ui;

/// <summary>
/// The controls only Instant Edit draws, which LinkUi doesn't have: the file dialog and path pickers,
/// path text and texture previews.
/// </summary>
internal static partial class LocalWidgets
{
    /// <summary>
    /// The one file dialog every window opens through. Drawn once per frame by the
    /// plugin after its windows, so a dialog opened from either window shows exactly once.
    /// </summary>
    public static FileDialogManager Dialogs { get; } = new();

    // Dalamud's manager keeps the open dialog in this field and sets it back to null once it closes (its Draw calls Reset);
    // it has no public open state. Without the field (a later Dalamud) no dialog reads as open.
    private static readonly System.Reflection.FieldInfo? OpenDialog =
        typeof(FileDialogManager).GetField("dialog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    /// <summary>Whether a file dialog of <see cref="Dialogs"/> is open, in any window: what it picks arrives on a later frame.</summary>
    public static bool DialogOpen => OpenDialog?.GetValue(Dialogs) != null;

    /// <summary>
    /// A path text field with a browse button. Typed edits return true immediately;
    /// a path chosen in the dialog arrives later through <paramref name="onPicked"/>,
    /// because the dialog completes on a later frame.
    /// </summary>
    public static bool PathPicker(string id, ref string path, string hint, PathKind kind, string filter,
        Action<string> onPicked, string? help = null, float reserveRight = 0, FileDropRule? drop = null)
    {
        float buttonW = ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(-(buttonW + ImGui.GetStyle().ItemInnerSpacing.X + reserveRight));
        bool changed = ImGui.InputTextWithHint($"##{id}", hint, ref path, 1024);
        bool active = ImGui.IsItemActive();
        if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(path))
            ImGui.SetTooltip(help != null ? $"{path}\n\n{help}" : path);
        if (drop != null && FileDrop.Target(drop.Reject, out var dropped))
        {
            // A focused input writes its own buffer back next frame, which would wipe the dropped path.
            if (active) ImGuiP.ClearActiveID();
            drop.OnDrop(dropped);
        }

        ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
        if (Lu.IconButton($"{id}Browse", kind == PathKind.Folder ? FontAwesomeIcon.FolderOpen : FontAwesomeIcon.File,
                kind == PathKind.Folder ? "Browse for a folder" : "Browse for a file"))
        {
            var start = StartDirectory(path);
            if (kind == PathKind.Folder)
            {
                void Done(bool ok, string picked) { if (ok) onPicked(picked); }
                if (start != null) Dialogs.OpenFolderDialog("Select folder", Done, start, false);
                else               Dialogs.OpenFolderDialog("Select folder", Done);
            }
            else if (start != null)
            {
                // Only the multi-select overload takes a start folder; cap it at one pick.
                Dialogs.OpenFileDialog("Select file", filter, (ok, picked) =>
                {
                    if (ok && picked.Count > 0) onPicked(picked[0]);
                }, 1, start, false);
            }
            else
            {
                Dialogs.OpenFileDialog("Select file", filter, (ok, picked) => { if (ok) onPicked(picked); });
            }
        }

        return changed;
    }

    /// <summary>
    /// A button that opens a multi-file picker and hands the picked paths to
    /// <paramref name="onPicked"/> once the dialog completes (on a later frame).
    /// </summary>
    public static bool PickMultipleFiles(string id, string label, string filter, Action<List<string>> onPicked, string? startFrom = null)
    {
        const int maxSelection = 64;
        bool clicked = ImGui.Button($"{label}##{id}");
        if (clicked)
        {
            var start = (startFrom != null ? StartDirectory(startFrom) : null) ?? string.Empty;
            void Done(bool ok, List<string> picked) { if (ok && picked.Count > 0) onPicked(picked); }
            Dialogs.OpenFileDialog("Select files", filter, Done, maxSelection, start, false);
        }
        return clicked;
    }

    /// <summary>Opens the file dialog for one file, in the folder of <paramref name="startFrom"/>.</summary>
    public static void PickFile(string filter, Action<string> onPicked, string startFrom)
    {
        void Done(bool ok, List<string> picked) { if (ok && picked.Count > 0) onPicked(picked[0]); }
        Dialogs.OpenFileDialog("Select file", filter, Done, 1, StartDirectory(startFrom) ?? string.Empty, false);
    }

    private static string? StartDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            if (System.IO.Directory.Exists(path)) return path;
            var dir = System.IO.Path.GetDirectoryName(path);
            return dir != null && System.IO.Directory.Exists(dir) ? dir : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static Vector4 SeverityColor(Severity severity) => severity switch
    {
        Severity.Error   => Theme.Bad,
        Severity.Warning => Theme.Warn,
        _                => Theme.Muted,
    };

    /// <summary>A small rounded pill with text, laid out inline like any other item.</summary>
    public static void Pill(string text, Vector4 color)
    {
        var textSize = ImGui.CalcTextSize(text);
        var pad = new Vector2(Theme.S(6), Theme.S(1));
        var size = textSize + pad * 2;
        var pos = ImGui.GetCursorScreenPos();
        float yOffset = (ImGui.GetFrameHeight() - size.Y) * 0.5f;
        pos.Y += MathF.Max(0, yOffset);

        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(color with { W = 0.22f }), size.Y * 0.5f);
        draw.AddText(pos + pad, ImGui.GetColorU32(color), text);
        ImGui.Dummy(new Vector2(size.X, MathF.Max(size.Y, ImGui.GetFrameHeight())));
    }

    /// <summary>Issue-count pill: error count in red, else warning count in amber, else nothing.</summary>
    public static void IssueBadge(int errors, int warnings)
    {
        if (errors > 0)
            Pill(errors.ToString(), Theme.Bad);
        else if (warnings > 0)
            Pill(warnings.ToString(), Theme.Warn);
    }

    /// <summary> A path in the monospace font; hovering shows the full path and a click copies it. </summary>
    public static void PathText(string display, string fullPath)
    {
        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushFont(UiBuilder.MonoFont))
            ImGui.TextUnformatted(display);
        if (!ImGui.IsItemHovered())
            return;
        if (fullPath.Length == 0)
        {
            ImGui.SetTooltip("No resolved path");
            return;
        }
        ImGui.SetTooltip($"{fullPath}\nClick to copy");
        if (ImGui.IsItemClicked())
            ImGui.SetClipboardText(fullPath);
    }
}
