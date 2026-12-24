using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Project;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// A mod window's items when a whole option joins another (a move, or a group's merge): what an item sets up in the option
/// that went (a texture change, its own metadata rows, a model or material copy) goes with it into the option it joined,
/// replacing what the item had there, each place looked up once. A join that would put two of an item's parts the window
/// holds in one option is refused before anything moves.
/// </summary>
internal static partial class OptionMoveScenarios
{
    private static readonly RaceGender MiqoM = new(PlayerRace.Miqote, PlayerGender.Male);

    public static void RunModWindow()
    {
        AJoinedOptionsPartsGoWithIt();
        AJoinByPositionMapsEachPlaceOnce();
        AMergeJoinsBySameName();
        AHeldClashRefusesTheJoin();
    }

    /// <summary>
    /// A hair the window holds: a model copy, a material copy, a texture change and metadata rows in <paramref name="joined"/>; a model
    /// copy, a texture change and rows of its own in <paramref name="target"/>; and a texture change in <paramref name="gone"/>.
    /// </summary>
    private static PortItem HeldHair(string joined, string target, string gone)
    {
        var item = new PortItem(new FeatureSubject(SubjectKind.Hair, MiqoM, 4));
        item.Models.Add(new RaceModelEntry { Race = MiqoM.Race, Gender = MiqoM.Gender, SourcePath = @"C:\made\up\hair.mdl" });
        item.Models.Add(new RaceModelEntry { Race = MiqoM.Race, Gender = MiqoM.Gender, SourcePath = @"C:\made\up\hair_target.mdl", Option = target });
        item.Models.Add(new RaceModelEntry { Race = MiqoM.Race, Gender = MiqoM.Gender, SourcePath = @"C:\made\up\hair_joined.mdl", Option = joined });
        var normal = new TextureSlot { Type = TextureType.Normal, Postfix = "n", SourcePath = @"C:\made\up\hair_n.png" };
        normal.Changes.Add(new TextureChange { Place = joined, SourcePath = @"C:\made\up\joined_n.png" });
        normal.Changes.Add(new TextureChange { Place = target, SourcePath = @"C:\made\up\target_n.png" });
        normal.Changes.Add(new TextureChange { Place = gone, SourcePath = @"C:\made\up\gone_n.png" });
        var material = new MaterialSetup { Name = "mt_c0501h0004_hir_a" };
        material.Textures.Add(normal);
        item.Materials.Add(material);
        item.Materials.Add(new MaterialSetup { Name = material.Name, Option = joined });
        item.Meta.InPlaces.Add(new PlaceMeta { Place = joined, EqpEntry = 0x12, OwnEqp = true });
        item.Meta.InPlaces.Add(new PlaceMeta { Place = target, EqpEntry = 0x34, OwnEqp = true });
        return item;
    }

    private static string Said(PortItem item)
        => $"changes {string.Join(", ", item.Materials[0].Textures[0].Changes.Select(c => $"{c.Place}={Path.GetFileName(c.SourcePath)}"))}; "
         + $"rows {string.Join(", ", item.Meta.InPlaces.Select(r => $"{r.Place}={r.EqpEntry}"))}; "
         + $"models {string.Join(", ", item.Models.Select(m => $"{m.Option}={Path.GetFileName(m.SourcePath)}"))}; "
         + $"materials {string.Join(", ", item.Materials.Select(m => m.Option ?? "-"))}";

    private static void AJoinedOptionsPartsGoWithIt()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var plan = Plan(meta, mod, new MoveSource(DwnLess, null), TopLess);
        var result = OptionMove.Apply(meta.Clone(), plan, replaceClashes: true);
        var joined = OptionMove.Joined(plan, result);
        var dwnOriginal = new OptionRef(DwnId, DwnId[..^1] + "1");
        Require(joined.Count == 1 && joined.TryGetValue(DwnLess, out var into) && into == TopLess && result.Gone.Contains(dwnOriginal),
            "mod window join: the moved option joined the target; its group's other option went nowhere");
        Require(!InstantEdit.Studio.Models.ModSession.PicksMayShift(plan, result, penumbraAvailable: true)
                && InstantEdit.Studio.Models.ModSession.PicksMayShift(plan, result, penumbraAvailable: false),
            "mod window join: picks can shift only while Penumbra isn't there to put them back by name");
        var file = Plan(meta, mod, new MoveSource(DwnLess, DwnMaterial), TopLess);
        Require(file.RemovesOption && OptionMove.Joined(file, OptionMove.Apply(meta.Clone(), file, replaceClashes: true)).Count == 0,
            "mod window join: an option a file move empties joined nothing");

        var ids = new PackIds([]);
        string dwn = ids.Place(DwnLess), top = ids.Place(TopLess), original = ids.Place(dwnOriginal);
        var lost = HeldHair(dwn, top, original);
        ModStore.FollowPlaces([lost], result.Gone, result.Moved);
        Require(lost.Materials[0].Textures[0].Changes.All(c => c.Place == top) && lost.Meta.InPlaces.All(r => r.Place == top),
            $"mod window join: told only what went, the item loses what it set up in the moved option ({Said(lost)})");

        var hair = HeldHair(dwn, top, original);
        ModStore.FollowPlaces([hair], result.Gone, result.Moved, joined);
        Require(hair.Materials[0].Textures[0].Changes is [{ } change] && change.Place == top && change.SourcePath == @"C:\made\up\joined_n.png",
            $"mod window join: the texture change goes into the target and replaces the one there; the gone option's goes ({Said(hair)})");
        Require(hair.Meta.InPlaces is [{ } rows] && rows.Place == top && rows.EqpEntry == 0x12,
            $"mod window join: so do the metadata rows ({Said(hair)})");
        Require(hair.Models.Count == 2 && hair.Models[0].Option == null && hair.Models[1].Option == top && hair.Models[1].SourcePath == @"C:\made\up\hair_joined.mdl",
            $"mod window join: the model copy goes into the target and replaces the copy there ({Said(hair)})");
        Require(hair.Materials.Count == 2 && hair.Materials[1].Option == top, $"mod window join: the material copy goes along ({Said(hair)})");
    }

    /// <summary>
    /// On a mod without ids the join removes the source's group, so the options after it move up: the target's old place, now
    /// the address of another option, and the joined option's own place are each followed once.
    /// </summary>
    private static void AJoinByPositionMapsEachPlaceOnce()
    {
        using var mod = DressMod();
        StripIds(mod);
        var meta = PenumbraModMeta.Load(mod.Path);
        OptionRef dwn = new("#1", "#1"), glv = new("#3", "#1"), sho = new("#2", "#1"), glvNow = new("#2", "#1"), shoNow = new("#1", "#1");
        var plan = Plan(meta, mod, new MoveSource(dwn, null), glv);
        var result = OptionMove.Apply(meta.Clone(), plan, replaceClashes: true);
        var joined = OptionMove.Joined(plan, result);
        Require(result.Target == glvNow && joined.Count == 1 && joined[dwn] == glvNow && result.Moved[sho] == shoNow,
            $"mod window join by position: the target moved up into the sho option's old address ({result.Target})");

        var ids = new PackIds([]);
        var hair = HeldHair(ids.Place(dwn), ids.Place(glv), ids.Place(new OptionRef("#1", "#0")));
        hair.Meta.InPlaces.Add(new PlaceMeta { Place = ids.Place(sho), EqpEntry = 0x56, OwnEqp = true });
        ModStore.FollowPlaces([hair], result.Gone, result.Moved, joined);
        string target = ids.Place(glvNow);
        Require(hair.Materials[0].Textures[0].Changes is [{ } change] && change.Place == target && change.SourcePath == @"C:\made\up\joined_n.png",
            $"mod window join by position: the joined change lands on the target's new address once ({Said(hair)})");
        Require(hair.Meta.InPlaces.Count == 2 && hair.Meta.InPlaces.Single(r => r.EqpEntry == 0x12).Place == target
                && hair.Meta.InPlaces.Single(r => r.EqpEntry == 0x56).Place == ids.Place(shoNow),
            $"mod window join by position: the sho option's rows follow it up, not on into the target ({Said(hair)})");
    }

    /// <summary>A merge's options join the options of their names, as the mod is now and step by step as it applies.</summary>
    private static void AMergeJoinsBySameName()
    {
        using var mod = DressMod();
        var meta = PenumbraModMeta.Load(mod.Path);
        var joins = GroupMerge.Joins(meta, DwnId, TopId);
        Require(joins.Count == 2 && joins[DwnLess] == TopLess && joins[new OptionRef(DwnId, DwnId[..^1] + "1")] == TopOriginal,
            "mod window merge: each option joins the one of its name");
        var plan = PlanMerge(meta, mod, DwnId, TopId);
        var result = GroupMerge.Apply(meta.Clone(), plan, replaceClashes: true);
        var steps = result.Steps.Where(s => s.Join != null && s.Result != null).Select(s => OptionMove.Joined(s.Join!, s.Result!)).ToList();
        Require(steps.Count == 2 && steps.All(j => j.Count == 1 && j.Values.Single().Group == TopId),
            $"mod window merge: each join step says where its option went ({steps.Count})");
    }

    /// <summary>The check a mod window asks before a join: two texture changes of one slot would meet in the option joined.</summary>
    private static void AHeldClashRefusesTheJoin()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var colour = session.AddGroup("Colour", multi: false);
        string red = PackPlace.Of(colour.Id, session.AddOption(colour, "Red")!.Id), blue = PackPlace.Of(colour.Id, session.AddOption(colour, "Blue")!.Id);
        var size = session.AddGroup("Size", multi: false);
        string small = PackPlace.Of(size.Id, session.AddOption(size, "Small")!.Id), large = PackPlace.Of(size.Id, session.AddOption(size, "Large")!.Id);
        var hair = HeldHair(red, blue, small);
        session.Items.Add(hair);

        var places = new Dictionary<string, string> { [red] = blue };
        Require(session.WhyNotMove(places, _ => true) is { } why && why.Contains("Colour › Blue", StringComparison.Ordinal),
            $"mod window clash: joining Red into Blue would put two of the hair's parts in Blue ({session.WhyNotMove(places, _ => true)})");
        Require(session.WhyNotMove(places, _ => false) == null, "mod window clash: an item the window doesn't hold is read back from the mod, so it doesn't count");
        Require(session.WhyNotMove(new Dictionary<string, string> { [small] = red }, _ => true) is { } small2 && small2.Contains("Colour › Red", StringComparison.Ordinal)
                && session.WhyNotMove(new Dictionary<string, string> { [large] = blue }, _ => true) == null,
            "mod window clash: an option holding none of the item's parts joins anywhere");
    }
}
