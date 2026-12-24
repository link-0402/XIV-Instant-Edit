using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Nodes;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Studio.Services.Resources;
using InstantEdit.Studio.Windows.UI;
using LocalWidgets = InstantEdit.Ui.LocalWidgets;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// The inspector for one of the mod's own files (or a game file it references): where it is, what it
/// is, a preview, what replaces it, what it uses and what uses it. A model's material slots can be
/// pointed at other materials here, and a material edited, made anew, or given new texture slots.
/// </summary>
internal sealed class ResourceInspector
{
    private const string ImageFilter = "Image files{.png,.jpg,.jpeg,.tga,.dds,.tex}";

    private readonly StudioHost _host;
    private readonly ModEditor _editor;
    private readonly ModSession _session;
    private readonly TextureThumbnailCache _thumbs;
    private readonly ResourceActions _actions;
    private readonly TextureSlotEditor _textures;
    private readonly HandoffActions _handoffs;

    private string _typedSource = string.Empty;
    private string? _typedFor;
    private int _preset;

    /// <summary>The texture slot whose path is being typed, and the text so far, until it is taken.</summary>
    private TextureSlot? _pathSlot;
    private string _pathText = string.Empty;

    /// <summary>The mod file (option and game path) whose game path is being typed, and the text so far, until it is taken.</summary>
    private string? _gamePathFor;
    private string _gamePathText = string.Empty;

    /// <summary>The field was left after typing; the path is taken once a click on the tick beside it is over.</summary>
    private bool _gamePathDone;

    /// <summary>The mod file whose path field was drawn last and when, whether its path goes into every option sharing the file, and those options.</summary>
    private string? _gamePathShown;
    private int _gamePathFrame = -2;
    private bool _gamePathInAll;
    private (PenumbraModMeta Meta, int Revision)? _sharingFor;
    private List<OptionRef> _sharing = [];

    public ResourceInspector(ModEditor editor, ModSession session, TextureThumbnailCache thumbs, ResourceActions actions, TextureSlotEditor textures, HandoffActions handoffs)
    {
        _host   = editor.Host;
        _editor = editor;
        _session  = session;
        _thumbs   = thumbs;
        _actions  = actions;
        _textures = textures;
        _handoffs = handoffs;
    }

    /// <summary>
    /// Draws the rows on where a file lives ("Lives in", the places sharing it, Go to and Make unique):
    /// the centre knows them from the node it shows (<see cref="ResourceTreeView.DrawLivesIn"/>).
    /// </summary>
    public Action<ResourceNode>? LivesIn { get; set; }

    /// <summary>
    /// The options the node picked in the centre stands for, and why what changes one option's entry is refused
    /// there (<see cref="ResourceTreeView.MergedOf"/>): one node of a group's view can be the file in several.
    /// </summary>
    public Func<ResourceNode, (IReadOnlyList<OptionRef> Options, string? OneOnly)>? Merged { get; set; }

    /// <summary>An entry of the left pane: what it is, how much is in it, and where its files come from.</summary>
    public void DrawRoot(ResourceRoot root)
    {
        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(root.Title);
        if (root.Subtitle.Length > 0)
            ImGui.TextColored(Theme.Muted, root.Subtitle);
        ImGui.Separator();
        ImGui.Spacing();

        Lu.LabeledValue("Kind", ResourceKinds.SectionLabel(root.Section));
        Lu.LabeledValue("Files", root.FileCount.ToString());
        if (root.ReplacedCount > 0)
            Lu.LabeledValue("Replaced", root.ReplacedCount.ToString());
        if (root.MissingCount > 0)
        {
            Lu.Label("Missing");
            ImGui.TextColored(Theme.Bad, $"{root.MissingCount} referenced file(s) not found in the mod or game");
        }

        var meta = _session.Project?.Meta;
        if (meta != null && root.Options.Count > 0)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Included in");
            Lu.Tooltip("Mod options that contain these files.");
            foreach (var option in root.Options)
            {
                Lu.Icon(option.IsDefault ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.ListUl, option.IsDefault ? Theme.Good : Theme.Muted);
                ImGui.SameLine();
                ImGui.TextUnformatted(meta.OptionLabel(option));
            }
        }

        if (root.Section == ResourceSection.Metadata && meta != null)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Manipulations");
            Lu.Tooltip("Penumbra metadata edits: hidden gear, race-specific files, skeletons and variants.");
            foreach (var group in meta.ManipulationCounts().GroupBy(m => m.Type).OrderBy(g => g.Key))
                ImGui.BulletText($"{group.Sum(m => m.Count)} × {group.Key}");
        }

        var added = _session.AddedItemsIn(root);
        if (added.Count > 0 && meta != null)
        {
            ImGui.Spacing();
            Lu.SectionHeader("Added from the game");
            Lu.Tooltip("Gear or a character feature added from the game, ready for your own files.");
            foreach (var item in added)
            {
                ImGui.PushID((int)item.Key);
                Lu.Icon(FontAwesomeIcon.Tshirt, Theme.Accent);
                ImGui.SameLine();
                ImGui.TextUnformatted(item.Name);
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, meta.OptionLabel(OptionRef.Parse(item.Option)));
                ImGui.SameLine();
                if (Lu.IconButton("removeitem", FontAwesomeIcon.Times, $"Remove {item.Name} from the mod", danger: true))
                    _actions.AskRemoveItem(item);
                ImGui.PopID();
            }
        }

        if (root.Section == ResourceSection.Models && root.Nodes.FirstOrDefault(n => n.Kind == ResourceKind.Model && n.MaterialSlots.Count > 0) is { } model)
        {
            ImGui.Spacing();
            if (Lu.IconTextButton(FontAwesomeIcon.Palette, "New material",
                    "Create a material for this set from a preset or copy. Assign it in the model inspector."))
                _actions.BeginNewMaterial(model, -1);
        }

        if (root.Section != ResourceSection.Metadata)
        {
            ImGui.Spacing();
            ImGui.Spacing();
            var zone = DropZone.Draw("rootadd", "Drop files here to add them, or click to browse", FontAwesomeIcon.Plus,
                new Vector2(ImGui.GetContentRegionAvail().X, Theme.T(56)),
                new FileDropRule(FileDrop.RejectForAdding, _ => { }));
            if (zone.Dropped is { } dropped)
                _actions.BeginAdd(dropped.All, root);
            else if (zone.Clicked)
                _actions.BrowseAdd(root);
        }
    }

    public void Draw(ResourceNode node)
    {
        var meta = _session.Project?.Meta;
        bool texture = node.Kind is ResourceKind.Texture or ResourceKind.VfxTexture or ResourceKind.Interface;

        using (LinkUi.Fonts.Title())
            ImGui.TextUnformatted(node.FileName);
        ResourceStyle.BadgeItem(new Badge(ResourceKinds.Label(node.Kind), Theme.Accent));
        ImGui.SameLine();
        ResourceStyle.BadgeItem(new Badge(ResourceStyle.OriginLabel(node.Origin), ResourceStyle.OriginColor(node.Origin), ResourceStyle.OriginHelp(node.Origin)));
        if (node.IsModContent && meta != null)
        {
            ImGui.SameLine();
            ResourceStyle.BadgeItem(new Badge(meta.OptionLabel(node.Option), Theme.Muted));
        }
        if (node.Pinned)
        {
            ImGui.SameLine();
            ResourceStyle.BadgeItem(new Badge("from the game", Theme.Accent, "Included with an added game item. Drop a file to replace it."));
        }
        ImGui.Separator();
        ImGui.Spacing();

        if (texture && _host.Configuration.ShowThumbnails)
        {
            float side = Math.Min(Theme.S(200), ImGui.GetContentRegionAvail().X);
            if (node.Origin == OriginKind.ModFile)
                _thumbs.DrawFile(node.DiskPath, side);
            else if (node.Origin == OriginKind.Vanilla)
                _thumbs.DrawGame(node.GamePath, side);
            ImGui.Spacing();
        }

        // Instant Edit's hand-off: a model or animation to Blender, a texture to the image editor.
        foreach (var handoff in new[] { _handoffs.For(node), _handoffs.EffectFor(node) })
        {
            if (handoff == null)
                continue;
            using (Lu.Disabled(handoff.Block != null))
            {
                if (Lu.IconTextButton(handoff.Icon, handoff.Label, handoff.Block))
                    handoff.Run();
            }
            ImGui.Spacing();
        }

        LivesIn?.Invoke(node);
        var (options, oneOnly) = Merged?.Invoke(node) ?? ([node.Option], null);
        if (_actions.CanChangeGamePath(node) && meta != null)
            DrawGamePath(node, meta, options);
        else
            Lu.LabeledValue("Game path", node.GamePath, "Where the game loads it from.");
        if (node.Origin == OriginKind.ModFile)
        {
            Lu.LabeledValue("Mod path", node.RelPath, "The file inside the mod folder mapped to this game path.");
            if (File.Exists(node.DiskPath))
            {
                Lu.Label(string.Empty);
                if (ImGui.SmallButton("Show in Explorer"))
                    ResourceTreeView.ShowInExplorer(node.DiskPath);
            }
        }
        if (node.Texture is { } tex)
            Lu.LabeledValue("Format", $"{tex.FormatName} · {tex.Size} · {tex.MipCount} mip(s)");
        if (node.Size > 0)
            Lu.LabeledValue("Size", ResourceTreeView.FormatSize(node.Size));
        if (node.Origin == OriginKind.Swap)
            Lu.LabeledValue("Swapped to", node.SwapTarget, "File swap: the game loads this file instead.");
        if (node.Note != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, node.Origin == OriginKind.Missing ? Theme.Bad : Theme.Muted);
            ImGui.TextWrapped(node.Note);
            ImGui.PopStyleColor();
        }
        if (node.Error != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
            ImGui.TextWrapped($"Could not read this file, so its references are unknown: {node.Error}");
            ImGui.PopStyleColor();
        }

        DrawChangedElsewhere(node);

        var authored = _session.FindReplacement(node.GamePath, _session.OptionFor(node))?.Authored;
        if (oneOnly != null && options.Any(option => _session.FindReplacement(node.GamePath, option) != null))
        {
            // One file in several options: Revert goes to each.
            ImGui.Spacing();
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Revert to mod's file", "Reverts it in each of these options."))
                _actions.ClearReplacements(node, options);
        }
        DrawEdits(node, texture, authored, options, oneOnly);
        if (node.Origin == OriginKind.ModFile && meta != null)
            DrawLinkedOptions(node, meta);

        DrawLinks("Uses", node.Children.Select(c => (c.Node, c.Role)).ToList());
        var parents = _session.Graph.ParentsOf(node)
            .Select(n => (n, (string?)null))
            .ToList();
        DrawLinks("Used by", parents);

        if (node.Origin == OriginKind.ModFile)
        {
            ImGui.Spacing();
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Bad);
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove from mod", options.Count > 1 ? "Removes this file from each of these options." : "Removes this file from its option."))
                _actions.AskRemove(node, options);
            ImGui.PopStyleColor();
        }
    }

    /// <summary>
    /// What changes the file's entry in its option: its source, a model's materials, a material made here. On one file in
    /// several options (<paramref name="oneOnly"/>) a file replaces it in each of <paramref name="options"/>; what changes
    /// one option's entry is greyed, with the way to do it.
    /// </summary>
    private void DrawEdits(ResourceNode node, bool texture, MaterialSetup? authored, IReadOnlyList<OptionRef> options, string? oneOnly)
    {
        bool materials = node.Kind == ResourceKind.Model && node.MaterialSlots.Count > 0;
        bool authoring = node.Kind == ResourceKind.Material && node.Origin is OriginKind.ModFile or OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared or OriginKind.Added;
        if (node.AuthoredSlot is { } slot)
        {
            if (oneOnly != null)
            {
                ImGui.Spacing();
                Lu.HintWrapped(oneOnly);
            }
            using var greyed = Lu.Disabled(oneOnly != null);
            ImGui.Spacing();
            ImGui.Spacing();
            Lu.SectionHeader("Texture source");
            Lu.Tooltip("Texture for a material created here. Its image is converted for the mod.");
            // The builder's texture card; the game path stays editable here.
            var owner = _session.Graph.ParentsOf(node)
                .FirstOrDefault(n => n.Replacement?.Authored?.Textures.Contains(slot) == true);
            if (owner?.Replacement?.Authored is { } ownerMaterial)
            {
                bool thumbAbove = node.Origin is OriginKind.ModFile or OriginKind.Vanilla;
                if (_textures.DrawFull(ownerMaterial, slot, _host.Configuration.ShowThumbnails && !thumbAbove, gamePath: null, variants: false))
                    _session.TouchReplacements();
                Lu.Label("Game path", "Game path for this texture in the mod. Leave blank for the default path.");
                DrawTexturePath(owner.GamePath, slot);
            }
            else if (_textures.DrawCompact(slot, 0))
            {
                _session.TouchReplacements();
            }
        }
        else if (ResourceActions.CanReplace(node) && authored == null)
        {
            DrawReplace(node, texture, options, oneOnly);
        }
        if (oneOnly != null && node.AuthoredSlot == null && (materials || authoring))
        {
            ImGui.Spacing();
            Lu.HintWrapped(oneOnly);
        }
        using (Lu.Disabled(oneOnly != null))
        {
            if (materials)
                DrawModelMaterials(node);
            if (authoring)
                DrawAuthoring(node);
        }
    }

    /// <summary>
    /// Which parts of the mod carry this very file: a box per place a file can go, ticked where meta.json
    /// points this game path at it. Ticking one points that option at the same file (replacing what it had
    /// there); unticking takes the entry out of that option. The file itself stays where it is.
    /// </summary>
    private void DrawLinkedOptions(ResourceNode node, PenumbraModMeta meta)
    {
        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("Used in options");
        Lu.Tooltip("Options that use this file. Tick an option to include it, or untick to remove it.");

        bool Has(OptionRef option, out bool other)
        {
            other = false;
            if (!meta.TryGetFile(option, node.GamePath, out var rel))
                return false;
            if (PathNormalizer.SameRel(rel, node.RelPath))
                return true;
            other = true;
            return false;
        }

        var busy = _session.EntriesBlock;
        int linked = meta.FileCarriers().Count(o => Has(o, out _));
        void Box(OptionRef option, string label)
        {
            bool on = Has(option, out bool other);
            bool yours = _session.FindReplacement(node.GamePath, option) != null;
            bool last = on && linked <= 1;
            ImGui.PushID(option.Serialize());
            using (Lu.Disabled(yours || last || busy != null))
            {
                if (Lu.Checkbox(label, ref on))
                    _session.LinkFile(node, option, on);
            }
            if (yours)
                Lu.Tooltip("A replacement file is set here. Remove it first.");
            else if (last)
                Lu.Tooltip("This is the only option using this file. Use Remove from mod below to remove it.");
            else if (busy != null)
                Lu.Tooltip(busy);
            else if (other)
                Lu.Tooltip("This option has another file at this path. Ticking switches it to this file.");
            if (other)
            {
                ImGui.SameLine();
                ImGui.TextColored(Theme.Faint, "(has its own)");
            }
            ImGui.PopID();
        }

        Box(OptionRef.Default, "Default files");
        foreach (var group in meta.Groups)
        {
            if (group.FileSets.Count == 0)
                continue;
            int here = group.FileSets.Count(o => Has(o.Ref, out _));
            ImGui.PushID(group.Id);
            ImGui.SetNextItemOpen(here > 0 && group.FileSets.Count <= 12, ImGuiCond.Appearing);
            bool open = ImGui.TreeNodeEx($"{group.Name}##linkgroup", ImGuiTreeNodeFlags.SpanAvailWidth);
            ImGui.SameLine();
            ImGui.TextColored(here > 0 ? Theme.Muted : Theme.Faint, $"{here} of {group.FileSets.Count}");
            if (open)
            {
                foreach (var set in group.FileSets.Take(500))
                    Box(set.Ref, set.Name);
                if (group.FileSets.Count > 500)
                    ImGui.TextColored(Theme.Faint, $"and {group.FileSets.Count - 500} more");
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
    }

    /// <summary>
    /// A file written here that was changed elsewhere since: what that means, and — when its
    /// replacement here changed too — the choice of which to keep.
    /// </summary>
    private void DrawChangedElsewhere(ResourceNode node)
    {
        var sync = _editor.Sync;
        var conflict = node.IsModContent ? sync.ConflictFor(node.Option, node.GamePath) : null;
        if (conflict == null && !node.EditedElsewhere)
            return;

        ImGui.Spacing();
        ImGui.Spacing();
        if (conflict == null)
        {
            Lu.SectionHeader("Edited elsewhere");
            Lu.HintWrapped(ResourceTreeView.EditedElsewhereHelp(node));
            return;
        }

        Lu.SectionHeader("Changed elsewhere");
        Lu.Tooltip("This file was changed outside XIV Instant Edit and also modified here.");
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.Warn);
        ImGui.TextWrapped($"{conflict.Reason}.");
        ImGui.PopStyleColor();
        if (Lu.IconTextButton(FontAwesomeIcon.Check, NodeActions.UseSetupHere, NodeActions.UseSetupHereHelp))
            sync.Resolve(conflict, ConflictChoice.UseMine);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Undo, NodeActions.KeepExternalChange, NodeActions.KeepExternalChangeHelp))
            sync.Resolve(conflict, ConflictChoice.KeepTheirs);
    }

    /// <summary>The file box. On one file in several options a file goes into each of <paramref name="options"/>; a set-up's own controls are one option's (<paramref name="oneOnly"/>).</summary>
    private void DrawReplace(ResourceNode node, bool texture, IReadOnlyList<OptionRef> options, string? oneOnly)
    {
        bool provides = node.Origin is OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared;
        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader(node.Origin == OriginKind.Added ? "Added from" : provides ? "Provide file" : "Replace file");
        Lu.Tooltip(provides
                ? "Add your own file at this game path."
                : options.Count > 1 ? "Replace with your own file in each of these options. You can undo this in the History tab."
                : "Replace with your own file. You can undo this in the History tab.");

        var option = _session.OptionFor(node);
        var replacement = _session.FindReplacement(node.GamePath, option);
        var source = replacement?.SourcePath ?? string.Empty;

        // The box only takes a file: it goes into the mod, and nothing here points at it afterwards.
        if (_typedFor != node.Id)
        {
            _typedFor = node.Id;
            _typedSource = string.Empty;
        }

        Lu.Label("File");
        if (LocalWidgets.PathPicker("replace", ref _typedSource, "Pick a file or drop one here", PathKind.File,
                ResourceKinds.DialogFilter(node.GamePath), picked => _actions.Replace(node, picked, options),
                drop: _actions.DropRuleFor(node, options, oneOnly)))
        {
            // Typed: taken once it names a file that can stand in for this one. The box doesn't keep it.
            if (File.Exists(_typedSource) && ResourceKinds.Accepts(node.GamePath, _typedSource))
            {
                _actions.Replace(node, _typedSource, options);
                ImGuiP.ClearActiveID();
                _typedSource = string.Empty;
            }
        }

        if (replacement == null || source.Length == 0)
        {
            Lu.HintWrapped(texture
                ? "PNG, JPEG, TGA and DDS images are converted to the game's format; .tex files are used as-is."
                : node.Kind == ResourceKind.Model
                    ? ".mdl files are copied as-is. Assign material slots below."
                    : $"{Path.GetExtension(node.GamePath)} files are copied as-is.");
            return;
        }

        // What follows changes one option's set-up.
        using var greyed = Lu.Disabled(oneOnly != null);
        bool image = texture && Path.GetExtension(source).ToLowerInvariant() is not (".tex" or ".atex");
        if (image)
        {
            Lu.Label("Format", "Compression format used for this texture in the mod.");
            int index = TextureCompressionInfo.IndexOf(replacement.Compression);
            ImGui.SetNextItemWidth(Theme.S(140));
            if (Lu.Combo("##replcompression", ref index, TextureCompressionInfo.Labels))
            {
                replacement.Compression = TextureCompressionInfo.Order[index];
                _session.TouchReplacements();
            }
            Lu.Tooltip("Auto: compressed unless that visibly changes it.\nBC7: the game's choice, best quality, slow.\nBC3: much faster, slightly softer.\nBC5: red and green only (colour set / index " +
                       "textures).\nNone: uncompressed, four times the memory.");
        }

        ImGui.Spacing();
        if (Lu.IconTextButton(FontAwesomeIcon.Undo, node.Origin == OriginKind.Added ? "Don't add this file" : provides ? "Don't provide this file" : "Revert to mod's file"))
        {
            _actions.ClearReplacement(node);
            _typedSource = string.Empty;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // A model's materials
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Each mesh of a model and the material it loads, laid out as the builder lays out a model's
    /// wiring: the file's own, another material of the mod or the game, or a new one made here.
    /// The model is written into the mod with only those names changed — a material slot that
    /// meshes share is split when they are given different materials.
    /// </summary>
    private void DrawModelMaterials(ResourceNode node)
    {
        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("Meshes in this file");
        Lu.Tooltip("One row per mesh, numbered as in Penumbra and Blender. Meshes sharing a material can be given different ones.");

        var replacement = _session.FindReplacement(node.GamePath, _session.OptionFor(node));
        var choices = MaterialChoices(node);
        int meshes = node.MeshSlots.Count;
        int changes = 0;

        ImGui.PushID("meshes");
        if (ImGui.BeginTable("##wiring", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
        {
            ImGui.TableSetupColumn("In the file", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Uses",        ImGuiTableColumnFlags.WidthStretch, 1.4f);
            ImGui.TableHeadersRow();

            for (int mesh = 0; mesh < meshes; mesh++)
            {
                var own = node.OwnMaterial(mesh);
                var current = node.EffectiveMaterial(mesh);
                bool changed = !string.Equals(current, own, StringComparison.Ordinal);
                if (changed)
                    changes++;

                ImGui.TableNextRow();
                ImGui.PushID(mesh);

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(Theme.Faint, $"{mesh}");
                ImGui.SameLine();
                ImGui.TextColored(Theme.Muted, Short(own));
                Lu.Tooltip($"Mesh {mesh} references {own}.");

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1);
                var resolved = ResourceActions.ResolvedMaterial(node, current);
                var preview = changed ? Short(current) : $"Keep original";
                if (resolved is { Origin: OriginKind.Missing })
                    preview += " (missing)";
                if (ImGui.BeginCombo("##uses", preview, ImGuiComboFlags.HeightLarge))
                {
                    if (ImGui.Selectable("Keep original", !changed))
                        _session.ReassignMaterial(node, mesh, string.Empty);
                    if (choices.Count > 0)
                        ImGui.Separator();
                    foreach (var (name, label, origin) in choices)
                    {
                        var reference = own.TrimStart('/').Contains('/') ? name : $"/{Path.GetFileName(name)}";
                        bool isCurrent = changed && string.Equals(reference, current, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.Selectable($"{label}##{name}", isCurrent))
                            _session.ReassignMaterial(node, mesh, reference);
                        Lu.Tooltip($"{name}\n{origin}");
                    }
                    ImGui.Separator();
                    if (ImGui.Selectable("New material"))
                        _actions.BeginNewMaterial(node, mesh);
                    ImGui.EndCombo();
                }
                Lu.Tooltip(resolved != null
                    ? $"{ResourceStyle.OriginLabel(resolved.Origin)} · {resolved.GamePath}"
                    : current.Length > 0 ? $"{current} — not found" : "No material.");

                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        ImGui.PopID();

        ImGui.TextColored(changes > 0 ? Theme.Muted : Theme.Faint,
            changes > 0 ? $"{changes} of {meshes} mesh(es) reassigned" : "Using the file's original materials");

        ImGui.Spacing();
        if (Lu.IconTextButton(FontAwesomeIcon.Plus, "New material", "Create a material for this model from a preset or copy."))
            _actions.BeginNewMaterial(node, -1);
        if (replacement is { ReassignsMaterials: true })
        {
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Reset mesh materials"))
                _session.ResetMaterials(node);
        }
    }

    /// <summary>A material name without its leading slash and .mtrl, as the builder lists them.</summary>
    private static string Short(string name)
    {
        var file = Path.GetFileName(name.Replace('\\', '/'));
        return file.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ? file[..^5] : file;
    }
    /// <summary>
    /// The materials a slot of this model could load: what the mod and the game have in the model's
    /// set (any variant folder), and what the model already uses — by game path, with a label.
    /// </summary>
    private List<(string Path, string Label, string Origin)> MaterialChoices(ResourceNode model)
    {
        var stem = ResourceNaming.MaterialFolderStem(ResourceNaming.FallbackMaterialFolder(model.GamePath));
        var graph = _session.Graph;
        var found = new Dictionary<string, ResourceNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in model.Children)
            if (link.Node.Kind == ResourceKind.Material && link.Node.Origin is not (OriginKind.Missing or OriginKind.Shared))
                found.TryAdd(link.Node.GamePath, link.Node);
        foreach (var node in graph.Nodes.Values)
        {
            if (found.Count >= 200)
                break;
            if (node.Kind == ResourceKind.Material && node.Origin is not (OriginKind.Missing or OriginKind.Shared or OriginKind.Swap)
                && node.GamePath.StartsWith(stem, StringComparison.Ordinal))
                found.TryAdd(node.GamePath, node);
        }

        return found.Values
            .OrderBy(n => n.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(n =>
            {
                var where = n.Replacement?.Authored != null ? "made here" : ResourceStyle.OriginLabel(n.Origin);
                return (n.GamePath, $"{n.FileName}  ·  {where}", $"{ResourceStyle.OriginHelp(n.Origin)}");
            })
            .ToList();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Materials made or edited here
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A material can be edited here — starting from the mod's own (or the game's), every texture
    /// kept until swapped — or made anew from a bundled preset.
    /// </summary>
    private void DrawAuthoring(ResourceNode node)
    {
        var option = _session.OptionFor(node);
        var replacement = _session.FindReplacement(node.GamePath, option);
        ImGui.Spacing();
        ImGui.Spacing();

        if (replacement?.Authored is not { } material)
        {
            if (replacement != null)
                return;   // replaced by a file; one or the other

            if (node.Origin is OriginKind.ModFile or OriginKind.Vanilla)
            {
                Lu.SectionHeader("Edit material");
                Lu.Tooltip("Edit this material with your own images and texture slots. The original is kept.");
                if (Lu.IconTextButton(FontAwesomeIcon.PencilAlt, "Edit this material",
                        node.Origin == OriginKind.ModFile ? "Starts from the mod's material." : "Starts from the game's material at this path."))
                    _session.EditMaterial(node);
                ImGui.Spacing();
            }

            Lu.SectionHeader(node.Origin is OriginKind.ModFile or OriginKind.Vanilla ? "Or create a new material" : "Create material");
            Lu.Tooltip("Build this material from a shader and your own images.");
            Lu.Label("From a preset");
            float buttonW = Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Magic, "Create");
            ImGui.SetNextItemWidth(-(buttonW + ImGui.GetStyle().ItemSpacing.X));
            Lu.Combo("##authorpreset", ref _preset, MaterialPresets.Names);
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Magic, "Create", "Start from this preset's shader and texture slots."))
                _session.AuthorMaterial(node.GamePath, option, MaterialPresets.All[Math.Clamp(_preset, 0, MaterialPresets.All.Count - 1)], isNew: !node.IsModContent);
            return;
        }

        // Laid out as the builder lays out a material: what it starts from, its shader, a preset —
        // and its texture slots, each set up on its own row of the tree.
        bool clones = replacement.CloneModMaterial || replacement.CloneGameMaterial;
        Lu.SectionHeader("Made here");
        Lu.Tooltip("Saved to the mod with your settings.");
        Lu.LabeledValue("Template", StartsFrom(replacement), "Base material used before filling texture slots.");

        int shader = Math.Max(0, ShaderInfo.All.ToList().FindIndex(d => d.Type == material.ShaderType));
        if (Lu.LabeledCombo("Shader", "##shader", ref shader, ShaderInfo.Labels, $"Shader pack: {ShaderInfo.ShaderPackName(material.ShaderType)}"))
        {
            _session.ChangeShader(replacement, ShaderInfo.All[shader].Type);
            if (clones)
                _session.Notify("Switched to a preset for that shader. The original colour table and settings are not kept.", Severity.Warning);
        }
        if (clones)
            Lu.HintWrapped("Changing the shader starts from a preset. The original colour table and settings are not kept.");

        ImGui.Spacing();
        Lu.Label("Preset");
        float applyW = Dalamud.Interface.Components.ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Redo, "Apply");
        ImGui.SetNextItemWidth(-(applyW + ImGui.GetStyle().ItemSpacing.X));
        Lu.Combo("##loadpreset", ref _preset, MaterialPresets.Names);
        ImGui.SameLine();
        if (Lu.IconTextButton(FontAwesomeIcon.Redo, "Apply", "Switch to this preset. Texture slots and their images are kept; missing slots are added."))
        {
            _session.LoadPreset(replacement, MaterialPresets.All[Math.Clamp(_preset, 0, MaterialPresets.All.Count - 1)]);
            if (clones)
                _session.Notify("The original colour table and settings are not kept.", Severity.Warning);
        }

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader("Texture slots");
        Lu.Tooltip("Select a slot's texture in the tree to pick its image.");
        bool edited = false;
        float removeW = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        int remove = -1;
        for (int i = 0; i < material.Textures.Count; i++)
        {
            var tex = material.Textures[i];
            ImGui.PushID(i);
            if (tex.IsShared)
            {
                DrawKeptThumb(tex.SharedGamePath, option);
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(TextureTypeInfo.DisplayName(tex.Type));
                Lu.Tooltip($"Keeps {tex.SharedGamePath}");
                ImGui.SameLine();
                DrawKeptSlot(node.GamePath, material, tex, removeW);
            }
            else
            {
                _textures.DrawThumb(tex, _host.Configuration.ShowThumbnails, material.ShaderType == ShaderType.Hair);
                ImGui.SameLine();
                var texPath = ResourceNaming.SlotTexturePath(node.GamePath, tex);
                var state = tex.UseWhiteDummy ? "placeholder" : string.IsNullOrWhiteSpace(tex.SourcePath) ? "no image set yet" : Path.GetFileName(tex.SourcePath);
                if (ImGui.Selectable($"{TextureTypeInfo.DisplayName(tex.Type)}  ·  {state}##slot", false, ImGuiSelectableFlags.None,
                        new System.Numerics.Vector2(ImGui.GetContentRegionAvail().X - removeW, ImGui.GetFrameHeight())))
                    _session.Focus(Target.ForResource(string.Empty, texPath, option.Serialize()));
                Lu.Tooltip($"{texPath}\n\nClick to edit.");
            }
            ImGui.SameLine();
            if (Lu.IconButton("removeslot", FontAwesomeIcon.Trash, "Remove this texture slot", danger: true))
                remove = i;
            ImGui.PopID();
        }
        if (remove >= 0)
        {
            material.Textures.RemoveAt(remove);
            edited = true;
        }
        if (edited)
            _session.TouchReplacements();

        ImGui.Spacing();
        DrawAddSlot(node.GamePath, material);

        ImGui.Spacing();
        ImGui.Spacing();
        if (Lu.IconTextButton(FontAwesomeIcon.Undo, node.Origin == OriginKind.ModFile ? "Revert to mod's material" : "Discard custom material"))
            _actions.ClearReplacement(node);
    }

    /// <summary>
    /// A mod file's game path, editable: taken when the field is left or Enter is pressed, in each of <paramref name="options"/>
    /// (one node of a group's view can be the file in several) or, ticked, in every option with the same file there.
    /// </summary>
    private void DrawGamePath(ResourceNode node, PenumbraModMeta meta, IReadOnlyList<OptionRef> options)
    {
        var key = $"{node.Option.Serialize()}|{node.GamePath}";
        int frame = ImGui.GetFrameCount();
        if (_gamePathShown != key || _gamePathFrame < frame - 1)
        {
            _gamePathInAll = false;
            _gamePathDone  = false;
            _gamePathFor   = null;
            _sharingFor    = null;
        }
        _gamePathShown = key;
        _gamePathFrame = frame;
        if (_sharingFor is not { } known || !ReferenceEquals(known.Meta, meta) || known.Revision != meta.Revision)
        {
            _sharingFor = (meta, meta.Revision);
            _sharing    = NodeActions.OptionsWith(meta, node.GamePath, node.RelPath);
        }

        var path = _gamePathFor == key ? _gamePathText : node.GamePath;
        Lu.Label("Game path", options.Count > 1
            ? "Where the game loads it from. Type another path to move it there in each of these options."
            : "Where the game loads it from. Type another path to move it there.");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##gamepath", ref path, 512);
        bool active = ImGui.IsItemActive();
        bool done = ImGui.IsItemDeactivatedAfterEdit();
        if (active)
        {
            _gamePathFor = key;
            _gamePathText = path;
        }
        else if (done)
            _gamePathDone = true;
        else if (!_gamePathDone)
            _gamePathFor = null;

        bool ticking = false;
        if (_sharing.Count > options.Count)
        {
            Lu.Label(string.Empty);
            Lu.Checkbox($"In all {_sharing.Count} options##gamepathall", ref _gamePathInAll);
            ticking = ImGui.IsItemActive();
            Lu.Tooltip($"Also changes the path in:\n{string.Join("\n", _sharing.Except(options).Take(30).Select(meta.OptionLabel))}");
        }
        if (_gamePathFor == key && !PathNormalizer.SameGamePath(path, node.GamePath) && _actions.GamePathNote(path) is { } note)
        {
            Lu.Label(string.Empty);
            ImGui.TextColored(Theme.Muted, note);
        }

        // A click on the tick leaves the field too: the path is taken once the tick is set.
        if (_gamePathDone && !ticking)
        {
            _gamePathDone = false;
            _gamePathFor  = null;
            _actions.ChangeGamePath(node, path, _gamePathInAll && _sharing.Count > options.Count ? _sharing : options);
        }
    }

    /// <summary>
    /// The game path a slot's texture is at, editable: a kept slot reads the texture there, a slot with
    /// an image of its own is written there. Taken when the field is left or Enter is pressed.
    /// </summary>
    private void DrawTexturePath(string materialGamePath, TextureSlot tex)
    {
        var path = _pathSlot == tex ? _pathText : tex.IsShared ? tex.SharedGamePath : ResourceNaming.SlotTexturePath(materialGamePath, tex);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##texpath", ref path, 512);
        bool active = ImGui.IsItemActive();
        bool done = ImGui.IsItemDeactivatedAfterEdit();
        Lu.Tooltip(tex.IsShared
            ? "The texture this slot reads. Type another game path to point it there."
            : "Game path for this slot's texture in the mod. Leave blank for the default path.");
        if (active)
        {
            _pathSlot = tex;
            _pathText = path;
        }
        else if (_pathSlot == tex)
        {
            _pathSlot = null;
            if (done)
                _session.SetTexturePath(materialGamePath, tex, path);
        }
    }

    private static string StartsFrom(ResourceReplacement replacement)
    {
        bool own = PathNormalizer.SameGamePath(replacement.TemplateGamePath, replacement.GamePath);
        var other = Path.GetFileName(replacement.TemplateGamePath);
        if (replacement.CloneModMaterial)
            return own ? "Mod's original material" : $"Copy of {other}";
        if (replacement.CloneGameMaterial)
            return own ? "Game's material at this path" : $"Copy of game's {other}";
        return "Bundled preset";
    }

    /// <summary>
    /// A slot that keeps the texture the material had: an image picked or dropped takes its place, at
    /// a texture path of its own (whatever else uses the kept texture keeps it).
    /// </summary>
    private void DrawKeptSlot(string materialPath, MaterialSetup material, TextureSlot tex, float reserveRight)
    {
        string typed = string.Empty;
        void Take(string path) => _session.SwapKeptTexture(materialPath, material, tex, path);

        var drop = new FileDropRule(FileDrop.RejectForTexture, paths =>
        {
            if (paths.Files.Count > 0)
                Take(paths.Files[0]);
        });
        if (LocalWidgets.PathPicker("keep", ref typed, "Kept — pick or drop an image to replace", PathKind.File, ImageFilter, Take,
                reserveRight: reserveRight, drop: drop)
            && File.Exists(typed) && ResourceKinds.Accepts("x/x.tex", typed))
        {
            Take(typed);
        }
    }

    private void DrawKeptThumb(string gamePath, OptionRef option)
    {
        if (!_host.Configuration.ShowThumbnails)
        {
            Lu.Icon(FontAwesomeIcon.Link, Theme.Accent);
            return;
        }
        float side = ImGui.GetFrameHeight();
        var node = _session.Graph.Find(gamePath, option);
        if (node is { Origin: OriginKind.ModFile })
            _thumbs.DrawFile(node.DiskPath, side);
        else if (node is { Origin: OriginKind.Added } && File.Exists(node.DiskPath))
            _thumbs.DrawFile(node.DiskPath, side);
        else
            _thumbs.DrawGame(PathNormalizer.GamePath(gamePath), side);
    }

    /// <summary>Adds a texture slot of a role the material has none of yet — the shader's usual ones first.</summary>
    private void DrawAddSlot(string materialPath, MaterialSetup material)
    {
        var used = material.Textures.Select(t => t.Type).ToHashSet();
        var usual = ShaderInfo.SupportedTextures(material.ShaderType).Where(t => !used.Contains(t)).ToList();
        var unusual = Enum.GetValues<TextureType>().Where(t => !used.Contains(t) && !usual.Contains(t)).ToList();
        if (usual.Count + unusual.Count == 0)
            return;

        ImGui.SetNextItemWidth(Theme.S(200));
        if (!ImGui.BeginCombo("##addslot", "+ Texture slot"))
            return;
        foreach (var type in usual)
            if (ImGui.Selectable(TextureTypeInfo.DisplayName(type)))
                _session.AddTextureSlot(materialPath, material, type);
        if (unusual.Count > 0)
        {
            if (usual.Count > 0)
                ImGui.Separator();
            ImGui.TextColored(Theme.Muted, $"Not normally used by {ShaderInfo.DisplayName(material.ShaderType)}");
            foreach (var type in unusual)
            {
                if (ImGui.Selectable($"{TextureTypeInfo.DisplayName(type)}##unusual"))
                    _session.AddTextureSlot(materialPath, material, type);
                Lu.Tooltip("Adds a custom sampler for special effects. The shader may ignore it.");
            }
        }
        ImGui.EndCombo();
    }


    private void DrawLinks(string title, List<(ResourceNode Node, string? Role)> links)
    {
        if (links.Count == 0)
            return;

        ImGui.Spacing();
        ImGui.Spacing();
        Lu.SectionHeader($"{title} ({links.Count})");
        var meta = _session.Project?.Meta;
        for (int i = 0; i < links.Count && i < 200; i++)
        {
            var (node, role) = links[i];
            ImGui.PushID(i);
            Lu.Icon(ResourceStyle.Icon(node.Kind), ResourceStyle.OriginColor(node.Origin));
            ImGui.SameLine();
            var label = role != null ? $"{role}: {node.FileName}" : node.FileName;
            if (ImGui.Selectable(label, false))
                _session.Focus(node.Target);
            var where = node.IsModContent && meta != null ? meta.OptionLabel(node.Option) : ResourceStyle.OriginLabel(node.Origin);
            Lu.Tooltip($"{node.GamePath}\n{where}");
            ImGui.PopID();
        }
    }
}
