using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Ui.Main;

/// <summary>
/// What every resource table of the main window shares: the rows' colours, glyphs and source badges,
/// their action buttons and ⋯ menu, which hand a row to Blender, a texture session, Substance Painter
/// or the Send animation dialog. Used by On Screen, Game Files and the Animations tab.
/// </summary>
internal sealed class ResourceRows
{
    // No RowBg: rows are told apart by their kind and texture-role tints instead of stripes.
    public const ImGuiTableFlags ResourceTableFlags = ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuter |
                                                      ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Hideable;
    public const string RowMenuPopup = "##row-menu";

    private readonly ModelSender _models;
    private readonly PainterPanel _painter;
    private readonly TextureSessionsTab _textureTab;
    private readonly AnimationSendDialog _animationSend;
    private readonly ModBrowserTab _modBrowser;
    private readonly PenumbraIpc _penumbra;
    private readonly IPluginLog _log;
    private readonly StatusFeed _feed;

    public ResourceRows(ModelSender models, PainterPanel painter, TextureSessionsTab textureTab, AnimationSendDialog animationSend,
        ModBrowserTab modBrowser, PenumbraIpc penumbra, IPluginLog log, StatusFeed feed)
    {
        _models = models;
        _painter = painter;
        _textureTab = textureTab;
        _animationSend = animationSend;
        _modBrowser = modBrowser;
        _penumbra = penumbra;
        _log = log;
        _feed = feed;
    }

    private Action<ResourceView, ActorView>? _editMaterial;
    private Func<ResourceView, string?>? _materialBlock;

    /// <summary> The Material window's open and its reasons not to; material rows offer it once attached. </summary>
    public void AttachMaterials(Action<ResourceView, ActorView> edit, Func<ResourceView, string?> block)
    {
        _editMaterial = edit;
        _materialBlock = block;
    }

    private bool IsMaterialRow(ResourceView node) => _editMaterial is not null && (node.Kinds & ResourceKinds.Material) != 0;

    private Action<ResourceView, ActorView>? _editItemEffects;

    /// <summary> The Item effects window's open; gear model rows of a character offer it once attached. </summary>
    public void AttachItemEffects(Action<ResourceView, ActorView> edit) => _editItemEffects = edit;

    private Action<ResourceView, ActorView>? _editModelParts;

    /// <summary> The Model parts window's open; model rows of a character offer it once attached. </summary>
    public void AttachModelParts(Action<ResourceView, ActorView> edit) => _editModelParts = edit;

    private bool IsItemEffectRow(ActorView actor, ResourceView node)
        => _editItemEffects is not null && actor.Entity is not null && node.IsModel &&
           Services.ItemEffects.ItemEffectTarget.FromModel(node.GamePath) is not null;

    /// <summary> One tree column: an arrow or slot icon and the gap after it. </summary>
    public static float TreeStep => ImGui.GetFrameHeight() + Theme.Gap;

    private static FontAwesomeIcon KindGlyph(ResourceKinds kinds)
    {
        if ((kinds & ResourceKinds.Model) != 0) return FontAwesomeIcon.Cube;
        if ((kinds & ResourceKinds.Texture) != 0) return FontAwesomeIcon.Image;
        if ((kinds & ResourceKinds.Material) != 0) return FontAwesomeIcon.Palette;
        if ((kinds & ResourceKinds.Animation) != 0) return FontAwesomeIcon.Running;
        return FontAwesomeIcon.File;
    }

    /// <summary>
    /// The colour that marks a row: models and materials by kind, textures by role, with the
    /// same precedence as <see cref="KindGlyph"/>; null for other resources.
    /// </summary>
    private static Vector4? RowColour(ResourceView node)
    {
        if ((node.Kinds & ResourceKinds.Model) != 0) return Theme.ModelKind;
        if ((node.Kinds & ResourceKinds.Texture) != 0) return Theme.TextureRoleColour(node.TextureRole);
        if ((node.Kinds & ResourceKinds.Material) != 0) return Theme.MaterialKind;
        if ((node.Kinds & ResourceKinds.Animation) != 0) return Theme.AnimationKind;
        return null;
    }

    /// <summary> What the row's colour stands for, shown when hovering its glyph. </summary>
    private static string RowColourLabel(ResourceView node)
    {
        if ((node.Kinds & ResourceKinds.Model) != 0) return "Model";
        if ((node.Kinds & ResourceKinds.Texture) != 0) return TextureRoleClassifier.Label(node.TextureRole) + " texture";
        if ((node.Kinds & ResourceKinds.Material) != 0) return "Material";
        if ((node.Kinds & ResourceKinds.Animation) != 0) return "Animation";
        if (ResourceViews.IsGroup(node)) return "Skin and body materials, listed once";
        return ResourceViews.KindLabel(node.Type);
    }

    /// <summary> Washes the current table row in its colour; rows of other resources stay plain. </summary>
    public static void TintRow(ResourceView node)
    {
        if (RowColour(node) is { } colour)
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(Theme.WithAlpha(colour, Theme.KindTintAlpha)));
    }

    /// <summary> The row's kind glyph in its colour, with a tooltip naming the kind or texture role. </summary>
    public static void DrawRowGlyph(ResourceView node)
    {
        Lu.Icon(ResourceViews.IsGroup(node) ? FontAwesomeIcon.Child : KindGlyph(node.Kinds), RowColour(node) ?? Theme.Muted);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(RowColourLabel(node));
    }

    /// <summary> A header row's background: an actor's line, or the character above the animation list. </summary>
    public static void DrawOpaqueRow()
    {
        var p = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddRectFilled(p, p + new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight()), ImGui.GetColorU32(Theme.RowAlt), Theme.Scaled(2));
    }

    /// <summary>
    /// Room for the widest row's buttons: a model's edit, its paint roller when Painter is on, and ⋯
    /// (see <see cref="DrawRowActions"/>). Icon buttons are as wide as their glyph plus frame padding.
    /// </summary>
    public float ActionsColumnWidth()
    {
        var padding = ImGui.GetStyle().FramePadding.X * 2;
        using var font = LinkUi.Fonts.Icons();
        float Button(FontAwesomeIcon icon) => ImGui.CalcTextSize(icon.ToIconString()).X + padding;
        var width = Button(FontAwesomeIcon.Pen) + Theme.Scaled(2) + Button(FontAwesomeIcon.EllipsisH);
        if (_editItemEffects is not null)
            width += Button(FontAwesomeIcon.Magic) + Theme.Scaled(2);
        if (_painter.Enabled)
            width += Button(FontAwesomeIcon.PaintRoller) + Theme.Scaled(2);
        return MathF.Max(width, Theme.Scaled(58));
    }

    /// <summary>
    /// The row's source as a pill in the row's own colour, so the column matches the row. The
    /// text tone tells the sources apart: a mod is bright, game data muted, an unattributed file dim.
    /// </summary>
    public static void DrawSourceBadge(ResourceView node)
    {
        var colour = RowColour(node) ?? Theme.Muted;
        if (node.SourceModName.Length > 0)
        {
            Lu.Badge(node.SourceModName, colour);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(node.OptionMapping.Length > 0
                    ? $"Mod: {node.SourceModName}\nFolder: {node.SourceModDirectory}\nOption: {node.OptionMapping}"
                    : $"Mod: {node.SourceModName}\nFolder: {node.SourceModDirectory}");
        }
        else if (node.SourceState == ResourceSourceState.GameData)
        {
            Lu.Badge("Game data", colour);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Loaded from the game's own files (no mod replaces it).");
        }
        else
        {
            Lu.Badge(UiText.Safe(node.SourceLabel, "Unavailable"), colour);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("No mod owns this file, so it can't be edited here.");
        }
    }

    /// <summary> The model, texture and material rows the tours that edit point at, as On Screen picked them this frame. </summary>
    internal (ResourceView? Model, ResourceView? Texture, ResourceView? Material) TourRows { get; set; }

    /// <summary>
    /// How well a row of <paramref name="kind"/> suits a tour that edits it, lower first: it opens as its button does, and a texture
    /// that is the base colour comes before the others. Below 0 when it doesn't open.
    /// </summary>
    internal int TourRank(ResourceView node, ResourceKinds kind) => kind switch
    {
        ResourceKinds.Model => node.IsModel && ResourceViews.IsSafeModel(node) ? 0 : -1,
        ResourceKinds.Texture => !TextureSessionsTab.IsTextureRow(node) || !TextureSessionsTab.TextureEditAvailable(node) ? -1
            : node.TextureRole == TextureRole.Base ? 0 : 1,
        ResourceKinds.Material => IsMaterialRow(node) && _materialBlock!(node) is null ? 0 : -1,
        _ => -1,
    };

    public void DrawRowActions(ActorView actor, ResourceView node)
    {
        if (node.IsModel && ResourceViews.IsSafeModel(node))
        {
            if (Lu.IconButton("##edit-model", FontAwesomeIcon.Pen, "Edit this model in Blender"))
                _models.TryEditNode(node, actor);
            if (TourTargets.Active && ReferenceEquals(node, TourRows.Model))
                TourTargets.Mark(TourTargetIds.OnScreenRowPencilPick);
            ImGui.SameLine(0, Theme.Scaled(2));
            if (_painter.CanPaint(actor, node))
            {
                if (Lu.IconButton("##paint-model", FontAwesomeIcon.PaintRoller, "Paint this model's textures in Substance Painter",
                        !_painter.Busy.IsBusy))
                    _painter.StartPainter(actor, node);
                ImGui.SameLine(0, Theme.Scaled(2));
            }
            if (IsItemEffectRow(actor, node))
            {
                if (Lu.IconButton("##item-effect", FontAwesomeIcon.Magic, "Edit this item's effect and sound"))
                    _editItemEffects!(node, actor);
                ImGui.SameLine(0, Theme.Scaled(2));
            }
        }
        else if (TextureSessionsTab.IsTextureRow(node))
        {
            var available = TextureSessionsTab.TextureEditAvailable(node);
            if (Lu.IconButton("##edit-texture", FontAwesomeIcon.PaintBrush,
                    available
                        ? "Edit in your image editor as a 32-bit TGA. Everything sharing this texture changes too.\nOr drop an image on this row to replace it."
                        : TextureSessionsTab.TextureEditBlock(node) is { Length: > 0 } blocked ? blocked
                        : "This texture doesn't come from a writable mod.",
                    available && !_textureTab.Busy.IsBusy))
                _textureTab.StartTextureEdit(node, actor);
            ImGui.SameLine(0, Theme.Scaled(2));
        }
        else if (ResourceViews.IsAnimation(node))
        {
            var blocked = _animationSend.AnimationSendBlock(node);
            if (Lu.IconButton("##send-animation", FontAwesomeIcon.Pen, blocked ?? "Send this animation to Blender", blocked is null))
                _animationSend.OpenAnimationSend(node);
            ImGui.SameLine(0, Theme.Scaled(2));
        }
        else if (IsMaterialRow(node))
        {
            var blocked = _materialBlock!(node);
            if (Lu.IconButton("##edit-material", FontAwesomeIcon.Palette, blocked ?? "Edit this material", blocked is null))
                _editMaterial!(node, actor);
            // The material tour points only at a palette that opens (TourRank).
            if (TourTargets.Active && ReferenceEquals(node, TourRows.Material))
                TourTargets.Mark(TourTargetIds.OnScreenRowPalettePick);
            ImGui.SameLine(0, Theme.Scaled(2));
        }

        if (Lu.GhostIconButton("##more", FontAwesomeIcon.EllipsisH, "More actions"))
            ImGui.OpenPopup(RowMenuPopup);
    }

    // The frame the menu of a character's texture row last drew, and of the texture row the tours picked, for the tours.
    private int _textureMenuFrame = int.MinValue / 2;
    private int _pickedTextureMenuFrame = int.MinValue / 2;

    /// <summary> The menu of a character's texture row is open (drawn this frame or the last). </summary>
    public bool TextureMenuOpen => ImGui.GetFrameCount() - _textureMenuFrame <= 1;

    /// <summary> The menu of the texture row the tours picked is open (drawn this frame or the last). </summary>
    public bool PickedTextureMenuOpen => ImGui.GetFrameCount() - _pickedTextureMenuFrame <= 1;

    /// <summary>
    /// The row's context menu; opened by right-click on the name or the ⋯ button.
    /// <paramref name="extraItems"/> adds a view's own items after the edit actions; <paramref name="animationOwner"/> is the
    /// window whose dialog "Send animation to Blender" opens in.
    /// </summary>
    public void DrawRowMenu(ActorView actor, ResourceView node, Action? extraItems = null, string animationOwner = AnimationSendDialog.MainOwner)
    {
        using var popup = ImRaii.Popup(RowMenuPopup);
        if (!popup.Success)
            return;

        var safeModel = node.IsModel && ResourceViews.IsSafeModel(node);
        var texture = TextureSessionsTab.IsTextureRow(node);
        if (texture && actor.Entity is not null)
            _textureMenuFrame = ImGui.GetFrameCount();
        if (texture && ReferenceEquals(node, TourRows.Texture))
            _pickedTextureMenuFrame = ImGui.GetFrameCount();
        if (safeModel && ImGui.MenuItem("Edit model in Blender"))
            _models.TryEditNode(node, actor);
        if (safeModel && _editModelParts is not null && actor.Entity is not null && ImGui.MenuItem("Edit model parts"))
            _editModelParts(node, actor);
        if (IsItemEffectRow(actor, node) && ImGui.MenuItem("Edit item effect"))
            _editItemEffects!(node, actor);
        if (_painter.CanPaint(actor, node))
        {
            using var disabled = ImRaii.Disabled(_painter.Busy.IsBusy);
            if (ImGui.MenuItem("Paint textures in Substance Painter"))
                _painter.StartPainter(actor, node);
        }
        if (texture)
        {
            var available = TextureSessionsTab.TextureEditAvailable(node);
            var editable = available && !_textureTab.Busy.IsBusy;
            var reason = available ? null
                : TextureSessionsTab.TextureEditBlock(node) is { Length: > 0 } block ? block : "This texture doesn't come from a writable mod.";
            using (ImRaii.Disabled(!editable))
            {
                if (ImGui.MenuItem("Edit here"))
                    _textureTab.StartInGameEdit(node, actor);
                TourTargets.Mark(TourTargetIds.OnScreenEditHere);
            }
            if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(reason);
            var owned = editable && _textureTab.InGameEditorOwns(node, actor);
            using (ImRaii.Disabled(!editable || owned))
                if (ImGui.MenuItem("Edit in your image editor"))
                    _textureTab.StartTextureEdit(node, actor);
            if ((owned ? TextureEditService.ClaimedMessage : reason) is { } blocked && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(blocked);
        }
        // On Screen only: the copy goes into the mod of the material the actor draws.
        if (texture && actor.Entity is not null)
        {
            var parent = ResourceViews.ParentMaterial(actor, node);
            var blocked = TextureSessionsTab.TextureCopyBlock(node, parent);
            using (ImRaii.Disabled(blocked is not null || _textureTab.Busy.IsBusy))
                if (ImGui.MenuItem("Edit as a separate copy") && parent is not null)
                    _textureTab.StartTextureCopyEdit(node, parent, actor);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(blocked ?? "Edit a copy only this material uses.\nSaving gives it its own path; other materials keep the original.");
            using (ImRaii.Disabled(blocked is not null || _textureTab.Busy.IsBusy))
                if (ImGui.MenuItem("Make unique") && parent is not null)
                    _textureTab.MakeUnique(node, parent, actor);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(blocked ?? "Gives this material its own copy of the texture.\nOther materials keep the original.");
            // A texture from another mod, such as a MatCap library: the material's mod gets its own copy.
            if (TextureSessionsTab.FromOtherMod(node, parent))
            {
                using (ImRaii.Disabled(blocked is not null || _textureTab.Busy.IsBusy))
                    if (ImGui.MenuItem("Copy into material's mod") && parent is not null)
                        _textureTab.DuplicateIntoSourceMod(node, parent, actor);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(blocked ?? $"Copies this texture into {UiText.Safe(parent!.SourceLabel, parent.SourceModDirectory)}.\nIts " +
                        $"material then no longer needs {UiText.Safe(node.SourceLabel, node.SourceModDirectory)}.");
            }
            DrawTextureReplaceItems(actor, node);
        }
        // Shown while the texture still holds an image dropped on it.
        if (texture && _textureTab.UndoableReplace(node, actor) is { Replacement: { } drop } replaced)
        {
            var owned = _textureTab.InGameEditorOwns(replaced);
            var otherUndo = _textureTab.OtherUndoRunning;
            using (ImRaii.Disabled(_textureTab.Busy.IsBusy || owned || otherUndo))
                if (ImGui.MenuItem("Undo replace"))
                    _textureTab.UndoTextureReplace(replaced);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(owned ? TextureEditService.ClaimedMessage
                    : otherUndo ? HistoryButton.OtherRunningText
                    : $"Restore the texture from before it was replaced with {drop.File}.");
        }
        var animation = ResourceViews.IsAnimation(node);
        if (animation)
        {
            var blocked = _animationSend.AnimationSendBlock(node);
            using (ImRaii.Disabled(blocked is not null))
                if (ImGui.MenuItem("Send animation to Blender"))
                    _animationSend.OpenAnimationSend(node, animationOwner);
            if (blocked is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(blocked);
        }
        var material = IsMaterialRow(node);
        if (material)
        {
            var blocked = _materialBlock!(node);
            using (ImRaii.Disabled(blocked is not null))
                if (ImGui.MenuItem("Edit material"))
                    _editMaterial!(node, actor);
            if (blocked is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(blocked);
        }
        extraItems?.Invoke();
        if (safeModel || texture || animation || material || extraItems is not null)
            ImGui.Separator();

        using (ImRaii.Disabled(node.GamePath.Length == 0))
            if (ImGui.MenuItem("Copy game path"))
                ImGui.SetClipboardText(node.GamePath);
        using (ImRaii.Disabled(node.ActualPath.Length == 0))
            if (ImGui.MenuItem("Copy resolved path"))
                ImGui.SetClipboardText(node.ActualPath);
        var folder = ContainingFolder(node);
        using (ImRaii.Disabled(folder is null))
            if (ImGui.MenuItem("Open containing folder") && folder is not null)
                OpenFolder(folder);

        if (node.SourceModDirectory.Length == 0)
            return;
        ImGui.Separator();
        if (ImGui.MenuItem("Open in Penumbra"))
            OpenInPenumbra(node);
        if (ImGui.MenuItem("Open mod"))
            _modBrowser.OpenModWindow(node.SourceModRootPath, node.SourceModDirectory);
    }

    /// <summary> Resize texture and Replace with dummy texture; both can be undone like a dropped image. </summary>
    private void DrawTextureReplaceItems(ActorView actor, ResourceView node)
    {
        var blocked = _textureTab.ResizeBlock(node);
        using (ImRaii.Disabled(blocked is not null || _textureTab.Busy.IsBusy))
            if (ImGui.MenuItem("Resize texture"))
                _textureTab.OpenResize(node, actor);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(blocked ?? "Pick a new size for this texture.");

        var editable = TextureSessionsTab.TextureEditAvailable(node);
        var options = TextureSessionsTab.DummyOptions(node);
        var reason = editable ? null
            : TextureSessionsTab.TextureEditBlock(node) is { Length: > 0 } block ? block : "This texture doesn't come from a writable mod.";
        using (ImRaii.Disabled(!editable || _textureTab.Busy.IsBusy))
        {
            if (options.Count == 1)
            {
                if (ImGui.MenuItem("Replace with dummy texture"))
                    _textureTab.ReplaceWithDummy(node, actor, options[0]);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(reason ?? $"Replace with a plain {options[0].Label.ToLowerInvariant()} texture.");
                return;
            }
            using var menu = ImRaii.Menu("Replace with dummy texture");
            if (!menu.Success)
            {
                if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(reason);
                return;
            }
            foreach (var option in options)
                if (ImGui.MenuItem(option.Label))
                    _textureTab.ReplaceWithDummy(node, actor, option);
        }
    }

    private static string? ContainingFolder(ResourceView node)
    {
        if (node.ActualPath.Length == 0 || !Path.IsPathRooted(node.ActualPath))
            return null;
        try
        {
            var directory = Path.GetDirectoryName(node.ActualPath);
            return directory is not null && Directory.Exists(directory) ? directory : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void OpenFolder(string directory)
    {
        try
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not open a mod folder.");
            _feed.SetStatus($"Could not open the folder: {e.Message}", FeedbackSeverity.Warning);
        }
    }

    private void OpenInPenumbra(ResourceView node)
    {
        try
        {
            _penumbra.OpenModInPenumbra(node.SourceModDirectory, node.SourceModName);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Could not open the mod in Penumbra.");
            _feed.SetStatus($"Could not open the mod in Penumbra: {e.Message}", FeedbackSeverity.Warning);
        }
    }
}
