using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// What a set-up node's menu offers in the build window and an item's set-up. Each id names the call
/// that performs it, which <c>SetupNodes</c> maps it to one to one; "New" marks what the tiles this
/// view replaced did not offer.
/// </summary>
internal enum SetupAction
{
    /// <summary>A line between groups of entries.</summary>
    Separator,

    /// <summary>
    /// <c>ImGui.SetClipboardText</c> of the node's game path (<see cref="SetupActions.GamePath"/>): a model's
    /// <c>Subject.ModelGamePath(race)</c>, a texture's <c>slot.GamePath</c> or composed path; a kept material's
    /// <see cref="SetupPart.GamePath"/>.
    /// </summary>
    CopyGamePath,

    /// <summary>
    /// An open mod's hand-off of the file behind the node (<c>SetupNodes.HandoffOf</c>): run it, greyed with its <c>Block</c>, labelled
    /// with its <c>Label</c>; left out when it returns null (the build window, a dummy, variants, a shared slot).
    /// </summary>
    Handoff,

    /// <summary><c>HandoffActions.EffectFor</c> on the item's model (the file views' "Edit the item's effect and sound").</summary>
    EditItemEffect,

    /// <summary>New: <c>PortEditor.DrawEffectPopup(item)</c>, the effects the item's set-up can take; the page greys it with <c>PortSession.EffectRefusal</c>.</summary>
    ChooseEffect,

    /// <summary>New: <c>PortSession.RemoveEffect(item)</c>, on an effect set up here.</summary>
    RemoveEffect,

    /// <summary><c>PortEditor.BrowseModel(item, model)</c>; a drop on the node is <c>PortEditor.ModelDropRule(item, model)</c>.</summary>
    ChooseModelFile,

    /// <summary>
    /// <c>PortEditor.BrowseMaterial(item, material)</c>; a drop on the node is <c>PortEditor.MaterialDropRule(item, material)</c>.
    /// Also on an option's own copy of a material, in its view.
    /// </summary>
    ChooseMaterialFile,

    /// <summary>New: <c>SetupWires.ResetMeshLinks(model)</c>, every mesh back to Automatic; offered while <c>SetupWires.MeshLinksChanged</c>.</summary>
    ResetMeshMaterials,

    /// <summary>
    /// <c>PortEditor.BrowseTexture(tex, mat)</c>, not on a shared slot; a drop is <c>TextureSlotEditor.DropRule(tex, mat)</c>. On an
    /// option's own file for a slot, in its view: <c>PortEditor.BrowseTextureIn</c> (<see cref="OptionViewCalls"/>).
    /// </summary>
    ChooseSourceImage,

    /// <summary><c>PortSession.CopyMaterial(item, index)</c> ("Copy").</summary>
    CopyMaterial,

    /// <summary><c>PortEditor.RequestPaste(item, index)</c>; greyed while <c>PortSession.CopiedMaterial</c> is null.</summary>
    PasteMaterial,

    /// <summary>
    /// New: <c>PortEditor.RequestPaste(item, -1)</c>, the copied material after the item's others; on a race model and
    /// the empty canvas of an item's set-up, so an item without materials takes one. Greyed while nothing is copied.
    /// </summary>
    PasteMaterialOnto,

    /// <summary>
    /// New, the empty canvas of an option's view in the build window: <c>PortSession.PasteMaterialInto(place)</c>, the
    /// copied material as the option's own copy; greyed with <c>PortSession.WhyNoPasteInto</c>.
    /// </summary>
    PasteMaterialIntoOption,

    /// <summary><c>PortSession.MoveMaterial(item, index, -1)</c>; greyed on the first material.</summary>
    MoveMaterialUp,

    /// <summary><c>PortSession.MoveMaterial(item, index, +1)</c>; greyed on the last material.</summary>
    MoveMaterialDown,

    /// <summary>The "+ Texture slot" row: <c>PortEditor.DrawAddTexturePopup(item, material)</c> with the node's material.</summary>
    AddTextureSlot,

    /// <summary>New: <c>tex.SharedGamePath = ""</c>, as <c>TextureSlotEditor.DrawCompact</c>'s "Separate" does, on a slot that reads another's file.</summary>
    SeparateTexture,

    /// <summary><c>PortSession.RemoveModel(item, index)</c>, on a race other than the base one of a subject with several races.</summary>
    RemoveRace,

    /// <summary><c>PortEditor.AskRemoveMaterial(item, index)</c> ("Remove"); also the Delete key.</summary>
    RemoveMaterial,

    /// <summary><c>PortSession.RemoveTexture(item, material, slot)</c>.</summary>
    RemoveTextureSlot,

    /// <summary>The "+model" zone: <c>PortEditor.DrawAddRacePopup(item)</c>; the page greys it while <c>PortSession.AddableRaces</c> is empty.</summary>
    AddRace,

    /// <summary>The "+material" zone: <c>PortEditor.DrawAddMaterialPopup(item)</c>.</summary>
    AddMaterial,

    /// <summary>New, the "Effect" add node of gear: <c>PortEditor.DrawEffectPopup(item)</c>, greyed as <see cref="ChooseEffect"/> is.</summary>
    AddEffect,

    /// <summary><c>PortSession.Focus(target)</c>: opens the node in its item's set-up.</summary>
    OpenInItem,

    /// <summary><c>PortSession.Focus(SetupSceneBuilder.TargetOf(place))</c> for the item's <see cref="SetupMenuItem.Place"/>: an option, or another item.</summary>
    GoTo,

    /// <summary><c>PortSession.MoveOption(group, index, -1)</c>.</summary>
    MoveOptionUp,

    /// <summary><c>PortSession.MoveOption(group, index, +1)</c>.</summary>
    MoveOptionDown,

    /// <summary><c>PackStructureView.AskRemove(group, option)</c> ("Remove option").</summary>
    RemoveOption,

    /// <summary><c>PackStructureView.BeginNewOption(group)</c> ("Add option"); greyed while <c>PortSession.WhyNoNewOption(group)</c> says why.</summary>
    AddOption,

    /// <summary><c>PortSession.MoveGroup(group, -1)</c>.</summary>
    MoveGroupUp,

    /// <summary><c>PortSession.MoveGroup(group, +1)</c>.</summary>
    MoveGroupDown,

    /// <summary><c>PackStructureView.AskRemove(group)</c> ("Remove group").</summary>
    RemoveGroup,

    /// <summary>
    /// New, on a part from underneath in an option's view: gives the option its own (<c>PortSession.ChangeIn</c> for a material
    /// or the metadata; a model or a texture needs a file first, picked by the page). Greyed with <c>PortSession.WhyNoChangeIn</c>.
    /// </summary>
    ChangeInThisOption,

    /// <summary>New, on a part from underneath: the view of the place it comes from (<see cref="SetupMenuItem.Place"/>), with the part in view.</summary>
    ShowIn,

    /// <summary>New, on an option's own copy of a part: <c>PortSession.UseUnderneath(target, viewed)</c>.</summary>
    UseUnderneath,

    /// <summary>New, on an option's own part another group's copy applies over: <c>PortSession.LetWin(viewed, winner)</c>.</summary>
    LetWin,

    /// <summary>New: adds the node's copies key to <c>NodeViewState.OpenCopies</c>.</summary>
    ShowEveryCopy,

    /// <summary>New: takes it out again.</summary>
    ShowOnlyInUse,

    /// <summary><c>NodeViewState.Folds</c>, through <c>NodeCanvas.SetFolded</c>.</summary>
    Fold,

    Unfold,
}

/// <summary>
/// One entry of a set-up node's menu; <see cref="Place"/> is where a Go to goes; a greyed entry has <see cref="Enabled"/> false
/// and says why in <see cref="Why"/>, for its tooltip.
/// </summary>
internal readonly record struct SetupMenuItem(SetupAction Action, NodePlace? Place = null, bool Enabled = true, string? Why = null)
{
    /// <summary>An entry greyed while there is a reason: <paramref name="why"/>, or null when it can be used.</summary>
    public static SetupMenuItem Unless(SetupAction action, string? why) => new(action, Enabled: why == null, Why: why);

    /// <summary>Drawn in the colour of a destructive action.</summary>
    public bool Danger => Action is SetupAction.RemoveRace or SetupAction.RemoveMaterial or SetupAction.RemoveTextureSlot
        or SetupAction.RemoveEffect or SetupAction.RemoveOption or SetupAction.RemoveGroup;
}

/// <summary>
/// The menu of a set-up node (its menu button and right-click), of a material's texture socket, and
/// of an options or group scene itself: everything the tiles offered for the same thing, plus Go to,
/// the copies and folding. What only the services know (a hand-off and its block, races left to add) is
/// left to the page. Dalamud-free.
/// </summary>
internal static class SetupActions
{
    /// <summary>Why "Add race" is greyed: only the page knows the races left.</summary>
    public const string NoRaceLeft = "There is no other race to add.";

    private const string NothingCopied = "Copy a material first.";

    private static SetupMenuItem Paste(SetupAction action, PortSession session)
        => SetupMenuItem.Unless(action, session.CopiedMaterial == null ? NothingCopied : null);

    /// <summary>The two moves of the <paramref name="what"/> at <paramref name="index"/> of <paramref name="count"/>, greyed at the ends.</summary>
    private static List<SetupMenuItem> Moves(SetupAction up, SetupAction down, string what, int index, int count) =>
    [
        SetupMenuItem.Unless(up, index > 0 ? null : $"This is the first {what}."),
        SetupMenuItem.Unless(down, index >= 0 && index < count - 1 ? null : $"This is the last {what}."),
    ];

    /// <param name="source">What the scene was built from: with it a model whose meshes were set offers "Reset mesh materials".</param>
    public static List<SetupMenuItem> For(NodeCard card, NodeScene scene, PortSession session, NodeViewState? state = null, SetupSource? source = null)
    {
        var sections = new List<List<SetupMenuItem>>();
        bool item = scene.Kind == NodeSceneKind.Item;

        if (scene.Viewed is { } viewed && card.Origin == NodeOrigin.Beneath && card.Tag is Target under)
        {
            // An option's view, a part from underneath: change it here, or see where it comes from.
            sections.Add([SetupMenuItem.Unless(SetupAction.ChangeInThisOption, session.WhyNoChangeIn(under, viewed))]);
            sections.Add([new(SetupAction.CopyGamePath)]);
            if (card.From is { } from)
                sections.Add([new(SetupAction.ShowIn, from)]);
        }
        else if (!item)
        {
            // Options and groups: a node opens in its item's set-up.
            var go = new List<SetupMenuItem>();
            if (card.Tag is Target || card.Tag is SetupPart { Kind: SetupPartKind.Effect })
                go.Add(new(SetupAction.OpenInItem));
            if (card.Origin == NodeOrigin.Elsewhere && card.From is { } from)
                go.Add(new(SetupAction.GoTo, from));
            if (scene.Kind == NodeSceneKind.Group)
                go.AddRange(card.Places.Select(place => new SetupMenuItem(SetupAction.GoTo, place)));
            sections.Add(go);

            // An option's view, the option's own copy of a part: take it out, or let it apply over another group's.
            if (scene.Viewed is { } here && card.Origin == NodeOrigin.Here && card.Tag is Target own)
            {
                var change = new List<SetupMenuItem>();
                bool changes = session.ChangesIn(own, here);
                bool variant = SetupSceneBuilder.VariantFileOf(card, session) != null;
                if ((changes || variant) && own.Kind == TargetKind.Texture)
                    change.Add(new(SetupAction.ChooseSourceImage));   // the option's own file, picked again (OptionViewCalls)
                if (variant && own.Kind == TargetKind.Model)
                    change.Add(new(SetupAction.ChooseModelFile));
                if (changes && own.Kind == TargetKind.Material)
                    change.Add(new(SetupAction.ChooseMaterialFile));
                if (changes)
                    change.Add(new(SetupAction.UseUnderneath));
                if (card.OutrankedBy != null)
                    change.Add(new(SetupAction.LetWin, card.OnlyIn ?? SetupSceneBuilder.PlaceOf(session, here)));
                sections.Add(change);
            }
        }
        else if (card.Origin == NodeOrigin.Elsewhere)
        {
            // Another item's node: go there; it is edited in its own item.
            if (card.From is { } from)
                sections.Add([new(SetupAction.GoTo, from)]);
        }
        else
        {
            sections.AddRange(Own(card, session, source));
        }

        if (card.CopiesKey is { } key && scene.CopiesOf(key).Count > 1)
        {
            bool open = state?.OpenCopies.Contains(NodeViewState.CopiesKey(scene, key)) == true;
            sections.Add([new(open ? SetupAction.ShowOnlyInUse : SetupAction.ShowEveryCopy)]);
        }
        if (scene.Children(card).Any())
            sections.Add([new(NodeLayout.IsFolded(scene, state ?? new NodeViewState(), card) ? SetupAction.Unfold : SetupAction.Fold)]);
        return Join(sections);
    }

    /// <summary>
    /// A material's texture socket in an item's set-up: the slot's own menu when it reads another slot's
    /// file (that slot has no node of its own), and the "+ Texture slot" row. Empty for other sockets,
    /// whose slot's node carries the menu.
    /// </summary>
    public static List<SetupMenuItem> ForSocket(NodeCard card, int socket, NodeScene scene, PortSession session)
    {
        if (scene.Kind != NodeSceneKind.Item || card.Origin != NodeOrigin.Here || card.Tag is not Target { Kind: TargetKind.Material } material
            || socket < 0 || socket >= card.Sockets.Count)
            return [];
        if (card.Sockets[socket].Placeholder)
            return [new(SetupAction.AddTextureSlot)];
        if (SetupSceneBuilder.SlotOf(card, socket) is { } slot && Slot(session, slot) is { IsShared: true }
            && SetupSceneBuilder.Find(scene, slot) is { } shown && scene.Find(shown)?.Tag is Target tag && tag != slot)
            return Join([[new(SetupAction.CopyGamePath)], [new(SetupAction.SeparateTexture)], [new(SetupAction.RemoveTextureSlot)]]);
        return [];
    }

    /// <summary>
    /// An options or group scene's own menu (its header): the option's moves and removal (none for the
    /// default files), or the group's Add option, moves and removal.
    /// </summary>
    public static List<SetupMenuItem> ForScene(NodeScene scene, PortSession session, string? place = null, PackGroup? group = null)
    {
        if (scene.Kind == NodeSceneKind.Option && place != null && session.Find(place) is { } found)
        {
            if (found.Group.Combining)
                return [];
            int index = found.Group.Options.IndexOf(found.Option);
            return Join([Moves(SetupAction.MoveOptionUp, SetupAction.MoveOptionDown, "option", index, found.Group.Options.Count),
                [new(SetupAction.RemoveOption)]]);
        }
        if (scene.Kind == NodeSceneKind.Group && group != null)
        {
            int at = session.Groups.IndexOf(group);
            return Join([[SetupMenuItem.Unless(SetupAction.AddOption, PortSession.WhyNoNewOption(group))],
                Moves(SetupAction.MoveGroupUp, SetupAction.MoveGroupDown, "group", at, session.Groups.Count),
                [new(SetupAction.RemoveGroup)]]);
        }
        return [];
    }

    /// <summary>
    /// A right click on the empty canvas: in an item's set-up that takes materials, paste the copied one and add one; in an
    /// option's view in the build window, paste the copied one as the option's own copy. Empty elsewhere.
    /// </summary>
    public static List<SetupMenuItem> ForBackground(NodeScene scene, PortSession session)
    {
        if (scene.Kind == NodeSceneKind.Item && scene.Find(SetupSceneBuilder.AddMaterialId) != null)
            return Join([[Paste(SetupAction.PasteMaterialOnto, session)], [new(SetupAction.AddMaterial)]]);
        if (scene.Kind == NodeSceneKind.Option && scene.Draft && scene.Viewed is { Length: > 0 } place)
            return [SetupMenuItem.Unless(SetupAction.PasteMaterialIntoOption, session.WhyNoPasteInto(place))];
        return [];
    }

    /// <summary>One option of a group scene: go to it and move it.</summary>
    public static List<SetupMenuItem> ForOption(PackGroup group, int index, PortSession session)
    {
        if (index < 0 || index >= group.Options.Count)
            return [];
        var place = SetupSceneBuilder.PlaceOf(session, PackPlace.Of(group.Id, group.Options[index].Id));
        return group.Combining ? [new(SetupAction.GoTo, place)]
             : Join([[new(SetupAction.GoTo, place)], Moves(SetupAction.MoveOptionUp, SetupAction.MoveOptionDown, "option", index, group.Options.Count)]);
    }

    /// <summary>
    /// What the Delete key does on the selected node, given its menu: the removal its menu offers (a
    /// material, a race, a texture slot, the effect set up here), which the page asks about first. Nothing
    /// while the selection is not the node's own part: a click on a slot's row of a material marks the
    /// material but selects the slot.
    /// </summary>
    public static SetupMenuItem? DeleteKey(NodeCard card, Target? selection, IEnumerable<SetupMenuItem> menu)
        => card.Tag is Target own && selection == own
            ? menu.Where(entry => entry is { Action: SetupAction.RemoveMaterial or SetupAction.RemoveRace or SetupAction.RemoveTextureSlot or SetupAction.RemoveEffect, Enabled: true })
                .Select(entry => (SetupMenuItem?)entry).FirstOrDefault()
            : null;

    /// <summary>What a menu acts on: the node's own part, or on a socket row's menu the slot behind the row (the material itself on its add row).</summary>
    public static Target? SubjectOf(NodeCard card, int socket) => SetupSceneBuilder.SlotOf(card, socket) ?? card.Tag as Target?;

    /// <summary>
    /// The game path "Copy game path" copies and a node's tooltip shows: a model's for its race, a
    /// material's where the mod has it or a build writes it, a texture slot's the file it reads (another
    /// slot's or the game's for a slot that shares one) or is written at, and what a kept material and the
    /// effect are tagged with. With <paramref name="socket"/>, the slot behind that row. Empty when there is none.
    /// </summary>
    public static string GamePath(NodeCard card, int socket, PortSession session, SetupSource source)
    {
        if (card.Tag is SetupPart extra)
            return extra.GamePath;
        if (SubjectOf(card, socket) is not { } target || session.FindItem(target.Item) is not { } item)
            return string.Empty;
        var subject = item.Subject;
        switch (target.Kind)
        {
            case TargetKind.Model when target.Index >= 0 && target.Index < item.Models.Count:
                return subject.ModelGamePath(item.Models[target.Index].RaceGender);

            case TargetKind.Material when target.Index >= 0 && target.Index < item.Materials.Count:
            {
                // The race the item's materials are named for, as PortSession.NamingRace works it out.
                var material = item.Materials[target.Index];
                var first = subject.BaseRace ?? (item.Models.Count > 0 ? item.Models[0].RaceGender : (RaceGender?)null);
                var race = first is { } named ? source.MaterialRace(subject, named) : (RaceGender?)null;
                return material.ModPaths.TryGetValue(race?.RaceCode ?? string.Empty, out var inMod) ? inMod : subject.MaterialGamePath(material.Name, race);
            }

            case TargetKind.Texture when Slot(session, target) is { } slot:
                return slot.IsShared ? slot.SharedGamePath : MaterialCopy.WrittenPath(subject, item.Materials[target.Index], slot);

            case TargetKind.Effect:
                // Where the effect set up here is written: the item's effect path at its number.
                return session.EffectNumber(item) is { Number: > 0 } number ? number.GamePath : string.Empty;

            default:
                return string.Empty;
        }
    }

    /// <summary>
    /// A menu without the entries the page cannot offer now (no hand-off, no races to add): no line is
    /// left at either end or beside another.
    /// </summary>
    public static List<SetupMenuItem> Without(IEnumerable<SetupMenuItem> menu, Func<SetupMenuItem, bool> hidden)
    {
        var kept = new List<SetupMenuItem>();
        foreach (var entry in menu)
        {
            if (entry.Action == SetupAction.Separator)
            {
                if (kept.Count > 0 && kept[^1].Action != SetupAction.Separator)
                    kept.Add(entry);
            }
            else if (!hidden(entry))
            {
                kept.Add(entry);
            }
        }
        if (kept.Count > 0 && kept[^1].Action == SetupAction.Separator)
            kept.RemoveAt(kept.Count - 1);
        return kept;
    }

    /// <summary>A node of the item itself: what its tile's buttons and menu offered.</summary>
    private static List<List<SetupMenuItem>> Own(NodeCard card, PortSession session, SetupSource? source)
    {
        switch (card.Tag)
        {
            case Target { Kind: TargetKind.Model } model when session.FindItem(model.Item) is { } item && model.Index >= 0 && model.Index < item.Models.Count:
            {
                var entry = item.Models[model.Index];
                var remove = item.Subject.MultiRace && !PortSession.IsBaseRace(item, entry.RaceGender);
                List<SetupMenuItem> file = [new(SetupAction.Handoff), new(SetupAction.ChooseModelFile)];
                if (source != null && SetupWires.MeshLinksChanged(item, entry, source))
                    file.Add(new(SetupAction.ResetMeshMaterials));
                return [[new(SetupAction.CopyGamePath)], file, [Paste(SetupAction.PasteMaterialOnto, session)],
                    remove ? [new(SetupAction.RemoveRace)] : []];
            }
            case Target { Kind: TargetKind.Material } material when session.FindItem(material.Item) is { } item:
            {
                return
                [
                    [new(SetupAction.CopyGamePath)],
                    [new(SetupAction.CopyMaterial), Paste(SetupAction.PasteMaterial, session)],
                    Moves(SetupAction.MoveMaterialUp, SetupAction.MoveMaterialDown, "material", material.Index, item.Materials.Count),
                    [new(SetupAction.Handoff), new(SetupAction.ChooseMaterialFile), new(SetupAction.AddTextureSlot)],
                    [new(SetupAction.RemoveMaterial)],
                ];
            }
            case Target { Kind: TargetKind.Texture } texture when Slot(session, texture) is { } slot:
                return [[new(SetupAction.CopyGamePath)], slot.IsShared ? [new(SetupAction.SeparateTexture)] : [new(SetupAction.Handoff), new(SetupAction.ChooseSourceImage)],
                    [new(SetupAction.RemoveTextureSlot)]];
            case SetupPart { Kind: SetupPartKind.KeptMaterial }:
                return [[new(SetupAction.CopyGamePath)]];
            case Target { Kind: TargetKind.Effect }:
                return [[new(SetupAction.CopyGamePath)], [new(SetupAction.ChooseEffect), new(SetupAction.EditItemEffect)], [new(SetupAction.RemoveEffect)]];
            case SetupPart { Kind: SetupPartKind.Effect }:
                // The mod's or the game's own: choosing one sets it up here.
                return [[new(SetupAction.CopyGamePath)], [new(SetupAction.ChooseEffect), new(SetupAction.EditItemEffect)]];
            case SetupPart { Kind: SetupPartKind.AddRace }:
                return [[new(SetupAction.AddRace)]];
            case SetupPart { Kind: SetupPartKind.AddMaterial }:
                return [[new(SetupAction.AddMaterial)]];
            case SetupPart { Kind: SetupPartKind.AddEffect }:
                return [[new(SetupAction.AddEffect)]];
            default:
                return [];
        }
    }

    private static TextureSlot? Slot(PortSession session, Target target)
        => session.FindItem(target.Item) is { } item && target.Index >= 0 && target.Index < item.Materials.Count
           && target.SubIndex >= 0 && target.SubIndex < item.Materials[target.Index].Textures.Count
            ? item.Materials[target.Index].Textures[target.SubIndex]
            : null;

    private static List<SetupMenuItem> Join(IEnumerable<List<SetupMenuItem>> sections)
    {
        var menu = new List<SetupMenuItem>();
        foreach (var section in sections.Where(s => s.Count > 0))
        {
            if (menu.Count > 0)
                menu.Add(new(SetupAction.Separator));
            menu.AddRange(section);
        }
        return menu;
    }

    /// <summary>
    /// What an entry says, in the tiles' words; the page keeps <c>HandoffAction.Label</c> for the
    /// hand-off. <paramref name="copied"/> is <c>PortSession.CopiedMaterial</c>'s name, for Paste.
    /// </summary>
    public static string Label(SetupMenuItem entry, string? copied = null) => entry.Action switch
    {
        SetupAction.CopyGamePath      => "Copy game path",
        SetupAction.Handoff           => "Edit",
        SetupAction.EditItemEffect    => "Edit the item's effect and sound",
        SetupAction.ChooseEffect      => "Choose an effect",
        SetupAction.RemoveEffect      => "Remove effect",
        SetupAction.AddEffect         => "Add effect",
        SetupAction.ChooseModelFile   => "Choose the .mdl file",
        SetupAction.ChooseMaterialFile => "Choose the .mtrl file",
        SetupAction.ResetMeshMaterials => "Reset mesh materials",
        SetupAction.ChooseSourceImage => "Choose source image",
        SetupAction.CopyMaterial      => "Copy",
        SetupAction.PasteMaterial     => copied == null ? "Paste material" : $"Paste \"{copied}\" below",
        SetupAction.PasteMaterialOnto => copied == null ? "Paste material" : $"Paste \"{copied}\"",
        SetupAction.PasteMaterialIntoOption => copied == null ? "Paste material" : $"Paste \"{copied}\" here",
        SetupAction.MoveMaterialUp    => "Move up",
        SetupAction.MoveMaterialDown  => "Move down",
        SetupAction.AddTextureSlot    => "Add texture slot",
        SetupAction.SeparateTexture   => "Separate",
        SetupAction.RemoveRace        => "Remove this race",
        SetupAction.RemoveMaterial    => "Remove",
        SetupAction.RemoveTextureSlot => "Remove this texture slot",
        SetupAction.AddRace           => "Add race model",
        SetupAction.AddMaterial       => "Add material",
        SetupAction.OpenInItem        => "Open in its item",
        SetupAction.GoTo              => entry.Place is { } place ? "Go to " + place.Short : "Go to",
        SetupAction.MoveOptionUp      => "Move up",
        SetupAction.MoveOptionDown    => "Move down",
        SetupAction.RemoveOption      => "Remove option",
        SetupAction.AddOption         => "Add option",
        SetupAction.MoveGroupUp       => "Move group up",
        SetupAction.MoveGroupDown     => "Move group down",
        SetupAction.RemoveGroup       => "Remove group",
        SetupAction.ChangeInThisOption => "Change in this option",
        SetupAction.ShowIn            => entry.Place is { } from ? "Show in " + from.Short : "Show where it comes from",
        SetupAction.UseUnderneath     => "Use the one underneath",
        SetupAction.LetWin            => entry.Place is { } win ? $"Let {win.Short} win" : "Let this option win",
        SetupAction.ShowEveryCopy     => "Show every option that has it",
        SetupAction.ShowOnlyInUse     => "Show only the one in use",
        SetupAction.Fold              => "Fold",
        SetupAction.Unfold            => "Unfold",
        _                             => string.Empty,
    };
}
