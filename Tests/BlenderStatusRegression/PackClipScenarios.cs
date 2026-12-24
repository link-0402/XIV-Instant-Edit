using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Copy, Cut and Paste in the modpack being built (<see cref="PortSession.Paste"/>): a copied group or option
/// is pasted with its names and descriptions, empty; a cut option moves with what was put into it, as a drag moves it.
/// </summary>
internal static class PackClipScenarios
{
    public static void Run()
    {
        ACopyTakesTheNamesOnly();
        DefaultsAndPriorities();
        ACutOptionMovesWithWhatIsInIt();
        DuplicatesAndPastesGoAfterTheRow();
        AClipThatWentPastesNothing();
    }

    private static void DuplicatesAndPastesGoAfterTheRow()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: true);
        var big = session.AddOption(hats, "Big")!;
        big.Priority = 4;
        var small = session.AddOption(hats, "Small")!;
        var other = session.AddGroup("Other", multi: false);
        var red = session.AddOption(other, "Red")!;
        session.AddOption(other, "Blue");
        var texture = Placed(session, PackPlace.Of(hats.Id, big.Id))[0];

        session.Duplicate(hats, big);
        session.Duplicate(hats);
        Require(Describe(session) == "Hats: Big, Big (copy), Small; Hats (copy): Big, Big (copy), Small; Other: Red, Blue"
                && Named(hats, "Big (copy)").Priority == 4 && texture.Option == PackPlace.Of(hats.Id, big.Id),
            $"pack clip: a duplicate goes right after its original, which keeps what was put into it ({Describe(session)})");

        session.CopyOption(hats, small);
        Require(session.PasteAfter(other, red) && other.Options.Select(o => o.Name).SequenceEqual(["Red", "Small", "Blue"]),
            $"pack clip: pasted on an option with the keys, a copied one goes right after it ({Describe(session)})");
        session.CutOption(hats, big);
        Require(session.PasteAfter(other, red) && other.Options.Select(o => o.Name).SequenceEqual(["Red", "Big", "Small", "Blue"])
                && texture.Option == PackPlace.Of(other.Id, big.Id) && session.Clip == null,
            $"pack clip: and a cut one moves there with what is in it ({Describe(session)}; {texture.Option})");
        session.CopyGroup(hats);
        Require(!session.PasteAfter(other, red), "pack clip: a copied group doesn't go beside an option");

        session.CutOption(other, red);
        Require(session.AskBeforePaste(PackPaste.IntoPlace(PlaceOf(other, "Blue"))) != null && session.AskBeforePaste(PackPaste.Into(hats.Id)) == null,
            "pack clip: a paste that empties an option into another asks first, one that keeps it doesn't");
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

    /// <summary>What a group starts with and its priorities: they follow reorders, switches, copies and "Let win", and are written as Penumbra reads them.</summary>
    private static void DefaultsAndPriorities()
    {
        var session = Session();
        var hats = session.AddGroup("Hats", multi: false);
        PackOption big = session.AddOption(hats, "Big")!, small = session.AddOption(hats, "Small")!, red = session.AddOption(hats, "Red")!;
        Require(hats.StartsOn(big) && hats.DefaultSettings() == 0, "pack defaults: a pick-one group starts on its first option");
        session.SetOnByDefault(hats, small, true);
        session.SetOnByDefault(hats, small, false);
        Require(hats.StartsOn(small) && !hats.StartsOn(big) && hats.DefaultSettings() == 1, "pack defaults: another one can be picked, and it can't be turned off");
        session.MoveOption(hats, 1, +1);
        Require(hats.StartsOn(small) && hats.DefaultSettings() == 2, $"pack defaults: the pick follows a reorder ({hats.DefaultSettings()})");
        session.SetMulti(hats, true);
        Require(hats.DefaultSettings() == 0b100, "pack defaults: switched to pick any, the same option starts on");
        session.SetOnByDefault(hats, big, true);
        Require(hats.DefaultSettings() == 0b101, "pack defaults: any number can start on in a pick-any group");
        session.SetMulti(hats, false);
        Require(hats.DefaultSettings() == 0 && hats.StartsOn(big) && !hats.StartsOn(small), "pack defaults: back to pick one, the first of them");

        session.SetMulti(hats, true);
        small.Priority = 3;
        hats.Priority = 2;
        hats.Page = 1;
        session.LetWin(PackPlace.Of(hats.Id, red.Id), PackPlace.Of(hats.Id, small.Id));
        Require(red.Priority == 3 && hats.Options.IndexOf(red) < hats.Options.IndexOf(small), "pack priorities: let win takes the winner's higher priority");
        var coats = session.AddGroup("Coats", multi: false);
        session.AddOption(coats, "Long");
        session.LetWin(PackPlace.Of(coats.Id, coats.Options[0].Id), PackPlace.Of(hats.Id, big.Id));
        Require(coats.Priority == 2, "pack priorities: between groups too");

        session.CopyGroup(hats);
        session.Paste(PackPaste.NewGroup);
        var copy = session.Groups[^1];
        Require(copy.Priority == 2 && copy.Page == 1 && copy.DefaultSettings() == hats.DefaultSettings() && Named(copy, "Red").Priority == 3
                && hats.Clone() is { Priority: 2, Page: 1 } clone && clone.DefaultSettings() == hats.DefaultSettings(),
            "pack defaults: a copied group keeps its priority, page and default picks");

        var output = new InstantEdit.Studio.Services.ModGroupOut
        {
            Id = hats.Id, Name = hats.Name, Multi = true, Priority = hats.Priority, Page = hats.Page, DefaultSettings = hats.DefaultSettings(),
        };
        output.Options.Add(new InstantEdit.Studio.Services.ModOptionOut { Id = red.Id, Name = red.Name, Priority = red.Priority });
        output.Options.Add(new InstantEdit.Studio.Services.ModOptionOut { Id = big.Id, Name = big.Name });
        var json = System.Text.Json.Nodes.JsonNode.Parse(InstantEdit.Studio.Services.ModMetaWriter.GroupJson(output))!;
        Require((int)json["Priority"]! == 2 && (int)json["Page"]! == 1 && (int)json["Options"]![0]!["Priority"]! == 3 && json["Options"]![1]!["Priority"] == null,
            $"pack priorities: written into meta.json ({json.ToJsonString()})");
    }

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
        Require(session.WhyNotPaste(PackPaste.NewGroup) != null && session.WhyNotPaste(PackPaste.IntoPlace(PlaceOf(pasted, "Small"))) == null
                && session.WhyNotPaste(PackPaste.IntoPlace(bigPlace)) != null && session.WhyNotPaste(PackPaste.IntoPlace(PackPlace.Default)) != null,
            "pack clip: a copied option goes into a group or an empty option, not beside the groups or into an option with something in it");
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
