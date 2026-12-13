using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>
/// The chips under a set-up node's name: the badges its tile had, with their words and
/// tooltips (override, no vanilla, a variant group, where it goes, the material's slot, shared,
/// unusual), then what the node view adds (where another item's or option's node lives, the copies,
/// a group's options, a material or texture used more than once, a kept material and where it comes
/// from, a model file that cannot be read). Then the node's sub line. Data only; the canvas draws them.
/// The item header's badges (not set up, shared model) stay with the page. Dalamud-free.
/// </summary>
internal static class SetupChips
{
    public static List<NodeChip> For(NodeCard card, NodeScene scene, PortSession session, SetupSource source, NodeViewState? state = null)
    {
        var chips = new List<NodeChip>();
        // Among several items a model is named for its item; a chain that starts below one (an item of materials only) says whose it is.
        if (scene.Kind != NodeSceneKind.Item && card.Kind is not (NodeKind.Model or NodeKind.Other or NodeKind.Animation) && scene.Tops.Contains(card.Id)
            && Owner(card, session) is { } owner)
            chips.Add(PlaceChip(SetupSceneBuilder.PlaceOf(owner)));
        if (card.Origin is NodeOrigin.Elsewhere or NodeOrigin.Beneath && card.From is { } from)
        {
            int copies = card.CopiesKey is { } key ? scene.CopiesOf(key).Count : 1;
            bool winner = card.CopiesKey == null || NodeLayout.Winner(scene, card.CopiesKey) == card;
            chips.Add(PlaceChip(from));
            if (copies > 1 && winner)
                chips.Add(Copies(scene, card, copies, state));
            if (ChangedBy(card) is { } changed)
                chips.Add(changed);
        }
        else
        {
            foreach (var place in card.Places)
                chips.Add(PlaceChip(place));
            // An option's own part: that it is only there, and the group whose copy applies over it.
            if (card.OnlyIn is { } only)
                chips.Add(new NodeChip("Only in " + only.Short, NodeChipTone.Accent, "This option's own. It replaces the one underneath."));
            if (card.OutrankedBy is { } outranked)
                chips.Add(new NodeChip($"{outranked.Group} wins with {Or(outranked.With.Select(place => place.Short))}", NodeChipTone.Warn,
                    $"Its copy applies over this one. Click to let {card.OnlyIn?.Short ?? "this option"} win.", NodeChipAction.LetWin, outranked.Winner));
            if (ChangedBy(card) is { } changed)
                chips.Add(changed);
            if (card.CopiesKey is { } key && scene.CopiesOf(key).Count is var copies and > 1 && NodeLayout.Winner(scene, key) == card)
                chips.Add(Copies(scene, card, copies, state));
            chips.AddRange(Badges(card, scene, session, source));
            switch (card.Origin)
            {
                case NodeOrigin.Game:
                    chips.Add(new NodeChip("game file", NodeChipTone.Faint, "The game's own file, kept as it is."));
                    break;
                case NodeOrigin.BodyMod:
                    chips.Add(new NodeChip("body mod", NodeChipTone.Faint, "A common body material (skin, pubes, piercings) that the player's body mod provides."));
                    break;
                case NodeOrigin.Missing:
                    chips.Add(new NodeChip("missing", NodeChipTone.Bad, "Neither the mod nor the game has this file."));
                    break;
            }
        }

        if (card.Sub.Length > 0)
            chips.Add(new NodeChip(card.Sub, NodeChipTone.Text));
        return chips;
    }

    /// <summary>The item a node is a part of.</summary>
    private static PortItem? Owner(NodeCard card, PortSession session) => card.Tag switch
    {
        Target target  => session.FindItem(target.Item),
        SetupPart part => session.FindItem(part.Item),
        _              => null,
    };

    /// <summary>A tile's badges for the node's own part of the set-up, and the chips the node view adds for it.</summary>
    private static IEnumerable<NodeChip> Badges(NodeCard card, NodeScene scene, PortSession session, SetupSource source)
    {
        bool item = scene.Kind == NodeSceneKind.Item;
        switch (card.Tag)
        {
            case Target { Kind: TargetKind.Model } target when session.FindItem(target.Item) is { } owner && target.Index < owner.Models.Count:
            {
                var model = owner.Models[target.Index];
                var subject = owner.Subject;
                if (source.NativeRaces?.Invoke(subject) is { } native && !native.Contains(model.RaceGender))
                    yield return subject is GearSubject
                        ? new NodeChip("override", NodeChipTone.Accent, "This race has no model by default. An EQDP entry tells the game to use this one.")
                        : new NodeChip("no vanilla", NodeChipTone.Warn, subject.NoVanillaModelHint);
                if (model.UseVariants && !model.UseDummy)
                {
                    if (item && session.VariantGroupOf(model) is { } group)
                        yield return new NodeChip(group.Name, NodeChipTone.Accent, $"Each file becomes an option in {group.Name}.");
                }
                else if (item && Goes(session, session.PlaceOf(owner, model), session.PlaceOf(owner)) is { } goes)
                {
                    yield return goes;
                }
                if (!model.UseDummy && Unreadable(model, source) is { } error)
                    yield return new NodeChip("unreadable", NodeChipTone.Warn, "Could not be read: " + error);
                break;
            }

            case Target { Kind: TargetKind.Material } target when session.FindItem(target.Item) is { } owner && target.Index < owner.Materials.Count:
                if (card.Origin == NodeOrigin.Here)
                {
                    yield return new NodeChip($"slot {target.Index + 1}", NodeChipTone.Faint, $"Mesh slot {target.Index + 1}: the model refers to this material by name.");
                    if (item && Goes(session, session.PlaceOf(owner, owner.Materials[target.Index]), session.PlaceOf(owner)) is { } goes)
                        yield return goes;
                }
                if (Users(scene, card) is var models and > 1)
                    yield return new NodeChip($"in {models} models", NodeChipTone.Plain, $"One material, used by {models} models");
                break;

            case Target { Kind: TargetKind.Texture } target when session.FindItem(target.Item) is { } owner && target.Index < owner.Materials.Count
                                                                && target.SubIndex < owner.Materials[target.Index].Textures.Count:
            {
                var material = owner.Materials[target.Index];
                var slot = material.Textures[target.SubIndex];
                if (slot.IsShared)
                    yield return new NodeChip("shared", NodeChipTone.Accent, $"Shares {slot.SharedGamePath} with the source material without writing a separate file.");
                if (card.Origin is not (NodeOrigin.Elsewhere or NodeOrigin.Beneath) && !ShaderInfo.SupportedTextures(material.ShaderType).Contains(slot.Type))
                    yield return new NodeChip("unusual", NodeChipTone.Warn, $"Not normally used by {ShaderInfo.DisplayName(material.ShaderType)}. The shader may ignore it.");
                if (slot.UseVariants && !slot.UseWhiteDummy && !slot.IsShared)
                {
                    if (item && session.VariantGroupOf(slot) is { } group)
                        yield return new NodeChip(group.Name, NodeChipTone.Accent, $"Each image becomes an option in {group.Name}.");
                }
                else if (!slot.IsShared && item && card.Origin == NodeOrigin.Here
                         && Goes(session, session.PlaceOf(owner, material, slot), session.PlaceOf(owner, material)) is { } goes)
                {
                    yield return goes;
                }
                if (Users(scene, card) is var materials and > 1)
                    yield return new NodeChip($"in {materials} materials", NodeChipTone.Plain, $"One file, used by {materials} materials");
                break;
            }

            case SetupPart { Kind: SetupPartKind.KeptMaterial }:
                yield return new NodeChip("kept", NodeChipTone.Plain, "The model's own material, kept as it is.");
                if (Users(scene, card) is var users and > 1)
                    yield return new NodeChip($"in {users} models", NodeChipTone.Plain, $"One material, used by {users} models");
                break;
        }
    }

    /// <summary>The place badge: where a part goes when that is not where its parent goes.</summary>
    private static NodeChip? Goes(PortSession session, string place, string parentPlace)
        => place == parentPlace ? null
            : new NodeChip(session.Find(place)?.Option.Name ?? "default files", NodeChipTone.Accent, $"Goes into {session.Label(place)}.",
                NodeChipAction.GoTo, SetupSceneBuilder.PlaceOf(session, place));

    /// <summary>Why a model's file cannot be read, or null when every file can.</summary>
    private static string? Unreadable(RaceModelEntry model, SetupSource source)
    {
        var files = model.UseVariants ? model.VariantPaths.Where(p => !string.IsNullOrWhiteSpace(p)) : string.IsNullOrWhiteSpace(model.SourcePath) ? [] : [model.SourcePath];
        foreach (var file in files)
            if (source.ModelFacts(file) is { Ok: false } facts)
                return facts.Error ?? "unknown error";
        return null;
    }

    /// <summary>How many nodes of the scene point at a node, each once.</summary>
    private static int Users(NodeScene scene, NodeCard card)
        => scene.Cards.Count(other => other != card && other.Targets.Contains(card.Id));

    private static NodeChip Copies(NodeScene scene, NodeCard card, int copies, NodeViewState? state)
    {
        bool open = state?.OpenCopies.Contains(NodeViewState.CopiesKey(scene, card.CopiesKey!)) == true;
        return new NodeChip((open ? "-" : "+") + (copies - 1), NodeChipTone.Accent,
            open ? "Show only the one in use" : "Show every option that has it", NodeChipAction.ToggleCopies);
    }

    /// <summary>"Red changes it", "Red and Blue change it": the options with their own copy of the part; a click goes to the first.</summary>
    private static NodeChip? ChangedBy(NodeCard card)
    {
        if (card.ChangedBy.Count == 0)
            return null;
        var names = NodeRules.Joined(card.ChangedBy.Select(place => place.Short));
        return new NodeChip(names + (card.ChangedBy.Count == 1 ? " changes it" : " change it"), NodeChipTone.Accent,
            "Has its own in " + NodeRules.Joined(card.ChangedBy.Select(place => place.Label)), NodeChipAction.GoTo, card.ChangedBy[0]);
    }

    /// <summary>"A", "A or B", "A, B or C".</summary>
    private static string Or(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list.Take(list.Count - 1)) + " or " + list[^1];
    }

    private static NodeChip PlaceChip(NodePlace place)
        => new(place.Short, NodeChipTone.Plain, "Go to " + place.Label, NodeChipAction.GoTo, place, place.On);
}
