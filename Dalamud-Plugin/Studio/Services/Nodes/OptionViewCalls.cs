using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Nodes;

namespace InstantEdit.Studio.Services.Nodes;

/// <summary>What the page does for a menu entry or a chip of a node in an option's view (<see cref="OptionViewCalls.For"/>).</summary>
internal enum OptionCallKind
{
    /// <summary><c>PortSession.ChangeIn</c>: a material or the item's metadata, copied into the option now.</summary>
    ChangeNow,

    /// <summary><c>PortEditor.BrowseModelIn</c>: the option's own copy of the model, from a file picked.</summary>
    PickModelFile,

    /// <summary><c>PortEditor.BrowseTextureIn</c>: the option's own file for the slot, picked (again).</summary>
    PickTextureFile,

    /// <summary>The view of <see cref="OptionCall.To"/>, the place the part comes from, with the part in view.</summary>
    ShowIn,

    /// <summary><c>PortSession.UseUnderneath(part, place)</c>.</summary>
    UseUnderneath,

    /// <summary><c>PortSession.LetWin(place, over)</c>.</summary>
    LetWin,
}

/// <summary>One call: on <see cref="Part"/> in <see cref="Place"/>; <see cref="Over"/> is the option a Let win beats, <see cref="To"/> where Show in goes.</summary>
internal readonly record struct OptionCall(OptionCallKind Kind, Target Part, string Place, string? Over = null, NodePlace? To = null);

/// <summary>What a file dropped on a node of an option's view does: becomes the option's own model, material or texture file, or is refused with <see cref="Why"/>.</summary>
internal enum OptionDropKind { Refused, Model, Material, Texture }

internal readonly record struct OptionDrop(OptionDropKind Kind, string File = "", string? Why = null);

/// <summary>
/// The calls behind an option's view (<see cref="SetupSceneBuilder.ForOptionView"/>): the menu entries and the Let win chip
/// of its nodes, and a file dropped on a node from underneath (or on the option's own material or file for a slot). Dalamud-free.
/// </summary>
internal static class OptionViewCalls
{
    public const string DropOneFile = "Drop one file.";
    public const string DropModel   = "Drop a .mdl file.";
    public const string DropMaterial = "Drop a .mtrl file.";
    public const string DropImage   = "Drop an image.";
    public const string TakesNoFile = "Only a model, material or texture takes a file.";

    /// <summary>The call a menu entry of a node of an option's view makes; null for an entry the page runs as anywhere else.</summary>
    public static OptionCall? For(SetupMenuItem entry, NodeCard card, NodeScene scene, PortSession session)
    {
        if (scene.Viewed is not { } viewed || card.Tag is not Target part)
            return null;
        return entry.Action switch
        {
            SetupAction.ChangeInThisOption => part.Kind switch
            {
                TargetKind.Model                       => new OptionCall(OptionCallKind.PickModelFile, part, viewed),
                TargetKind.Texture                     => new OptionCall(OptionCallKind.PickTextureFile, part, viewed),
                TargetKind.Material or TargetKind.Meta => new OptionCall(OptionCallKind.ChangeNow, part, viewed),
                _                                      => null,
            },
            SetupAction.ChooseSourceImage when part.Kind == TargetKind.Texture
                                               && (session.ChangesIn(part, viewed) || SetupSceneBuilder.VariantFileOf(card, session) != null)
                => new OptionCall(OptionCallKind.PickTextureFile, part, viewed),
            SetupAction.ChooseModelFile when part.Kind == TargetKind.Model && SetupSceneBuilder.VariantFileOf(card, session) != null
                => new OptionCall(OptionCallKind.PickModelFile, part, viewed),
            SetupAction.ShowIn when entry.Place is { } from => new OptionCall(OptionCallKind.ShowIn, part, viewed, To: from),
            SetupAction.UseUnderneath                       => new OptionCall(OptionCallKind.UseUnderneath, part, viewed),
            SetupAction.LetWin                              => LetWin(card, part, viewed),
            _                                               => null,
        };
    }

    /// <summary>The call a chip of a node of an option's view makes: its Let win; null for any other.</summary>
    public static OptionCall? ForChip(NodeChip chip, NodeCard card, NodeScene scene)
        => chip.Action == NodeChipAction.LetWin && scene.Viewed is { } viewed && card.Tag is Target part ? LetWin(card, part, viewed) : null;

    /// <summary>
    /// Let win, from the card for the chip and the menu alike: the chip's place names the option to beat, the entry's the one
    /// that wins, so neither is read. The card's own place wins over the winner its <see cref="NodeCard.OutrankedBy"/> names.
    /// </summary>
    private static OptionCall? LetWin(NodeCard card, Target part, string viewed)
    {
        if (card.OutrankedBy is not { } outranked || SetupSceneBuilder.TargetOf(outranked.Winner) is not { Kind: TargetKind.Option } over)
            return null;
        var mine = card.OnlyIn is { } only && SetupSceneBuilder.TargetOf(only) is { Kind: TargetKind.Option } own ? own.Option : viewed;
        return new OptionCall(OptionCallKind.LetWin, part, mine, over.Option);
    }

    /// <summary>
    /// What files dropped on the node of <paramref name="part"/> in <paramref name="viewed"/>'s view do: one .mdl on a model, one
    /// .mtrl on a material, or one image on a texture slot, becomes the option's own; anything else is refused with a short
    /// sentence, first why the part can't be changed in the option at all.
    /// </summary>
    public static OptionDrop Drop(Target part, IReadOnlyList<string> files, int folders, PortSession session, string viewed)
    {
        if (part.Kind is not (TargetKind.Model or TargetKind.Material or TargetKind.Texture))
            return Refused(TakesNoFile);
        // The option's own material takes another file; it is changed in the option already.
        bool ownMaterial = session.FindItem(part.Item) is { } item && part.Kind == TargetKind.Material && part.Index >= 0 && part.Index < item.Materials.Count
                           && session.PlaceOf(item, item.Materials[part.Index]) == viewed;
        if (!ownMaterial && session.WhyNoChangeIn(part, viewed) is { } why)
            return Refused(why);
        if (files.Count != 1 || folders != 0)
            return Refused(DropOneFile);

        var file = files[0];
        var extension = Path.GetExtension(file);
        if (part.Kind == TargetKind.Model)
            return extension.Equals(".mdl", StringComparison.OrdinalIgnoreCase) ? new OptionDrop(OptionDropKind.Model, file) : Refused(DropModel);
        if (part.Kind == TargetKind.Material)
            return MaterialFile.IsMaterial(file) ? new OptionDrop(OptionDropKind.Material, file) : Refused(DropMaterial);
        return TextureSources.ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ? new OptionDrop(OptionDropKind.Texture, file) : Refused(DropImage);

        static OptionDrop Refused(string why) => new(OptionDropKind.Refused, Why: why);
    }
}
