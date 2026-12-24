using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Check;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The loose files, file swaps and metadata entries an option of the build window carries beside its items: how they are
/// typed and refused, and that they follow undo, saving, copying, merging and removing. Also the forms both windows edit
/// a metadata entry with.
/// </summary>
internal static class PackExtrasScenarios
{
    private const string TopTex  = "chara/equipment/e6000/texture/v01_c0201e6000_top_d.tex";
    private const string LegsTex = "chara/equipment/e6000/texture/v01_c0201e6000_dwn_d.tex";
    private const string GameTex = "chara/equipment/e0100/texture/v01_c0201e0100_top_d.tex";

    public static void Run()
    {
        EveryKindHasAForm();
        GameTablesAreFound();
        var folder = Path.Combine(Path.GetTempPath(), "instant-edit-pack-extras-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            EntriesAreTypedAndRefused(folder);
            DroppedFilesFindTheirPlace(folder);
            UndoAndSavingKeepThem(folder);
            TheyFollowTheirOption(folder);
            ProblemsAreFound(folder);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { /* temp */ }
        }
        AModWithoutItemsBuilds();
    }

    private static PortSession Session(StudioSettings? settings = null)
    {
        var session = new PortSession(null!, new DraftStore(settings ?? new StudioSettings(), () => { }));
        session.LoadedForRegression();
        return session;
    }

    private static string Made(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private static string Kinds(IPlaceEntries place) => string.Join(",", place.Read().Select(e => e.Kind));

    private static void EveryKindHasAForm()
    {
        foreach (var kind in MetaEntryForm.Kinds)
        {
            var entry = MetaEntryForm.New(kind.Type);
            var fields = MetaEntryForm.Fields(entry);
            Require(fields.Count > 0 && MetaEntryForm.TypeOf(entry) == kind.Type, $"metadata form: {kind.Label} has fields");
            Require(fields.Where(f => f.Kind == MetaFieldKind.Choice).All(f => f.Choices.Any(c => c.Value == MetaEntryForm.Get(entry, f))),
                $"metadata form: a new {kind.Label} entry starts on values its lists have");
            if (kind.Type is MetaType.Shp or MetaType.Atr)
            {
                Require(MetaEntryForm.Problem(entry) != null, $"metadata form: {kind.Label} needs a name");
                MetaEntryForm.Set(entry, fields.First(f => f.Kind == MetaFieldKind.Text), kind.Type == MetaType.Shp ? "shpx_test" : "atrx_test");
            }
            Require(MetaEntryForm.Problem(entry) == null && MetaManipulations.PenumbraKey(entry) != null, $"metadata form: Penumbra reads a new {kind.Label} entry ({MetaEntryForm.Problem(entry)})");
        }
    }

    private static void GameTablesAreFound()
    {
        var visor = GameMetaValues.Visor(1UL | 5UL << 2 | 6UL << 12 | 7UL << 22 | 3UL << 32 | 4UL << 36);
        Require((bool)visor["Enabled"]! && !(bool)visor["Animated"]! && (int)visor["RotationA"]! == 5 && (int)visor["RotationB"]! == 6
                && (int)visor["RotationC"]! == 7 && (int)visor["UnknownA"]! == 3 && (int)visor["UnknownB"]! == 4, $"game values: a visor entry is unpacked ({visor})");
        var table = new byte[8 + 159 * 8];
        table[0] = 1;   // only the first 160 sets are stored
        table[8] = 0x20;
        Require(new EqpReader(table).Entry(1) == 0x20 && new EqpReader(table).Entry(7000) == EqpReader.Shown && new EqpReader(table, absent: 0).Entry(7000) == 0,
            "game values: a set the game's table lacks shows everything");
        var size = MetaEntryForm.New(MetaType.Rsp);
        var sized = MetaEntryForm.Fields(size).First(f => f.Kind == MetaFieldKind.Decimal);
        MetaEntryForm.Set(size, sized, "-1");
        Require(MetaEntryForm.Get(size, sized) == "0.01", $"metadata form: a body size stays in Penumbra's range ({MetaEntryForm.Get(size, sized)})");
        Require(MetaEntryForm.Kinds.SelectMany(k => MetaEntryForm.Fields(MetaEntryForm.New(k.Type)).Where(f => MetaEntryForm.ValueGoesWith(MetaEntryForm.New(k.Type), f)).Select(f => (k.Type, f.Path)))
                .SequenceEqual([(MetaType.Eqp, "Slot"), (MetaType.Eqdp, "Slot")]),
            "metadata form: another slot takes the game's value where each slot has flags of its own, and nothing else does");
        var imc = MetaEntryForm.New(MetaType.Imc);
        MetaEntryForm.SetItem(imc, 6000, 2);
        Require(GameMetaValues.ImcPath(imc)?.Path == "chara/equipment/e6000/e6000.imc", $"game values: an item's variants are in its set's table ({GameMetaValues.ImcPath(imc)?.Path})");
    }

    private static void EntriesAreTypedAndRefused(string folder)
    {
        var session = Session();
        var place = session.Entries(PackPlace.Default);
        Require(place.SetSwap(null, TopTex, "") != null && place.SetSwap(null, TopTex, TopTex) != null
                && place.SetSwap(null, TopTex, GameTex.Replace(".tex", ".mdl")) != null && place.SetSwap(null, "not a path", GameTex) != null && place.Read().Count == 0,
            "added entries: a swap needs two different game paths of one type");
        Require(place.SetSwap(null, TopTex.ToUpperInvariant().Replace('/', '\\'), GameTex) == null && place.Read().Single() is { Kind: PlaceEntryKind.Swap, Key: TopTex, Source: GameTex },
            $"added entries: a swap is kept as game paths are written ({place.Read().Single().Key})");
        var png = Made(folder, "top.png");
        Require(place.SetFile(null, TopTex, png) != null, "added entries: a file can't go where a swap is");
        Require(place.SetFile(null, LegsTex, Made(folder, "top.mdl")) != null, "added entries: a model can't be a texture");
        Require(place.SetFile(null, LegsTex, png) == null && place.SetSwap(null, LegsTex, GameTex) != null, "added entries: an image can, and then no swap goes there");
        Require(place.SetSwap(TopTex, TopTex, GameTex.Replace("_d.", "_n.")) == null && place.SetSwap(TopTex, LegsTex, GameTex) != null && Kinds(place) == "File,Swap",
            $"added entries: changing a swap keeps it one, and it can't move onto a file ({Kinds(place)})");

        var eqp = MetaEntryForm.New(MetaType.Eqp);
        MetaEntryForm.SetItem(eqp, 6000, 1);
        Require(place.SetMetadata(null, eqp) == null && place.SetMetadata(null, eqp) == PlaceEntryRules.HasEntry, "added entries: one metadata entry about one thing");
        var key = place.Read().Last().Key;
        MetaEntryForm.SetItem(eqp, 6001, 1);
        Require(place.SetMetadata(key, eqp) == null && place.Read().Count(e => e.Kind == PlaceEntryKind.Metadata) == 1 && place.Read().Last().Key != key,
            "added entries: an entry can be made about another set");
        foreach (var entry in place.Read())
            place.Remove(entry);
        Require(!session.HasExtras, "added entries: each can be removed");

        var gone = session.Entries(PackPlace.Of(Guid.NewGuid(), Guid.NewGuid()));
        Require(gone.SetFile(null, LegsTex, png) != null && !session.HasExtras, "added entries: a file for an option no longer there isn't put into the default files");
    }

    private static void DroppedFilesFindTheirPlace(string folder)
    {
        var session = Session();
        var place = session.Entries(PackPlace.Default);
        var tree = Path.Combine(folder, "Drop", Path.GetDirectoryName(TopTex)!);
        Directory.CreateDirectory(tree);
        var sure = Made(tree, Path.GetFileName(TopTex));
        var loose = Made(folder, "notes.tex");
        var ask = place.AddFiles([Path.Combine(folder, "Drop"), loose], _ => false);
        Require(place.Read().Single() is { Key: TopTex } added && added.Source == sure && ask.Single().Source == loose,
            $"dropped files: a folder's game path is used, any other file is asked about ({place.Read().Count}, {ask.Count})");
        Require(place.AddFiles([Path.Combine(folder, "Drop")], _ => false).Count == 0 && place.Read().Count == 1, "dropped files: dropped again, it replaces the one there");
    }

    private static void UndoAndSavingKeepThem(string folder)
    {
        var settings = new StudioSettings();
        var store = new DraftStore(settings, () => { });
        var session = new PortSession(null!, store);
        session.KeepUndo();
        session.LoadedForRegression();
        session.SettleUndo();
        var place = session.Entries(PackPlace.Default);
        place.SetSwap(null, TopTex, GameTex);
        session.TickUndo(activeItem: 0);
        settings.ModTags = ["Gear"];
        session.MarkDirty();
        session.TickUndo(activeItem: 0);

        var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<StudioSettings>(Newtonsoft.Json.JsonConvert.SerializeObject(settings))!;
        Require(saved.PackExtras.Swaps.Single().GamePath == TopTex && saved.ModTags.SequenceEqual(["Gear"]), "added entries: they and the tags are saved with the modpack");

        session.Undo();
        Require(settings.ModTags.Count == 0 && session.HasExtras, "added entries: Undo takes the tag back first");
        session.Undo();
        Require(!session.HasExtras, "added entries: then the swap");
        session.Redo();
        session.Redo();
        Require(session.Entries(PackPlace.Default).Read().Single().Key == TopTex && settings.ModTags.Single() == "Gear", "added entries: Redo brings both back");

        store.Reset();
        Require(!session.HasExtras && settings.ModTags.Count == 0, "added entries: starting over clears them");
    }

    private static void TheyFollowTheirOption(string folder)
    {
        var session = Session();
        var group = session.AddGroup("Colour", multi: false);
        var red = session.AddOption(group, "Red")!;
        var blue = session.AddOption(group, "Blue")!;
        string Of(PackOption option) => PackPlace.Of(group.Id, option.Id);
        session.Entries(Of(red)).SetSwap(null, TopTex, GameTex);
        session.Entries(Of(red)).SetSwap(null, LegsTex, GameTex);
        session.Entries(Of(blue)).SetSwap(null, TopTex, GameTex.Replace("_d.", "_n."));
        Require(session.HasContents(Of(red)) && !session.HasItems(Of(red)) && !session.HasContents(PackPlace.Default), "added entries: they are contents of their option only");

        var copy = red.Clone();
        copy.Extras.Swaps[0].Target = "changed";
        Require(red.Extras.Swaps[0].Target == GameTex, "added entries: a copied option has its own");

        session.Move([new PackEntry(group.Id, red.Id, red.Name)], new PackDrop(Of(blue), null, DropAt.Into));
        Require(blue.Extras.Swaps.Count == 2 && blue.Extras.Swaps.Single(s => s.GamePath == TopTex).Target.EndsWith("_n.tex", StringComparison.Ordinal),
            $"added entries: merged into another option they go along, and what that one has stays ({blue.Extras.Swaps.Count})");

        session.RemoveOption(group, blue);
        Require(!session.HasExtras, "added entries: an option taken out takes them with it");
    }

    private static void ProblemsAreFound(string folder)
    {
        var session = Session();
        var place = session.Entries(PackPlace.Default);
        var png = Made(folder, "gone.png");
        place.SetFile(null, TopTex, png);
        place.SetSwap(null, LegsTex, GameTex);
        List<PortIssue> Issues(params string[] written)
        {
            var issues = new List<PortIssue>();
            PortValidator.ValidateExtras(session, written, issues);
            return issues;
        }
        Require(Issues().Count == 0, "added entries: nothing is wrong with a file that is there");
        Require(Issues(PortValidator.WrittenKey(PackPlace.Default, LegsTex)).Single().Severity == Severity.Warning, "added entries: a path an item writes is warned about");
        File.Delete(png);
        Require(Issues().Single() is { Severity: Severity.Error } gone && gone.Target == Target.ForPackOption(PackPlace.Default) && place.Read()[0].Problem != null,
            "added entries: a file that is gone is an error, on its row too");
    }

    private static void AModWithoutItemsBuilds()
    {
        var blank = Session();
        Require(BuildAdvice.Lacks(blank) == BuildBlock.NoItems, "empty mod: a modpack with nothing in it doesn't build");
        blank.ModName = "Ring Mod";
        Require(BuildAdvice.Lacks(blank) == BuildBlock.None, "empty mod: a name is enough");
        var grouped = Session();
        grouped.AddGroup("Colour", multi: false);
        Require(BuildAdvice.Lacks(grouped) == BuildBlock.None, "empty mod: so is a group");
        var item = new PortItem(new GearSubject(new GameDataService.GameItem { RowId = 1, Name = "Top", ModelId = 6000, Slot = EquipSlot.Body }));
        grouped.Items.Add(item);
        Require(BuildAdvice.Lacks(grouped) == BuildBlock.NothingSetUp, "empty mod: an item that isn't set up still says so");
        var switches = grouped.AddImcGroup("Switches", MetaEntryForm.New(InstantEdit.Studio.Services.Check.MetaType.Imc));
        Require(BuildAdvice.Lacks(grouped) == BuildBlock.NothingSetUp, "empty mod: an IMC group without options changes nothing");
        grouped.AddChoice(switches, "Belt");
        Require(BuildAdvice.Lacks(grouped) == BuildBlock.None, "empty mod: one with an option is something to build");
        grouped.RemoveGroup(switches);
        grouped.Entries(PackPlace.Default).SetSwap(null, TopTex, GameTex);
        Require(BuildAdvice.Lacks(grouped) == BuildBlock.None, "empty mod: unless a swap is there to build");
    }
}
