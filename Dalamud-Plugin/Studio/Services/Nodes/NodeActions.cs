using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio.Models.Nodes;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Models.Resources;
using InstantEdit.Studio.Services.Project;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// What a node's menu offers in a mod window's file views. Each id names the call that performs it,
/// which <c>ResourceTreeView</c> maps it to one to one; "New" marks what the tree this view replaced
/// did not offer.
/// </summary>
internal enum NodeAction
{
    /// <summary>A line between groups of entries.</summary>
    Separator,

    /// <summary><c>ImGui.SetClipboardText(node.GamePath)</c>, as <c>ResourceTreeView.DrawPopups</c> does.</summary>
    CopyGamePath,

    /// <summary>"Copy file": <c>PasteActions.CopyFileItems(node)</c>, its first entry (greyed with <c>ModEditor.CanCopy</c>'s reason).</summary>
    CopyFile,

    /// <summary>"Copy with referenced files": <c>PasteActions.CopyFileItems(node)</c>, its second entry.</summary>
    CopyWithReferencedFiles,

    /// <summary><c>HandoffActions.For(node)</c> on a model: run it, greyed with its <c>Block</c>; left out when it returns null.</summary>
    EditModelInBlender,

    /// <summary><c>HandoffActions.For(node)</c> on a texture.</summary>
    EditTextureInImageEditor,

    /// <summary><c>HandoffActions.For(node)</c> on a material.</summary>
    OpenInMaterialEditor,

    /// <summary><c>HandoffActions.For(node)</c> on an animation.</summary>
    SendAnimationToBlender,

    /// <summary><c>HandoffActions.EffectFor(node)</c> on a gear model; left out when it returns null.</summary>
    EditItemEffect,

    /// <summary><c>ModEditor.Sync.Resolve(conflict, ConflictChoice.UseMine)</c> ("Overwrite with setup here" on the row).</summary>
    UseSetupHere,

    /// <summary><c>ModEditor.Sync.Resolve(conflict, ConflictChoice.KeepTheirs)</c>.</summary>
    KeepExternalChange,

    /// <summary><c>ModSession.FocusOption(option)</c> for the item's <see cref="NodeMenuItem.Place"/> (its key is <c>ResourceGraph.OptionRootId</c>).</summary>
    GoTo,

    /// <summary>New: gives the option its own copy, <c>ModEditor.MakeUnique</c> with what <c>UniqueCopies.For</c> names; left out when that is null.</summary>
    MakeUnique,

    /// <summary><c>ResourceTreeView.ShowInExplorer(node.DiskPath)</c>, while the file exists.</summary>
    ShowInExplorer,

    /// <summary><c>ResourceActions.BrowseReplacement(node)</c>; a drop on the node is <c>ResourceActions.DropRuleFor(node)</c>.</summary>
    ReplaceWithOwnFile,

    /// <summary><c>ResourceActions.BrowseReplacement(node)</c> on a missing file (the tree's "Replace with your own file").</summary>
    ProvideFile,

    /// <summary><c>ResourceTreeView.BrowseSlot(node.AuthoredSlot)</c>: a texture of a material made here; a drop is <c>TextureSlotEditor.DropRule(slot)</c>.</summary>
    ChooseSourceImage,

    /// <summary><c>ResourceActions.ClearReplacement(node)</c>.</summary>
    RevertToModFile,

    /// <summary><c>ResourceActions.ClearReplacement(node)</c> on a file being added.</summary>
    DontAddFile,

    /// <summary><c>ModSession.ResetMaterials(node)</c>.</summary>
    ResetMeshMaterials,

    /// <summary><c>ResourceActions.BeginNewMaterial(node, -1)</c>; also the model's "+ New material" row.</summary>
    NewMaterialForModel,

    /// <summary><c>ResourceActions.BeginNewMaterialFrom(node)</c> (a row button in the tree).</summary>
    CreateMaterialFromThis,

    /// <summary><c>ModSession.EditMaterial(node)</c>, then selects <c>node.Target</c>.</summary>
    EditThisMaterial,

    /// <summary><c>ResourceActions.AskRemove(node)</c>; also the Delete key. On an unused file of the whole mod's view, Check's own fix for it (<c>ModCheck.UnusedFileReport</c>).</summary>
    RemoveFromMod,

    /// <summary>New: adds the node's copies key to <c>NodeViewState.OpenCopies</c>.</summary>
    ShowEveryCopy,

    /// <summary>New: takes it out again.</summary>
    ShowOnlyInUse,

    /// <summary><c>NodeViewState.Folds</c>, through <c>NodeCanvas.SetFolded</c>.</summary>
    Fold,

    Unfold,
}

/// <summary>One entry of a node's menu; <see cref="Place"/> is the place a Go to goes to.</summary>
internal readonly record struct NodeMenuItem(NodeAction Action, NodePlace? Place = null)
{
    /// <summary>Drawn in the colour of a destructive action.</summary>
    public bool Danger => Action == NodeAction.RemoveFromMod;
}

/// <summary>
/// The menu of a node in a mod window's file views (its menu button and right-click): everything the
/// tree offered for the same file, plus Go to, Make unique, the copies and folding. What only the
/// services know (a hand-off's block, a file still on disk) is left to the page to grey out; a pending
/// conflict is passed in. The whole mod's view (Files) offers where a file is, the way to each place
/// using it, replacing a model or material and, for a file no option uses, its removal. Dalamud-free.
/// </summary>
internal static class NodeActions
{
    /// <summary>The two answers for a file changed both here and elsewhere, called the same wherever they are offered.</summary>
    public const string UseSetupHere = "Use setup here", KeepExternalChange = "Keep external change";

    /// <summary>What each answer does.</summary>
    public const string UseSetupHereHelp       = "Overwrites the external change with your setup here.",
                        KeepExternalChangeHelp = "Your setup here is ignored until you edit it again.";

    public static List<NodeMenuItem> For(NodeCard card, NodeScene scene, NodeViewState? state = null, bool conflict = false)
    {
        var sections = new List<List<NodeMenuItem>>();
        var node = card.Tag as ResourceNode;
        bool files = scene.Kind == NodeSceneKind.Files;

        // The whole mod's view says where a file is and leads to the places using it. A file no option uses has no game path.
        // A build window's file is not on disk yet: it says where it goes and leads to the item it is set up in.
        var planned = card.Tag as PlannedFile;
        var copy = new List<NodeMenuItem>();
        if (!files || node != null || planned != null)
            copy.Add(new(NodeAction.CopyGamePath));
        if (files && (node is { Origin: OriginKind.ModFile } || card.Tag is UnusedFile))
            copy.Add(new(NodeAction.ShowInExplorer));
        if (node is { Origin: OriginKind.ModFile } && !files)
        {
            copy.Add(new(NodeAction.CopyFile));
            if (node.Children.Any(c => c.Node.Origin == OriginKind.ModFile))
                copy.Add(new(NodeAction.CopyWithReferencedFiles));
        }
        sections.Add(copy);

        if (node is { Origin: OriginKind.ModFile } && !files)
        {
            var handoffs = new List<NodeMenuItem>();
            if (Handoff(node.Kind) is { } handoff)
                handoffs.Add(new(handoff));
            if (node.Kind == ResourceKind.Model && ItemEffectTarget.FromModel(node.GamePath) != null)
                handoffs.Add(new(NodeAction.EditItemEffect));
            sections.Add(handoffs);
        }

        if (conflict && !files)
            sections.Add([new(NodeAction.UseSetupHere), new(NodeAction.KeepExternalChange)]);

        if (files)
        {
            if (planned != null)
                sections.Add([new(NodeAction.GoTo, BuildFilePlan.ItemPlace(planned))]);
            else if (card.UsedBy is { } usedBy)
                sections.Add(usedBy.Select(place => new NodeMenuItem(NodeAction.GoTo, place)).ToList());
            if (ReplacesInFiles(node))
                sections.Add([new(NodeAction.ReplaceWithOwnFile)]);
            // A file no option uses goes through the check's own fix for it.
            if (card.Tag is UnusedFile)
                sections.Add([new(NodeAction.RemoveFromMod)]);
        }
        else if (card.Origin == NodeOrigin.Elsewhere)
        {
            var go = new List<NodeMenuItem>();
            if (card.From is { } from)
                go.Add(new(NodeAction.GoTo, from));
            if (scene.Kind != NodeSceneKind.Group && !scene.Draft)
                go.Add(new(NodeAction.MakeUnique));
            sections.Add(go);
            // The tree offers its whole menu on another place's file too, acting in that place
            // (ModSession.OptionFor gives the file's own option).
            if (node != null)
            {
                sections.Add(Own(card, scene, node).Where(i => i.Action is not (NodeAction.GoTo or NodeAction.MakeUnique)).ToList());
                if (node.Origin == OriginKind.ModFile)
                    sections.Add([new(NodeAction.RemoveFromMod)]);
            }
        }
        else if (node != null)
        {
            sections.Add(Own(card, scene, node));
            if (node.Origin == OriginKind.ModFile)
                sections.Add([new(NodeAction.RemoveFromMod)]);
        }

        if (card.CopiesKey is { } key && NodeLayout.Copies(scene, key).Count > 1)
        {
            bool open = state?.OpenCopies.Contains(NodeViewState.CopiesKey(scene, key)) == true;
            sections.Add([new(open ? NodeAction.ShowOnlyInUse : NodeAction.ShowEveryCopy)]);
        }
        if (scene.Children(card).Any())
            sections.Add([new(NodeLayout.IsFolded(scene, state ?? new NodeViewState(), card) ? NodeAction.Unfold : NodeAction.Fold)]);

        var menu = new List<NodeMenuItem>();
        foreach (var section in sections.Where(s => s.Count > 0))
        {
            if (menu.Count > 0)
                menu.Add(new(NodeAction.Separator));
            menu.AddRange(section);
        }
        return menu;
    }

    /// <summary>Whether a node of the whole mod's view takes a file in place of its own: a model or a material of the mod.</summary>
    public static bool ReplacesInFiles(ResourceNode? node)
        => node is { Origin: OriginKind.ModFile, Kind: ResourceKind.Model or ResourceKind.Material } && CanReplace(node);

    /// <summary>
    /// The options whose entries a node's file actions change. In a group's view one node can stand for
    /// one file in several options ("Long · Rolled"): Remove, Revert and Replace act in each of them. Any
    /// other node acts in the option of its own entry.
    /// </summary>
    public static IReadOnlyList<OptionRef> OptionsOf(NodeCard card, NodeScene scene)
    {
        if (card.Tag is not ResourceNode node)
            return [];
        if (scene.Kind != NodeSceneKind.Group || card.Origin != NodeOrigin.Here || card.Places.Count < 2)
            return [node.Option];
        var options = card.Places.Select(place => ResourceGraph.OptionOf(place.Key)).OfType<OptionRef>().ToList();
        return options.Count > 0 ? options : [node.Option];
    }

    /// <summary>
    /// Why an action that changes one option's entry (several files dropped, Edit this material, Reset mesh
    /// materials, New material) is refused on a node standing for several options; null when it is not.
    /// </summary>
    public static string? OneOptionOnly(NodeCard card, NodeScene scene)
    {
        if (OptionsOf(card, scene).Count < 2)
            return null;
        var names = card.Places.Select(place => place.Short).ToList();
        return $"Open {string.Join(", ", names.Take(names.Count - 1))} or {names[^1]} to change it";
    }

    /// <summary>The options (and the default files) of a mod that have the file <paramref name="relPath"/> at <paramref name="gamePath"/>.</summary>
    public static List<OptionRef> OptionsWith(PenumbraModMeta meta, string gamePath, string relPath)
        => meta.FileCarriers().Where(option => meta.TryGetFile(option, gamePath, out var rel) && PathNormalizer.SameRel(rel, relPath)).ToList();

    /// <summary>
    /// Whether a file stays in use once its entries at <paramref name="gamePath"/> in <paramref name="options"/>
    /// are removed: another entry names it, or the save ledger keeps it (what a replacement goes back to), as
    /// <see cref="ModProject.RelKeysInUse"/> counts them. The file is deleted with the entries only when not.
    /// </summary>
    public static bool StillUsedAfterRemoving(ModProject project, IReadOnlyCollection<OptionRef> options, string gamePath, string relPath)
    {
        var key = PathNormalizer.RelKey(relPath);
        if (project.Meta.AllFiles().Any(file => !file.IsAbsolute && PathNormalizer.RelKey(file.RelPath) == key
                && !(options.Contains(file.Option) && PathNormalizer.SameGamePath(file.GamePath, gamePath))))
            return true;
        return project.Sidecar.Ledger.Files.Any(file => !string.IsNullOrWhiteSpace(file.RelPath) && PathNormalizer.RelKey(file.RelPath) == key
            || !string.IsNullOrWhiteSpace(file.OriginalRelPath) && PathNormalizer.RelKey(file.OriginalRelPath) == key);
    }

    /// <summary>
    /// A menu without the entries the page cannot offer now (a hand-off the services do not have, a
    /// file gone from disk): no line is left at either end or beside another.
    /// </summary>
    public static List<NodeMenuItem> Without(IEnumerable<NodeMenuItem> menu, Func<NodeMenuItem, bool> hidden)
    {
        var kept = new List<NodeMenuItem>();
        foreach (var item in menu)
        {
            if (item.Action == NodeAction.Separator)
            {
                if (kept.Count > 0 && kept[^1].Action != NodeAction.Separator)
                    kept.Add(item);
            }
            else if (!hidden(item))
            {
                kept.Add(item);
            }
        }
        if (kept.Count > 0 && kept[^1].Action == NodeAction.Separator)
            kept.RemoveAt(kept.Count - 1);
        return kept;
    }

    /// <summary>A file of the place itself, the game's, the body mod's, a missing one or a file swap: what the tree offers for it.</summary>
    private static List<NodeMenuItem> Own(NodeCard card, NodeScene scene, ResourceNode node)
    {
        var items = new List<NodeMenuItem>();
        if (node.Origin == OriginKind.ModFile)
            items.Add(new(NodeAction.ShowInExplorer));
        if (CanReplace(node) && node.AuthoredSlot == null)
            items.Add(new(node.Origin == OriginKind.Missing ? NodeAction.ProvideFile : NodeAction.ReplaceWithOwnFile));
        if (node.AuthoredSlot != null)
            items.Add(new(NodeAction.ChooseSourceImage));
        if (CanReplace(node) && node.AuthoredSlot == null && node.Replacement is { OnlyReassigns: false })
            items.Add(new(node.Origin == OriginKind.Added ? NodeAction.DontAddFile : NodeAction.RevertToModFile));

        if (NodeRules.Shared(card, scene))
        {
            if (card.Places.Count > 1 || scene.Kind == NodeSceneKind.Group)
                items.AddRange(card.Places.Select(place => new NodeMenuItem(NodeAction.GoTo, place)));
            else
                items.Add(new(NodeAction.MakeUnique));
        }
        if (card.UsedInstead is { } instead)
            items.Add(new(NodeAction.GoTo, instead));

        if (node.Kind == ResourceKind.Model && node.MaterialSlots.Count > 0)
        {
            items.Add(new(NodeAction.NewMaterialForModel));
            if (node.Replacement is { ReassignsMaterials: true })
                items.Add(new(NodeAction.ResetMeshMaterials));
        }
        if (node.Kind == ResourceKind.Material && node.Origin != OriginKind.Missing)
            items.Add(new(NodeAction.CreateMaterialFromThis));
        if (node.Kind == ResourceKind.Material && node.Origin is OriginKind.ModFile or OriginKind.Vanilla && node.Replacement == null)
            items.Add(new(NodeAction.EditThisMaterial));
        return items;
    }

    /// <summary>The tree's <c>ResourceActions.CanReplace</c>: a file of the mod or the game a local file may stand in for (that class needs Dalamud).</summary>
    private static bool CanReplace(ResourceNode node)
        => node.Origin is OriginKind.ModFile or OriginKind.Vanilla or OriginKind.Missing or OriginKind.Shared or OriginKind.Added
           && ResourceKinds.AcceptedSources(node.GamePath).Count > 0;

    /// <summary>The hand-off <c>HandoffActions.For</c> offers for a kind of file.</summary>
    private static NodeAction? Handoff(ResourceKind kind) => kind switch
    {
        ResourceKind.Model     => NodeAction.EditModelInBlender,
        ResourceKind.Texture   => NodeAction.EditTextureInImageEditor,
        ResourceKind.Material  => NodeAction.OpenInMaterialEditor,
        ResourceKind.Animation => NodeAction.SendAnimationToBlender,
        _                      => null,
    };

    /// <summary>What an entry says, in the tree's words; the page keeps <c>HandoffAction.Label</c> for the hand-offs.</summary>
    public static string Label(NodeMenuItem item) => item.Action switch
    {
        NodeAction.CopyGamePath             => "Copy game path",
        NodeAction.CopyFile                 => "Copy file",
        NodeAction.CopyWithReferencedFiles  => "Copy with referenced files",
        NodeAction.EditModelInBlender       => "Edit this model in Blender",
        NodeAction.EditTextureInImageEditor => "Edit this texture in your image editor",
        NodeAction.OpenInMaterialEditor     => "Open in Material editor",
        NodeAction.SendAnimationToBlender   => "Send this animation to Blender",
        NodeAction.EditItemEffect           => "Edit the item's effect and sound",
        NodeAction.UseSetupHere             => UseSetupHere,
        NodeAction.KeepExternalChange       => KeepExternalChange,
        NodeAction.GoTo                     => item.Place is { } place ? "Go to " + place.Short : "Go to",
        NodeAction.MakeUnique               => "Make unique",
        NodeAction.ShowInExplorer           => "Show in Explorer",
        NodeAction.ReplaceWithOwnFile       => "Replace with your own file",
        NodeAction.ProvideFile              => "Provide a file",
        NodeAction.ChooseSourceImage        => "Choose source image",
        NodeAction.RevertToModFile          => "Revert to mod's file",
        NodeAction.DontAddFile              => "Don't add this file",
        NodeAction.ResetMeshMaterials       => "Reset mesh materials",
        NodeAction.NewMaterialForModel      => "New material for this model",
        NodeAction.CreateMaterialFromThis   => "Create material from this",
        NodeAction.EditThisMaterial         => "Edit this material",
        NodeAction.RemoveFromMod            => "Remove from mod",
        NodeAction.ShowEveryCopy            => "Show every option that has it",
        NodeAction.ShowOnlyInUse            => "Show only the one in use",
        NodeAction.Fold                     => "Fold",
        NodeAction.Unfold                   => "Unfold",
        _                                   => string.Empty,
    };
}
