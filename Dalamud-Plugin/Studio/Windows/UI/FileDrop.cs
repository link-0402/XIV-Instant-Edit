using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.DragDrop;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>Files and folders being dragged, or just dropped.</summary>
internal sealed record DroppedPaths(IReadOnlyList<string> Files, IReadOnlyList<string> Folders)
{
    public static readonly DroppedPaths Empty = new(Array.Empty<string>(), Array.Empty<string>());

    public static DroppedPaths File(string path)   => new(new[] { path }, Array.Empty<string>());
    public static DroppedPaths Folder(string path) => new(Array.Empty<string>(), new[] { path });

    public bool IsEmpty => Files.Count == 0 && Folders.Count == 0;

    /// <summary>The files, then the folders.</summary>
    public IEnumerable<string> All => Files.Concat(Folders);

    /// <summary>
    /// Something dragged that isn't a file on disk, such as a texture from an On Screen row. Only the
    /// targets that know its type take it; to the others the drag carries no paths.
    /// </summary>
    public object? Origin { get; init; }

    public string Describe()
    {
        if (Files.Count == 1 && Folders.Count == 0) return Path.GetFileName(Files[0]);
        if (Folders.Count == 1 && Files.Count == 0) return $"{Path.GetFileName(Folders[0].TrimEnd('\\', '/'))}{Path.DirectorySeparatorChar}";
        var parts = new List<string>();
        if (Files.Count > 0)   parts.Add($"{Files.Count} file(s)");
        if (Folders.Count > 0) parts.Add($"{Folders.Count} folder(s)");
        return string.Join(", ", parts);
    }
}

/// <summary>What a held drop target (<see cref="FileDrop.HeldTarget"/>) did this frame.</summary>
internal enum HeldDrop
{
    None,
    /// <summary>The drag rested on the target long enough and was let go: the files are dropped.</summary>
    Dropped,
    /// <summary>The drag was let go before the target was ready; the files are dropped nowhere.</summary>
    TooSoon,
}

/// <summary>
/// Drag and drop of file paths onto inputs. Two kinds of source feed the same targets:
/// the Sims importer's result list (an ImGui drag inside the game, see <see cref="Source"/>),
/// and files or folders dragged in from Windows Explorer (through Dalamud's drag-drop service,
/// see <see cref="BeginExternalSource"/>).
///
/// A target sits on the input drawn just before it. While something it would accept hovers,
/// the input is outlined in the accent colour; while something it would refuse hovers, the
/// outline is red and a tooltip says why.
/// </summary>
internal static class FileDrop
{
    private const string InternalLabel = "IE_STUDIO_PATHS";
    private const string ExternalLabel = "IE_STUDIO_EXTERNAL";

    /// <summary>What the in-game drag carries. ImGui payloads are bytes; the paths stay here.</summary>
    private static DroppedPaths? _internal;

    private static IDragDropManager? _external;

    public static void Initialize(IDragDropManager manager) => _external = manager;

    /// <summary>
    /// Registers Explorer drags as an ImGui drag source for this frame. Called once per frame by
    /// each window that has drop targets, before drawing them.
    /// </summary>
    public static void BeginExternalSource()
    {
        if (_external is not { ServiceAvailable: true })
            return;
        _external.CreateImGuiSource(ExternalLabel, m => m.Files.Count > 0 || m.Directories.Count > 0, m =>
        {
            ImGui.TextUnformatted(new DroppedPaths(m.Files.ToList(), m.Directories.ToList()).Describe());
            return true;
        });
    }

    /// <summary>Makes the last drawn item draggable, carrying <paramref name="paths"/>; <paramref name="hint"/> says where it can go.</summary>
    public static void Source(DroppedPaths paths, string label, string hint = "Drop onto a texture, material or model node.")
    {
        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.None))
            return;

        _internal = paths;
        ImGui.SetDragDropPayload(InternalLabel, ReadOnlySpan<byte>.Empty, ImGuiCond.None);
        ImGui.TextUnformatted(label);
        ImGui.TextColored(Theme.Muted, hint);
        ImGui.EndDragDropSource();
    }

    /// <summary>
    /// What is being dragged right now, from either source, or null. For the external source this
    /// has to stay readable for a couple of frames past the drop itself: Dalamud flips
    /// <see cref="IDragDropManager.IsDragging"/> back to false the instant the drop lands, before
    /// <see cref="Target"/> gets a chance to call <see cref="IDragDropManager.CreateImGuiTarget"/> and
    /// consume it — checking <c>IsDragging</c> here as well as Dalamud already does internally would
    /// make every external drop silently vanish right when it lands.
    /// </summary>
    private static DroppedPaths? Dragging()
    {
        var payload = ImGui.GetDragDropPayload();
        if (payload.IsNull)
            return null;
        if (payload.IsDataType(InternalLabel))
            return _internal;
        if (payload.IsDataType(ExternalLabel) && _external != null)
            return new DroppedPaths(_external.Files.ToList(), _external.Directories.ToList());
        return null;
    }

    /// <summary>
    /// A drop target on the last drawn item. <paramref name="reject"/> returns why the paths
    /// cannot be used here, or null when they can. Returns true on the frame an accepted drop lands.
    /// None inside a <see cref="ReadOnlyUi"/> scope.
    /// </summary>
    public static bool Target(Func<DroppedPaths, string?> reject, out DroppedPaths dropped)
    {
        dropped = DroppedPaths.Empty;
        if (ReadOnlyUi.Active)
            return false;
        var hovering = Dragging();
        if (hovering == null)
            return false;

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        if (!ImGui.BeginDragDropTarget())
            return false;

        var reason = reject(hovering);
        ImGui.GetWindowDrawList().AddRect(min, max, ImGui.GetColorU32(reason == null ? Theme.Accent : Theme.Bad),
            ImGui.GetStyle().FrameRounding, ImDrawFlags.None, 2f);

        bool landed = false;
        bool external = ImGui.GetDragDropPayload().IsDataType(ExternalLabel);
        if (reason == null && !external
            && !ImGui.AcceptDragDropPayload(InternalLabel, ImGuiDragDropFlags.AcceptNoDrawDefaultRect).IsNull && _internal != null)
        {
            dropped = _internal;
            _internal = null;
            landed = true;
        }
        ImGui.EndDragDropTarget();

        // Dalamud's target opens its own BeginDragDropTarget on the last item, so it must run
        // outside ours (ImGui does not allow them to nest).
        if (reason == null && external && _external != null && _external.CreateImGuiTarget(ExternalLabel, out var files, out var dirs))
        {
            dropped = new DroppedPaths(files, dirs);
            landed = true;
        }

        // Last: a tooltip opens a window of its own, which would change what "the last item" is.
        if (reason != null)
            ImGui.SetTooltip(reason);
        return landed;
    }

    /// <summary>Whether files or folders are being dragged over the game right now.</summary>
    public static bool IsDragging => Dragging() != null;

    /// <summary>What is being dragged over the game right now, or null.</summary>
    public static DroppedPaths? Dragged => Dragging();

    /// <summary>The held target the drag rests on, the frame it was last seen there, and since when (ImGui time).</summary>
    private static uint _heldId;
    private static int _heldFrame = -2;
    private static double _heldSince;

    /// <summary>
    /// A drop target on the last drawn item that takes a drop only once the drag has rested on it for
    /// <paramref name="hold"/>, so files carried across it on the way to another target can't land
    /// there by accident. While it charges, a bar fills the item from the left; once it is ready, the
    /// whole item is lit and outlined in the accent colour. <paramref name="hint"/> is its tooltip,
    /// given whether it is ready. A refused drag is outlined red with why, as on <see cref="Target"/>.
    /// <paramref name="id"/> tells the target apart from the others while the drag moves.
    /// </summary>
    public static HeldDrop HeldTarget(string id, TimeSpan hold, Func<DroppedPaths, string?> reject, Func<DroppedPaths, bool, string> hint,
        out DroppedPaths dropped)
    {
        dropped = DroppedPaths.Empty;
        var hovering = Dragging();
        if (hovering == null)
            return HeldDrop.None;

        var key = ImGui.GetID(id);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        if (!ImGui.BeginDragDropTarget())
            return HeldDrop.None;

        // The hold starts over whenever the drag comes onto this target, from another one or from outside.
        var frame = ImGui.GetFrameCount();
        var now = ImGui.GetTime();
        if (key != _heldId || _heldFrame < frame - 1)
        {
            _heldId = key;
            _heldSince = now;
        }
        _heldFrame = frame;

        var reason = reject(hovering);
        var progress = reason == null ? Math.Clamp((float)((now - _heldSince) / hold.TotalSeconds), 0f, 1f) : 0f;
        var ready = reason == null && progress >= 1f;
        var draw = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        // Outlines sit just inside the item, which may be all the room its clip rectangle gives them.
        var inset = new Vector2(1f);
        if (reason != null)
        {
            draw.AddRect(min + inset, max - inset, ImGui.GetColorU32(Theme.Bad), rounding, ImDrawFlags.None, 2f);
        }
        else if (ready)
        {
            draw.AddRectFilled(min, max, ImGui.GetColorU32(Theme.Accent with { W = 0.22f }), rounding);
            draw.AddRect(min + inset, max - inset, ImGui.GetColorU32(Theme.Accent), rounding, ImDrawFlags.None, 2f);
        }
        else
        {
            draw.AddRectFilled(min, new Vector2(min.X + (max.X - min.X) * progress, max.Y), ImGui.GetColorU32(Theme.Accent with { W = 0.22f }), rounding);
            draw.AddRect(min + inset, max - inset, ImGui.GetColorU32(Theme.Accent with { W = 0.45f }), rounding, ImDrawFlags.None, 1f);
        }

        // A drop is taken in any case, so one let go too soon is used up rather than left to another target.
        bool landed = false;
        bool external = ImGui.GetDragDropPayload().IsDataType(ExternalLabel);
        if (reason == null && !external
            && !ImGui.AcceptDragDropPayload(InternalLabel, ImGuiDragDropFlags.AcceptNoDrawDefaultRect).IsNull && _internal != null)
        {
            dropped = _internal;
            _internal = null;
            landed = true;
        }
        ImGui.EndDragDropTarget();

        // Dalamud's target (outside ours, see Target) previews with ImGui's own rectangle, which would
        // look ready while the hold still charges; this target draws its own instead.
        if (reason == null && external && _external != null)
        {
            ImGui.PushStyleColor(ImGuiCol.DragDropTarget, Vector4.Zero);
            if (_external.CreateImGuiTarget(ExternalLabel, out var files, out var dirs))
            {
                dropped = new DroppedPaths(files, dirs);
                landed = true;
            }
            ImGui.PopStyleColor();
        }

        ImGui.SetTooltip(reason ?? hint(hovering, ready));
        if (!landed)
            return HeldDrop.None;
        _heldFrame = -2;
        if (ready)
            return HeldDrop.Dropped;
        dropped = DroppedPaths.Empty;
        return HeldDrop.TooSoon;
    }

    // ── Acceptance rules shared by the inputs ─────────────────────────────────

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".dds", ".tga", ".tex" };

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    public static bool IsModel(string path) => Path.GetExtension(path).Equals(".mdl", StringComparison.OrdinalIgnoreCase);

    /// <summary>Why paths cannot fill a texture slot: one image, or one folder of images.</summary>
    public static string? RejectForTexture(DroppedPaths p)
    {
        if (p.Files.Count == 1 && p.Folders.Count == 0)
            return IsImage(p.Files[0]) ? null : $"{Path.GetFileName(p.Files[0])} is not a png, jpeg, tga, dds or .tex image.";
        if (p.Folders.Count == 1 && p.Files.Count == 0)
            return SafeFiles(p.Folders[0]).Any(IsImage) ? null : "No images in that folder.";
        return "Drop one image, or one folder of images for variants.";
    }

    /// <summary>
    /// Why paths cannot fill a texture slot that can take variants: one image is its file, and
    /// several images, folders of images, or both are its variants.
    /// </summary>
    public static string? RejectForTextureSlot(DroppedPaths p)
    {
        if (p.Files.FirstOrDefault(f => !IsImage(f)) is { } foreign)
            return $"{Path.GetFileName(foreign)} is not a png, jpeg, tga, dds or .tex image.";
        if (p.Files.Count == 0 && !p.Folders.Any(f => SafeFiles(f).Any(IsImage)))
            return p.Folders.Count == 1 ? "No images in that folder." : "No images in those folders.";
        return null;
    }

    /// <summary>Why paths cannot replace the file at <paramref name="gamePath"/>: one file of a type that can stand in for it.</summary>
    public static string? RejectForResource(DroppedPaths p, string gamePath)
    {
        if (p.Files.Count != 1 || p.Folders.Count != 0)
            return "Drop one file.";
        var file = p.Files[0];
        if (Models.Resources.ResourceKinds.Accepts(gamePath, file))
            return null;
        var accepted = Models.Resources.ResourceKinds.AcceptedSources(gamePath);
        return accepted.Count == 0
            ? "This file cannot be replaced from here."
            : $"{Path.GetFileName(file)} cannot replace a {Path.GetExtension(gamePath)} file — drop a {string.Join(" / ", accepted)} file.";
    }

    /// <summary>Why paths cannot be added to a mod: files, or folders for the files in them (looked into once dropped).</summary>
    public static string? RejectForAdding(DroppedPaths p)
        => p.IsEmpty ? "Drop files to add them to the mod." : null;

    /// <summary>Why paths cannot replace a material: one .mtrl file.</summary>
    public static string? RejectForMaterial(DroppedPaths p)
        => p.Files.Count != 1 || p.Folders.Count != 0 ? "Drop one .mtrl file."
            : MaterialFile.IsMaterial(p.Files[0]) ? null : $"{Path.GetFileName(p.Files[0])} is not a .mtrl material.";

    /// <summary>Why paths cannot be added as materials: .mtrl files, one or several.</summary>
    public static string? RejectForNewMaterials(DroppedPaths p)
        => p.Files.Count == 0 || p.Folders.Count != 0 ? "Drop .mtrl files."
            : p.Files.FirstOrDefault(f => !MaterialFile.IsMaterial(f)) is { } foreign ? $"{Path.GetFileName(foreign)} is not a .mtrl material." : null;

    /// <summary>Why paths cannot fill a race model: .mdl files, or folders holding them.</summary>
    public static string? RejectForModel(DroppedPaths p)
    {
        var models = ModelFiles(p);
        if (models.Count > 0)
            return null;

        var foreign = p.Files.FirstOrDefault(f => !IsModel(f));
        if (foreign != null)
        {
            var ext = Path.GetExtension(foreign).ToLowerInvariant();
            return ext is ".glb" or ".gltf" or ".fbx" or ".obj"
                ? $"{Path.GetFileName(foreign)} is a {ext} mesh. Convert it to .mdl first, for example with Blender and Meddle or TexTools."
                : $"{Path.GetFileName(foreign)} is not a .mdl model.";
        }
        return p.Folders.Count > 0 ? "No .mdl files in that folder." : "Drop a .mdl file.";
    }

    /// <summary>Every .mdl among the dropped files, plus those directly inside dropped folders, in name order.</summary>
    public static List<string> ModelFiles(DroppedPaths p)
        => p.Files.Where(IsModel)
            .Concat(p.Folders.SelectMany(SafeFiles).Where(IsModel).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            .ToList();

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder).ToList(); }
        catch (Exception) { return Array.Empty<string>(); }
    }
}
