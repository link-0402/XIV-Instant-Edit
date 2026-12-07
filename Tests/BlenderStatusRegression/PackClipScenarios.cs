using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Copy, Cut and Paste in the modpack being built (<see cref="PortSession.Paste"/>): a copied group or option
/// is pasted with its names and descriptions, empty; a cut option moves with what was put into it, and a
/// group without an option of its name takes it as a new one, which a drag refuses.
/// </summary>
internal static class PackClipScenarios
{
    public static void Run()
    {
        ACopyTakesTheNamesOnly();
        ACutOptionMovesWithWhatIsInIt();
        AClipThatWentPastesNothing();
    }

    private static PortSession Session() => new(null!, new DraftStore(new StudioSettings(), () => { }));

    /// <summary>An item with one texture put by hand into each of <paramref name="places"/>.</summary>
    private static List<TextureSlot> Placed(PortSession session, params string[] places)
    {
        var material = new MaterialSetup { Name = "mt_test_hat" };
        material.Textures.AddRange(places.Select(place => new TextureSlot { Type = TextureType.Normal, Option = place }));
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), 101));
        item.Materials.Add(material);
        session.Items.Add(item);
        return material.Textures;
    }

    private static PackOption Named(PackGroup group, string name) => group.Options.Single(o => o.Name == name);

    private static string PlaceOf(PackGroup group, string option) => PackPlace.Of(group.Id, Named(group, option).Id);

    private static void ACopyTakesTheNamesOnly()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: true);
        hats.Description = "Pick any";
        var big = session.AddOption(hats, "Big")!;
        big.Description = "The big one";
        session.AddOption(hats, "Small");
        var other = session.AddGroup("Other", multi: false);
        var bigPlace = PackPlace.Of(hats.Id, big.Id);
        var texture = Placed(session, bigPlace)[0];

        Require(session.Clip == null && session.WhyNotPaste(PackPaste.NewGroup) != null, "pack clip: nothing can be pasted before a copy or a cut");

        session.CopyGroup(hats);
        Require(session.WhyNotPaste(PackPaste.IntoPlace(bigPlace)) != null && session.WhyNotPaste(PackPaste.IntoPlace(PackPlace.Default)) != null,
            "pack clip: a copied group can't be pasted into an option or the default files");
        session.Paste(PackPaste.NewGroup);
        session.Paste(PackPaste.Into(other.Id));
        Require(session.Groups.Select(g => g.Name).SequenceEqual(["Hats", "Other", "Hats (copy)", "Hats (copy 2)"]),
            $"pack clip: a copied group is pasted as a new group each time, under a name of its own ({Describe(session)})");
        var pasted = session.Groups[2];
        Require(pasted.Multi && pasted.Description == "Pick any" && pasted.Options.Select(o => o.Name).SequenceEqual(["Big", "Small"])
                && Named(pasted, "Big").Description == "The big one" && Named(pasted, "Big").Id != big.Id,
            $"pack clip: the pasted group has the same kind, descriptions and option names, as options of its own ({Describe(session)})");
        Require(texture.Option == bigPlace && session.ContentsOf(PlaceOf(pasted, "Big")).Count == 0,
            "pack clip: a copy is empty, and what was put into the copied option stays there");

        session.CopyOption(hats, big);
        Require(session.WhyNotPaste(PackPaste.NewGroup) != null && session.WhyNotPaste(PackPaste.IntoPlace(PlaceOf(pasted, "Small"))) != null,
            "pack clip: a copied option goes into a group, not beside the groups or into another option");
        session.Paste(PackPaste.Into(other.Id));
        session.Paste(PackPaste.Into(other.Id));
        session.Paste(PackPaste.Into(hats.Id));
        Require(other.Options.Select(o => o.Name).SequenceEqual(["Big", "Big (copy)"]) && other.Options[0].Description == "The big one"
                && other.Options[0].Id != big.Id && hats.Options.Select(o => o.Name).SequenceEqual(["Big", "Small", "Big (copy)"]),
            $"pack clip: a copied option is pasted as a new option with its description, under a name the group doesn't have ({Describe(session)})");
        Require(texture.Option == bigPlace && session.Clip is { Cut: false } && session.ContentsOf(PackPlace.Of(other.Id, other.Options[0].Id)).Count == 0,
            "pack clip: a copied option stays where it is with what is in it, and can be pasted again");
    }

    private static void ACutOptionMovesWithWhatIsInIt()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: false);
        var big = session.AddOption(hats, "Big")!;
        var small = session.AddOption(hats, "Small")!;
        var tall = session.AddOption(hats, "Tall")!;
        var other = session.AddGroup("Other", multi: false);
        var otherBig = session.AddOption(other, "Big")!;
        var textures = Placed(session, PackPlace.Of(hats.Id, small.Id), PackPlace.Of(hats.Id, big.Id), PackPlace.Of(hats.Id, tall.Id));

        var entry = new PackEntry(hats.Id, small.Id, "Small");
        var onOther = new PackDrop(null, other.Id);
        Require(session.WhyNotMove(entry, onOther) != null && session.WhyNotMove(entry, onOther, bring: true) == null,
            "pack clip: a group without an option of that name refuses the drag and takes the paste");

        session.CutOption(hats, small);
        Require(session.Clip is { Cut: true } && session.WhyNotPaste(PackPaste.Into(hats.Id)) != null && session.WhyNotPaste(PackPaste.NewGroup) != null,
            "pack clip: a cut option can't be pasted into the group it is in, or beside the groups");
        session.Paste(PackPaste.Into(other.Id));
        Require(other.Options.Contains(small) && hats.Find(small.Id) == null && textures[0].Option == PackPlace.Of(other.Id, small.Id) && session.Clip == null,
            $"pack clip: pasted on a group without its name, a cut option becomes an option there with what is in it ({Describe(session)}; {textures[0].Option})");

        session.CutOption(hats, big);
        session.Paste(PackPaste.Into(other.Id));
        Require(hats.Find(big.Id) == null && other.Options.Count == 2 && textures[1].Option == PackPlace.Of(other.Id, otherBig.Id),
            $"pack clip: pasted on a group with an option of its name, it joins that option ({Describe(session)}; {textures[1].Option})");

        session.CutOption(hats, tall);
        session.Paste(PackPaste.IntoPlace(PackPlace.Of(other.Id, small.Id)));
        Require(textures[2].Option == PackPlace.Of(other.Id, small.Id) && session.FindGroup(hats.Id) == null,
            $"pack clip: pasted on an option, it joins it, and its emptied group goes ({Describe(session)}; {textures[2].Option})");

        session.CutOption(other, small);
        session.Paste(PackPaste.IntoPlace(PackPlace.Default));
        Require(other.Find(small.Id) == null && string.IsNullOrEmpty(textures[0].Option) && string.IsNullOrEmpty(textures[2].Option)
                && textures[1].Option == PackPlace.Of(other.Id, otherBig.Id),
            $"pack clip: pasted on the default files, what was in it goes there and the option goes ({Describe(session)})");
    }

    private static void AClipThatWentPastesNothing()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: false);
        var big = session.AddOption(hats, "Big")!;
        var full = session.AddGroup("Full", multi: true);
        for (int i = 0; i < PortSession.MaxMultiOptions; i++)
            session.AddOption(full, $"Option {i}");

        session.CopyOption(hats, big);
        Require(session.WhyNotPaste(PackPaste.Into(full.Id)) != null, "pack clip: a full multi-select group takes no pasted copy");
        session.CutOption(hats, big);
        Require(session.WhyNotPaste(PackPaste.Into(full.Id)) != null, "pack clip: nor a cut option it has no option for");
        session.Paste(PackPaste.Into(full.Id));
        Require(hats.Find(big.Id) != null && full.Options.Count == PortSession.MaxMultiOptions && session.Clip != null, "pack clip: a refused paste changes nothing");

        session.RemoveOption(hats, big);
        Require(session.Clip == null && session.WhyNotPaste(PackPaste.Into(full.Id)) != null, "pack clip: an option taken out since can't be pasted");
        session.CopyGroup(hats);
        session.RemoveGroup(hats);
        Require(session.Clip == null && session.WhyNotPaste(PackPaste.NewGroup) != null, "pack clip: nor a group taken out since");
    }

    private static string Describe(PortSession session)
        => string.Join("; ", session.Groups.Select(g => $"{g.Name}: {string.Join(", ", g.Options.Select(o => o.Name))}"));
}
