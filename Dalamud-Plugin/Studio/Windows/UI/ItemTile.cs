using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.Build;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// An item's tile in a list of a builder session's items: its name, kind and id, what is set up and
/// where it goes. The draft modpack's list and an open mod's list both draw it; each handles the
/// clicks and drops itself.
/// </summary>
internal static class ItemTile
{
    /// <param name="placeBadge">Shows where the item goes, for a list not laid out by option.</param>
    /// <param name="afterButton">Runs right after the tile's button: a drag source goes here.</param>
    /// <param name="extraBadges">Shown first, for what only one list knows (an open mod's items not saved).</param>
    public static TileResult Draw(PortSession session, PortItem item, Vector2 size, float indent, bool selected, bool placeBadge,
        IReadOnlyList<TileAction>? actions = null, Action? afterButton = null, IReadOnlyList<Badge>? extraBadges = null)
    {
        var subject = item.Subject;
        var target  = new Target(TargetKind.Item, item.Key);
        var worst   = PortValidator.WorstUnder(session.Issues, target);
        uint icon   = GameIcons.Of(subject);

        var badges = new List<Badge>(extraBadges ?? []);
        if (!item.HasWork)
            badges.Add(new Badge("not set up", Theme.Faint, "Not set up yet, so building will skip it."));
        if (placeBadge)
            badges.With(PackPlaceUi.PlaceBadge(session, session.PlaceOf(item), PackPlace.Default));

        return Tile.Draw(new TileSpec
        {
            Id          = $"item{item.Key}",
            Indent      = indent,
            Title       = subject.DisplayName,
            Subtitle    = $"{subject.KindLabel} · {subject.IdDisplay}",
            Detail      = item.Summary(withTextures: false),
            Icon        = GameIcons.Glyph(subject),
            IconColor   = item.HasWork ? Theme.Accent : Theme.Muted,
            DrawThumb   = icon != 0 ? side => GameIcons.Draw(icon, side) : null,
            Badges      = badges,
            Actions     = actions,
            Selected    = selected,
            Issue       = worst,
            IssueText   = worst != null ? string.Join("\n", session.Issues.Where(i => i.Target.IsWithin(target)).Select(i => i.Message)) : null,
            AfterButton = afterButton,
        }, size);
    }
}
