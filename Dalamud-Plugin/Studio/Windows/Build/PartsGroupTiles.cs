using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;
using InstantEdit.Ui;

namespace InstantEdit.Studio.Windows.Build;

/// <summary>
/// The left pane's tiles of a Parts group (see <see cref="PartsGroupView"/>) and its parts, in the build window and the mod
/// windows. Made from the model's part tags, so nothing is dragged onto or out of them and they take no option: a click
/// selects them, as the window picks them.
/// </summary>
internal static class PartsGroupTiles
{
    /// <param name="inMod">The mod has the group (a mod window): one that can't be made is still there, as last written.</param>
    /// <returns>What the tile did: a mod window opens its group menu on a right click.</returns>
    public static TileResult DrawGroup(ContentsGroup row, PartsGroupView view, Vector2 size, bool picked, ContentsFolding folding, Action pick,
        bool inMod = false)
    {
        bool made = PartsGroupViews.Made(view);
        bool refused = !view.LeftOut && view.Problem != PartsProblem.None;
        var badges = new List<Badge>
        {
            new("pick any", Theme.Muted, "Players can pick any number of options."),
            new("parts", Theme.Accent, ContentsRows.PartsMadeFromTags),
        };

        var result = Tile.Draw(new TileSpec
        {
            Id        = $"parts{view.Id}",
            Expanded  = made && view.Parts.Count > 0 ? !folding.IsFolded(ContentsFolding.GroupKey(row)) : null,
            Title     = view.Name,
            Subtitle  = view.LeftOut ? "left out" : refused && !inMod ? "not added" : $"{view.Parts.Count} option(s)",
            Icon      = refused ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.CheckSquare,
            IconColor = refused ? Theme.Warn : Theme.Accent,
            Badges    = badges,
            Dimmed    = view.LeftOut,
            SubtitleColor = view.LeftOut ? Theme.Faint : null,
            Selected  = picked,
        }, size);

        if (result.Toggled)
            folding.Toggle(ContentsFolding.GroupKey(row));
        else if (result.Clicked)
            pick();
        return result;
    }

    public static void DrawPart(PartsGroupView view, PartView part, Vector2 size, float indent, bool picked, Action pick)
    {
        var result = Tile.Draw(new TileSpec
        {
            Id        = $"part{view.Id}{part.Letter}",
            Indent    = indent,
            Title     = part.Name,
            Subtitle  = part.On ? $"{part.Tag} · on by default" : part.Tag,
            Icon      = FontAwesomeIcon.CheckSquare,
            IconColor = Theme.Muted,
            Selected  = picked,
        }, size);

        if (result.Clicked)
            pick();
    }
}
