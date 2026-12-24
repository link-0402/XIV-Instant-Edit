using System;
using System.Collections.Generic;
using System.Linq;
using InstantEdit.Studio.Models;

namespace InstantEdit.Studio.Services;

/// <summary>What keeps a build from starting, so the window can offer the way on.</summary>
internal enum BuildBlock
{
    None,
    Running,
    NoItems,
    NothingSetUp,
    NoPenumbra,
    Saving,

    /// <summary>The folder is the mod this modpack's last build made.</summary>
    BuiltHere,

    /// <summary>The folder is another mod's.</summary>
    NameTaken,
}

/// <summary>What the build window says about starting a build. Dalamud-free.</summary>
internal static class BuildAdvice
{
    /// <summary>What the modpack lacks for a build, if anything. Without items, a name, an option or a file is enough: that makes a mod to fill later.</summary>
    public static BuildBlock Lacks(PortSession session)
        => session.IsBlank ? BuildBlock.NoItems
         : session.Items.Count > 0 && !session.HasExtras && !session.Items.Exists(i => i.HasWork)
           && !session.Groups.Exists(g => g.Imc != null && g.Choices.Count > 0) ? BuildBlock.NothingSetUp
         : BuildBlock.None;

    /// <summary>Which model, material and texture each position in an item's lists is, as a <see cref="Target"/> names them.</summary>
    public static string Layout(PortItem item)
        => string.Join('\n', item.Models.Select(m => $"{m.RaceGender.RaceCode} {m.Option}")
            .Concat(item.Materials.Select(m => $"{m.Id} {string.Join(',', m.Textures.Select(t => t.Type))}")));

    /// <summary>
    /// Where a click on a row of a build's report goes: its part, or its item when the item's parts are no longer at the positions
    /// they had as the build started (<paramref name="layouts"/>, a <see cref="Layout"/> by item key). Null when the item is gone.
    /// </summary>
    public static Target? TargetOf(BuildEntry entry, PortSession session, IReadOnlyDictionary<uint, string> layouts)
    {
        var key = entry.Source?.Item ?? entry.SubjectKey;
        if (key == 0)
            return entry.Source;
        if (session.FindItem(key) is not { } item)
            return null;
        bool moved = entry.Source is not { } source
                     || source.Kind is TargetKind.Model or TargetKind.Material or TargetKind.Texture && layouts.GetValueOrDefault(key) != Layout(item);
        return moved ? new Target(TargetKind.Item, key) : entry.Source;
    }

    /// <summary>What to do when no item has anything to build: an animation takes files, not models.</summary>
    public static string NothingSetUp(IReadOnlyCollection<PortItem> items)
        => items.All(i => i.Subject is AnimationSubject) ? "Add a .pap or .tmb file to at least one animation."
         : items.Any(i => i.Subject is AnimationSubject) ? "Set up at least one item first."
         : "Add a race model or a material to at least one item.";

    /// <summary>The status bar's words: the problems, else what keeps Build greyed, else that it is ready.</summary>
    public static string Summary(BuildBlock block, int errors, int warnings) => block switch
    {
        BuildBlock.NoItems           => "Nothing in the modpack",
        BuildBlock.NothingSetUp      => "Nothing set up yet",
        _ when errors + warnings > 0 => $"{errors} error(s), {warnings} warning(s)",
        BuildBlock.None              => "Ready to build",
        BuildBlock.Running           => "Building",
        BuildBlock.NoPenumbra        => "Penumbra unavailable",
        BuildBlock.Saving            => "Waiting for a save",
        BuildBlock.BuiltHere         => "Already built",
        _                            => "Name already in use",
    };

    /// <summary>
    /// The first of "name 2", "name 3" and so on that isn't <paramref name="taken"/>; a name that ends in such a number
    /// counts on from it.
    /// </summary>
    public static string FreeName(string name, Func<string, bool> taken)
    {
        name = name.Trim();
        int number = 2;
        int space = name.LastIndexOf(' ');
        if (space > 0 && name.Length - space is 2 or 3 && name[(space + 1)..].All(char.IsAsciiDigit) && int.Parse(name[(space + 1)..]) is >= 2 and var last)
        {
            name   = name[..space];
            number = last + 1;
        }
        while (taken($"{name} {number}"))
            number++;
        return $"{name} {number}";
    }
}
